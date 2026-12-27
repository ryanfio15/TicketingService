using Ticketing.Application.Messaging;
using Ticketing.Domain.Messaging;

namespace Ticketing.UnitTests.Messaging;

/// <summary>
/// CLAUDE.md invariant 5 after the commit: a queued event reaches the broker however long the
/// broker is away, and one the broker refuses does not hold up the rest.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OutboxDispatchServiceTests
{
    private const int MaxAttempts = 10;

    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Dispatch_WhileTheBrokerIsDown_NeverUsesUpAnEventsAttempts()
    {
        var outbox = new FakeOutbox(Event("a"), Event("b"));
        var broker = new FakeBroker { Answer = _ => PublishResult.Unavailable("down") };
        var service = new OutboxDispatchService(outbox, broker);

        for (var pass = 0; pass < 50; pass++)
        {
            var failed = await service.DispatchAsync(100, MaxAttempts, Token);
            failed.Unavailable.ShouldBe("down");
            failed.HasMore.ShouldBeFalse();
        }

        outbox.Messages.ShouldAllBe(m => m.AttemptCount == 0 && m.DispatchedAt == null);
        broker.Offered.Count.ShouldBe(50, "each pass should stop at the first failure");

        broker.Answer = _ => PublishResult.Accepted;
        var recovered = await service.DispatchAsync(100, MaxAttempts, Token);

        recovered.Dispatched.ShouldBe(2);
        recovered.Unavailable.ShouldBeNull();
    }

    [Fact]
    public async Task Dispatch_WhenTheBrokerGoesDownPartWay_KeepsWhatWasConfirmed()
    {
        var outbox = new FakeOutbox(Event("a"), Event("b"), Event("c"));
        var broker = new FakeBroker
        {
            Answer = m => m.Type == "a" ? PublishResult.Accepted : PublishResult.Unavailable("down"),
        };

        var batch = await new OutboxDispatchService(outbox, broker)
            .DispatchAsync(100, MaxAttempts, Token);

        batch.Dispatched.ShouldBe(1);
        outbox.Messages.Select(m => m.DispatchedAt is not null).ShouldBe([true, false, false]);
        outbox.Saved.ShouldBe([outbox.Messages[0]]);
    }

    [Fact]
    public async Task Dispatch_AFullBatch_IsSavedOnce()
    {
        var outbox = new FakeOutbox([.. Enumerable.Range(0, 100).Select(_ => Event("a"))]);

        await new OutboxDispatchService(outbox, new FakeBroker())
            .DispatchAsync(100, MaxAttempts, Token);

        outbox.Saves.ShouldBe(1);
        outbox.Saved.Count.ShouldBe(100);
    }

    [Fact]
    public async Task Dispatch_WhenShutDownInterruptsABatch_SavesWhatWasConfirmed()
    {
        using var stopping = new CancellationTokenSource();
        var outbox = new FakeOutbox(Event("a"), Event("b"), Event("c"));
        var broker = new FakeBroker
        {
            Answer = m =>
            {
                if (m.Type == "b")
                {
                    stopping.Cancel();
                    stopping.Token.ThrowIfCancellationRequested();
                }

                return PublishResult.Accepted;
            },
        };

        await Should.ThrowAsync<OperationCanceledException>(() =>
            new OutboxDispatchService(outbox, broker)
                .DispatchAsync(100, MaxAttempts, stopping.Token));

        outbox.Saved.ShouldBe([outbox.Messages[0]], "otherwise it is sent twice");
        outbox.Messages[1].AttemptCount.ShouldBe(0);
    }

    [Fact]
    public async Task Dispatch_WithARefusedEvent_SendsTheOthersAndGivesUpOnItAtTheLimit()
    {
        var outbox = new FakeOutbox(Event("bad"), Event("good"));
        var broker = new FakeBroker
        {
            Answer = m => m.Type == "bad" ? PublishResult.Rejected("too large") : PublishResult.Accepted,
        };
        var service = new OutboxDispatchService(outbox, broker);

        var first = await service.DispatchAsync(100, MaxAttempts, Token);

        first.Dispatched.ShouldBe(1);
        first.Rejected.ShouldBe(1);

        for (var pass = 0; pass < 20; pass++)
        {
            await service.DispatchAsync(100, MaxAttempts, Token);
        }

        var bad = outbox.Messages.Single(m => m.Type == "bad");
        bad.AttemptCount.ShouldBe(MaxAttempts);
        bad.LastError.ShouldBe("too large");
        bad.DispatchedAt.ShouldBeNull();
    }

    [Theory]
    [InlineData(3, 2, true)]
    [InlineData(2, 2, true)]
    [InlineData(1, 2, false)]
    [InlineData(0, 2, false)]
    public async Task Dispatch_ReportsMoreOnlyAfterAFullBatch(int queued, int batchSize, bool expected)
    {
        var outbox = new FakeOutbox([.. Enumerable.Range(0, queued).Select(_ => Event("a"))]);

        var batch = await new OutboxDispatchService(outbox, new FakeBroker())
            .DispatchAsync(batchSize, MaxAttempts, Token);

        batch.HasMore.ShouldBe(expected);
    }

    [Fact]
    public async Task Dispatch_AFullBatchWithARefusal_DoesNotAskForMoreAtOnce()
    {
        // The refused event is still pending. Fetching again immediately would run through all of
        // its attempts within a second.
        var outbox = new FakeOutbox(Event("bad"), Event("good"));
        var broker = new FakeBroker
        {
            Answer = m => m.Type == "bad" ? PublishResult.Rejected("no") : PublishResult.Accepted,
        };

        var batch = await new OutboxDispatchService(outbox, broker)
            .DispatchAsync(2, MaxAttempts, Token);

        batch.HasMore.ShouldBeFalse();
    }

    [Fact]
    public async Task Dispatch_WhenShutDownStartsDuringAPublish_StillRecordsIt()
    {
        using var stopping = new CancellationTokenSource();
        var outbox = new FakeOutbox(Event("a"));
        var broker = new FakeBroker
        {
            Answer = _ =>
            {
                stopping.Cancel();

                return PublishResult.Accepted;
            },
        };

        await new OutboxDispatchService(outbox, broker)
            .DispatchAsync(100, MaxAttempts, stopping.Token);

        outbox.Saved.ShouldHaveSingleItem("otherwise it is sent twice");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static OutboxMessage Event(string type) =>
        OutboxMessage.Queue(Guid.CreateVersion7(), type, "{}", Now).Value;

    private sealed class FakeBroker : IEventPublisher
    {
        public Func<OutboxMessage, PublishResult> Answer { get; set; } = _ => PublishResult.Accepted;

        public List<OutboxMessage> Offered { get; } = [];

        public Task<PublishResult> PublishAsync(
            OutboxMessage message,
            CancellationToken cancellationToken)
        {
            Offered.Add(message);

            return Task.FromResult(Answer(message));
        }
    }

    private sealed class FakeOutbox(params OutboxMessage[] messages) : IOutboxReader
    {
        private readonly List<OutboxMessage> _marked = [];

        public OutboxMessage[] Messages => messages;

        /// <summary>The marks that were stored, not only made.</summary>
        public List<OutboxMessage> Saved { get; } = [];

        public int Saves { get; private set; }

        public Task<IReadOnlyList<OutboxMessage>> ListPendingAsync(
            int batchSize,
            int maxAttempts,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OutboxMessage>>(
            [
                .. messages
                    .Where(m => m.DispatchedAt is null && m.AttemptCount < maxAttempts)
                    .Take(batchSize),
            ]);

        public void MarkDispatched(OutboxMessage message)
        {
            message.MarkDispatched(Now);
            _marked.Add(message);
        }

        public void MarkFailed(OutboxMessage message, string? error)
        {
            message.MarkFailed(error);
            _marked.Add(message);
        }

        public Task SaveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Saved.AddRange(_marked);
            _marked.Clear();
            Saves++;

            return Task.CompletedTask;
        }
    }
}
