using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Ticketing.Application.Messaging;
using Ticketing.Domain.Messaging;
using Ticketing.Infrastructure.Messaging;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Messaging;

/// <summary>
/// Events survive a broker outage, against a real SQL Server and a real RabbitMQ (ADR 0013).
/// </summary>
/// <remarks>
/// The broker is taken down with <c>stop_app</c> and frozen with <c>docker pause</c> rather than by
/// restarting its container, which would give it a new port.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class RabbitMqOutageTests(DatabaseFixture fixture) : IAsyncLifetime
{
    private const string Queue = "outage-test";
    private const int MaxAttempts = 10;

    private readonly RabbitMqContainer _rabbit =
        new RabbitMqBuilder("rabbitmq:4-management-alpine").Build();

    private readonly TestTenantContext _tenant = new() { OrganizationId = Guid.CreateVersion7() };

    private RabbitMqEventPublisher _publisher = null!;

    public async ValueTask InitializeAsync()
    {
        await _rabbit.StartAsync(Token);

        _publisher = new RabbitMqEventPublisher(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:RabbitMq"] = _rabbit.GetConnectionString(),
                })
                .Build(),
            NullLogger<RabbitMqEventPublisher>.Instance);

        // The dispatcher reads every tenant's events, so ones left by other tests are set aside.
        await using var context = fixture.CreateContext(_tenant);
        await context.OutboxMessages
            .IgnoreQueryFilters()
            .Where(m => m.DispatchedAt == null)
            .ExecuteUpdateAsync(
                set => set.SetProperty(m => m.DispatchedAt, TimeProvider.System.GetUtcNow()),
                Token);

        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Token);
        await channel.ExchangeDeclareAsync(
            RabbitMqEventPublisher.ExchangeName, ExchangeType.Topic, true, false, cancellationToken: Token);
        await channel.QueueDeclareAsync(Queue, true, false, false, cancellationToken: Token);
        await channel.QueueBindAsync(
            Queue, RabbitMqEventPublisher.ExchangeName, "#", cancellationToken: Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _publisher.DisposeAsync();
        await _rabbit.DisposeAsync();
    }

    [Fact]
    public async Task Dispatch_ThroughAnOutage_DeliversEveryEventOnceTheBrokerIsBack()
    {
        var before = await QueueEventsAsync(5);
        (await DispatchAsync()).Dispatched.ShouldBe(5);

        await RunAsync("rabbitmqctl", "stop_app");
        var during = await QueueEventsAsync(5);

        // More tries than an event has attempts, which is what used to lose them.
        for (var pass = 0; pass < MaxAttempts + 2; pass++)
        {
            (await DispatchAsync()).Unavailable.ShouldNotBeNull();
        }

        (await StoredAsync(during)).ShouldAllBe(m => m.AttemptCount == 0 && m.DispatchedAt == null);

        await RunAsync("rabbitmqctl", "start_app");
        await RunAsync("rabbitmqctl", "await_startup");

        (await DispatchAsync()).Dispatched.ShouldBe(5);

        var received = await DrainAsync();
        received.Order().ShouldBe(before.Concat(during).Order());
    }

    [Fact]
    public async Task Dispatch_WhenTheBrokerStopsAnswering_DoesNotMarkTheEventSent()
    {
        var first = await QueueEventsAsync(1);
        (await DispatchAsync()).Dispatched.ShouldBe(1);

        // Frozen, not closed: the connection is still open and still takes bytes, so only a
        // missing confirmation shows that the event went nowhere.
        await _rabbit.PauseAsync(Token);
        List<Guid> second;

        try
        {
            second = await QueueEventsAsync(1);
            (await DispatchAsync()).Unavailable.ShouldNotBeNull();
        }
        finally
        {
            await _rabbit.UnpauseAsync(Token);
        }

        var stored = (await StoredAsync(second)).ShouldHaveSingleItem();
        stored.DispatchedAt.ShouldBeNull();
        stored.AttemptCount.ShouldBe(0);

        (await DispatchAsync()).Dispatched.ShouldBe(1);

        // Distinct, because the frozen broker may process the first copy when it wakes. That is
        // the at-least-once contract, and the message id is what lets a consumer see it.
        (await DrainAsync()).Distinct().Order().ShouldBe(first.Concat(second).Order());
    }

    [Fact]
    public async Task Publish_AMessageOverTheSizeLimit_IsRejectedAndTheNextOneIsAccepted()
    {
        var oversized = NewEvent(new string('x', 17 * 1024 * 1024));
        var normal = NewEvent("{}");

        (await _publisher.PublishAsync(oversized, Token)).Outcome.ShouldBe(PublishOutcome.Rejected);
        (await _publisher.PublishAsync(normal, Token)).Outcome.ShouldBe(PublishOutcome.Accepted);

        (await DrainAsync()).ShouldBe([normal.Id]);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private OutboxMessage NewEvent(string payload) => OutboxMessage
        .Queue(_tenant.OrganizationId, "order.confirmed", payload, TimeProvider.System.GetUtcNow())
        .Value;

    private async Task<List<Guid>> QueueEventsAsync(int count)
    {
        await using var context = fixture.CreateContext(_tenant);
        var events = Enumerable.Range(0, count).Select(_ => NewEvent("{}")).ToList();

        context.OutboxMessages.AddRange(events);
        await context.SaveChangesAsync(Token);

        return [.. events.Select(e => e.Id)];
    }

    private async Task<OutboxDispatchBatch> DispatchAsync()
    {
        await using var context = fixture.CreateContext(_tenant);
        var service = new OutboxDispatchService(
            new EfOutboxReader(context, TimeProvider.System),
            _publisher);

        return await service.DispatchAsync(100, MaxAttempts, Token);
    }

    private async Task<List<OutboxMessage>> StoredAsync(List<Guid> ids)
    {
        await using var context = fixture.CreateContext(_tenant);

        return await context.OutboxMessages
            .AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .ToListAsync(Token);
    }

    private async Task<List<Guid>> DrainAsync()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Token);
        var ids = new List<Guid>();

        while (await channel.BasicGetAsync(Queue, autoAck: true, Token) is { } message)
        {
            ids.Add(Guid.Parse(message.BasicProperties.MessageId!));
        }

        return ids;
    }

    private Task<IConnection> ConnectAsync() =>
        new ConnectionFactory { Uri = new Uri(_rabbit.GetConnectionString()) }
            .CreateConnectionAsync(Token);

    private async Task RunAsync(params string[] command)
    {
        var result = await _rabbit.ExecAsync(command, Token);
        result.ExitCode.ShouldBe(0, result.Stderr);
    }
}
