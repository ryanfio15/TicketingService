using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Venues;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Tickets;

/// <summary>
/// Invariant 2: two concurrent scans of one ticket produce exactly one <c>Accepted</c>.
/// </summary>
/// <remarks>
/// Required by CLAUDE.md, and the reason redemption is one guarded UPDATE rather than a method on
/// the aggregate. Run against real SQL Server, because what is being tested is the statement's
/// behaviour under contention — an in-memory provider would pass whatever the C# happened to do.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class RedemptionConcurrencyTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _venueId;
    private Guid _slotId;
    private Guid _ticketTypeId;

    public RedemptionConcurrencyTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory
        {
            TenantOverride = new TestTenantContext(),
        };

        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        _factory.StartHost();

        _factory.TenantOverride!.OrganizationId = _organizationId;
        await SeedAsync();
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Redeem_With1000ParallelScansOfOneTicket_AdmitsExactlyOnce()
    {
        // The headline guarantee. A thousand gates, one ticket, one admission -- and the counter
        // has to agree afterwards, because a counter that drifts is how a ticket becomes
        // admissible twice tomorrow.
        var ticket = await IssueTicketAsync(maxRedemptions: 1);
        var now = DateTimeOffset.UtcNow;

        var scans = Enumerable
            .Range(0, 1_000)
            .Select(_ => Task.Run(
                async () =>
                {
                    await using var scope = _factory.Services.CreateAsyncScope();
                    var repository = scope.ServiceProvider
                        .GetRequiredService<ITicketRedemptionRepository>();

                    return await repository.TryRedeemAsync(
                        ticket.Code, ticket.Version, _venueId, now, Token);
                },
                Token))
            .ToList();

        var results = await Task.WhenAll(scans);

        results.Count(r => r is not null).ShouldBe(1, "exactly one gate admits the holder");

        await using var context = _fixture.CreateContext(Tenant());
        var stored = await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticket.Id, Token);

        stored.RedemptionCount.ShouldBe(1, "the counter must match the admissions granted");
        stored.Status.ShouldBe(TicketStatus.Redeemed);
    }

    [Fact]
    public async Task Redeem_AMultiEntryPass_AdmitsExactlyItsLimit()
    {
        // The awkward case the single-entry test cannot catch: an off-by-one in
        // `RedemptionCount < MaxRedemptions` would let a three-entry pass in four times, and
        // nothing about one-entry tickets would notice.
        var ticket = await IssueTicketAsync(maxRedemptions: 3);
        var now = DateTimeOffset.UtcNow;

        var scans = Enumerable
            .Range(0, 50)
            .Select(_ => Task.Run(
                async () =>
                {
                    await using var scope = _factory.Services.CreateAsyncScope();
                    var repository = scope.ServiceProvider
                        .GetRequiredService<ITicketRedemptionRepository>();

                    return await repository.TryRedeemAsync(
                        ticket.Code, ticket.Version, _venueId, now, Token);
                },
                Token))
            .ToList();

        var results = await Task.WhenAll(scans);

        results.Count(r => r is not null).ShouldBe(3);

        await using var context = _fixture.CreateContext(Tenant());
        var stored = await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticket.Id, Token);

        stored.RedemptionCount.ShouldBe(3);
        stored.Status.ShouldBe(TicketStatus.Redeemed, "the last entry uses the pass up");
    }

    [Fact]
    public async Task Redeem_AtAnotherVenue_AdmitsNobodyAndLeavesTheCounterAlone()
    {
        // The venue guard. A ticket for one building must not open another, and crucially must
        // not have its counter touched in the attempt -- otherwise a scan at the wrong gate
        // quietly spends an entry the holder still needs.
        var ticket = await IssueTicketAsync(maxRedemptions: 1);

        await using var scope = _factory.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITicketRedemptionRepository>();

        var admitted = await repository.TryRedeemAsync(
            ticket.Code, ticket.Version, Guid.CreateVersion7(), DateTimeOffset.UtcNow, Token);

        admitted.ShouldBeNull();

        await using var context = _fixture.CreateContext(Tenant());
        var stored = await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticket.Id, Token);

        stored.RedemptionCount.ShouldBe(0);
        stored.Status.ShouldBe(TicketStatus.Issued);
    }

    [Fact]
    public async Task Redeem_OutsideTheEntryWindow_AdmitsNobody()
    {
        var ticket = await IssueTicketAsync(maxRedemptions: 1);

        await using var scope = _factory.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITicketRedemptionRepository>();

        var tooEarly = await repository.TryRedeemAsync(
            ticket.Code, ticket.Version, _venueId, ticket.ValidFrom.AddMinutes(-1), Token);

        var tooLate = await repository.TryRedeemAsync(
            ticket.Code, ticket.Version, _venueId, ticket.ValidTo.AddMinutes(1), Token);

        tooEarly.ShouldBeNull();
        tooLate.ShouldBeNull();
    }

    [Fact]
    public async Task Redeem_WithAnOldVersion_AdmitsNobody()
    {
        // A reissued ticket's old barcode. The code still resolves, which is why the statement
        // tests the version too.
        var ticket = await IssueTicketAsync(maxRedemptions: 1);

        await using var scope = _factory.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITicketRedemptionRepository>();

        var admitted = await repository.TryRedeemAsync(
            ticket.Code, ticket.Version + 1, _venueId, DateTimeOffset.UtcNow, Token);

        admitted.ShouldBeNull();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private async Task<Ticket> IssueTicketAsync(int maxRedemptions)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var now = DateTimeOffset.UtcNow;

        var ticket = Ticket.Issue(
            _organizationId,
            Guid.CreateVersion7(),
            Guid.CreateVersion7(),
            _slotId,
            _ticketTypeId,
            now.AddHours(-1),
            now.AddHours(4),
            now,
            maxRedemptions).Value;

        context.Tickets.Add(ticket);
        await context.SaveChangesAsync(Token);

        return ticket;
    }

    private async Task SeedAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        var venue = Venue.Create(_organizationId, "Gate Venue", "America/New_York", 5_000).Value;
        venue.SetTaxJurisdiction("US-NY");

        var product = Product.Create(
            _organizationId, venue.Id, "Gate Product", ProductKind.Event, null, 2_000).Value;

        var start = DateTimeOffset.UtcNow.AddHours(1);
        var slot = Slot.Create(
            _organizationId, product.Id, start, start.AddHours(3), null, start).Value;

        var adult = TicketType.Create(
            _organizationId, product.Id, "ADULT", "Adult",
            Money.Of(25.00m, Currency.Usd), 1, 50).Value;

        context.Venues.Add(venue);
        context.Products.Add(product);
        context.Slots.Add(slot);
        context.TicketTypes.Add(adult);
        await context.SaveChangesAsync(Token);

        _venueId = venue.Id;
        _slotId = slot.Id;
        _ticketTypeId = adult.Id;
    }
}
