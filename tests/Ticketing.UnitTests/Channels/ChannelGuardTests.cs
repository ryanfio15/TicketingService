using NSubstitute;
using Shouldly;
using Ticketing.Application.Channels;
using Ticketing.Domain.Channels;

namespace Ticketing.UnitTests.Channels;

/// <summary>
/// The answers <see cref="ChannelGuard"/> gives the selling paths (spec section 8).
/// </summary>
/// <remarks>
/// The repository is substituted because it is a port; the policy itself is real. The cases that
/// matter are the two ends: a caller with no channel claim must not be refused, and a caller
/// whose claim names nothing must not be let through.
/// </remarks>
[Trait("Category", "Unit")]
public sealed class ChannelGuardTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid ChannelId = Guid.CreateVersion7();
    private static readonly Guid ProductId = Guid.CreateVersion7();
    private static readonly DateTimeOffset SlotStart = new(2027, 6, 1, 19, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ResolveAsync_WithNoChannelClaim_SucceedsWithNullPolicy()
    {
        var channels = Substitute.For<IChannelRepository>();
        var guard = new ChannelGuard(channels);

        var result = await guard.ResolveAsync(Org, channelId: null, TestContext.Current.CancellationToken);

        // Staff tokens carry no channel_id. Refusing them would stop the box office selling.
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeNull();

        // And it must not go to the database to find that out.
        await channels.DidNotReceive()
            .FindPolicyAsync(
                Arg.Any<Guid>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveAsync_WithUnknownChannel_ReturnsNotFound()
    {
        var channels = Substitute.For<IChannelRepository>();
        channels.FindPolicyAsync(Org, ChannelId, Arg.Any<CancellationToken>())
            .Returns((ChannelPolicy?)null);

        var guard = new ChannelGuard(channels);

        var result = await guard.ResolveAsync(Org, ChannelId, TestContext.Current.CancellationToken);

        // A token naming another tenant's channel is not told it exists.
        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.NotFound);
    }

    [Fact]
    public async Task ForNewCartAsync_WithSuspendedChannel_ReturnsSuspended()
    {
        var guard = GuardReturning(Policy(status: ChannelStatus.Suspended));

        var result = await guard.ForNewCartAsync(Org, ChannelId, TestContext.Current.CancellationToken);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.Suspended);
    }

    [Fact]
    public async Task ResolveAsync_WithSuspendedChannel_StillSucceeds()
    {
        var guard = GuardReturning(Policy(status: ChannelStatus.Suspended));

        // Suspension stops *new* carts only. A buyer part-way through checkout has units held and
        // possibly money moving; refusing them would strand both to no benefit.
        var result = await guard.ResolveAsync(Org, ChannelId, TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.IsActive.ShouldBeFalse();
    }

    [Fact]
    public void MaySellSlot_WithNoPolicy_Succeeds()
    {
        var guard = new ChannelGuard(Substitute.For<IChannelRepository>());

        guard.MaySellSlot(null, ProductId, SlotStart, SlotStart.AddDays(-1))
            .IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void MaySellSlot_WithProductOutsideCatalog_ReturnsProductNotInCatalog()
    {
        var guard = new ChannelGuard(Substitute.For<IChannelRepository>());
        var policy = Policy(
            catalogMode: ChannelCatalogMode.ListedOnly,
            catalogProductIds: [Guid.CreateVersion7()]);

        var result = guard.MaySellSlot(policy, ProductId, SlotStart, SlotStart.AddDays(-1));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.ProductNotInCatalog);
    }

    [Fact]
    public void MaySellSlot_AfterTheChannelsOwnCutoff_ReturnsSalesWindowClosed()
    {
        var guard = new ChannelGuard(Substitute.For<IChannelRepository>());
        var policy = Policy(salesWindowOffsetMinutes: 24 * 60);

        // The slot is still on sale; this channel is not.
        var result = guard.MaySellSlot(policy, ProductId, SlotStart, SlotStart.AddHours(-1));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.SalesWindowClosed);
    }

    [Fact]
    public void MaySellSlot_ReportsTheCatalogBeforeTheWindow()
    {
        var guard = new ChannelGuard(Substitute.For<IChannelRepository>());
        var policy = Policy(
            catalogMode: ChannelCatalogMode.ListedOnly,
            catalogProductIds: [],
            salesWindowOffsetMinutes: 24 * 60);

        // Both rules are broken. The catalogue is the one the operator must fix: a closed window
        // reopens for the next slot, while a product nobody listed never becomes sellable.
        var result = guard.MaySellSlot(policy, ProductId, SlotStart, SlotStart.AddHours(-1));

        result.Error.ShouldBe(ChannelErrors.ProductNotInCatalog);
    }

    [Fact]
    public void WithinOrderLimit_CountsTheWholeBasket()
    {
        var guard = new ChannelGuard(Substitute.For<IChannelRepository>());
        var policy = Policy(maxTicketsPerOrder: 4);

        guard.WithinOrderLimit(policy, 4).IsSuccess.ShouldBeTrue();

        var result = guard.WithinOrderLimit(policy, 5);
        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.OrderLimitExceeded);
    }

    [Fact]
    public void WithinOrderLimit_WithNoCap_AllowsAnything()
    {
        var guard = new ChannelGuard(Substitute.For<IChannelRepository>());

        guard.WithinOrderLimit(Policy(maxTicketsPerOrder: null), 500).IsSuccess.ShouldBeTrue();
        guard.WithinOrderLimit(null, 500).IsSuccess.ShouldBeTrue();
    }

    private static ChannelGuard GuardReturning(ChannelPolicy policy)
    {
        var channels = Substitute.For<IChannelRepository>();
        channels.FindPolicyAsync(Org, ChannelId, Arg.Any<CancellationToken>()).Returns(policy);

        return new ChannelGuard(channels);
    }

    private static ChannelPolicy Policy(
        ChannelStatus status = ChannelStatus.Active,
        ChannelCatalogMode catalogMode = ChannelCatalogMode.AllProducts,
        IReadOnlyCollection<Guid>? catalogProductIds = null,
        int salesWindowOffsetMinutes = 0,
        int? maxTicketsPerOrder = null) => new(
        ChannelId,
        "WEB",
        ChannelType.Web,
        status,
        ChannelPaymentMode.Collected,
        catalogMode,
        catalogProductIds ?? [],
        salesWindowOffsetMinutes,
        maxTicketsPerOrder,
        HoldMinutesOverride: null,
        RateLimitTier: null,
        PartnerId: null);
}
