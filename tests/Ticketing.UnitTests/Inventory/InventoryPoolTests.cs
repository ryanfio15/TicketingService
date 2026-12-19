using System.Reflection;
using Shouldly;
using Ticketing.Domain.Inventory;

namespace Ticketing.UnitTests.Inventory;

/// <summary>
/// Pool creation rules, and the structural guarantee that counters cannot be changed from C#.
/// </summary>
[Trait("Category", "Unit")]
public sealed class InventoryPoolTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid SlotId = Guid.CreateVersion7();

    [Fact]
    public void Open_WithCapacity_StartsWithNothingHeldOrSold()
    {
        var result = InventoryPool.Open(Org, SlotId, capacity: 100);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Capacity.ShouldBe(100);
        result.Value.Held.ShouldBe(0);
        result.Value.Sold.ShouldBe(0);
        result.Value.Available.ShouldBe(100);
        result.Value.ChannelId.ShouldBeNull();
    }

    [Fact]
    public void Open_WithZeroCapacity_IsAllowed()
    {
        // A slot that exists but is not yet on sale is a real state. Refusing it would push
        // callers into creating the slot without a pool, which fails later and less clearly.
        var result = InventoryPool.Open(Org, SlotId, capacity: 0);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Available.ShouldBe(0);
    }

    [Fact]
    public void Open_WithNegativeCapacity_ReturnsCapacityNegative()
    {
        var result = InventoryPool.Open(Org, SlotId, capacity: -1);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(InventoryErrors.CapacityNegative);
    }

    [Fact]
    public void Open_WithoutAnOrganization_ReturnsOrganizationRequired()
    {
        var result = InventoryPool.Open(Guid.Empty, SlotId, capacity: 10);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(InventoryErrors.OrganizationRequired);
    }

    [Fact]
    public void Open_WithoutASlot_ReturnsSlotRequired()
    {
        var result = InventoryPool.Open(Org, Guid.Empty, capacity: 10);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(InventoryErrors.SlotRequired);
    }

    [Fact]
    public void Open_ForAChannel_RecordsTheAllotmentOwner()
    {
        var channelId = Guid.CreateVersion7();

        var result = InventoryPool.Open(Org, SlotId, capacity: 500, channelId);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ChannelId.ShouldBe(channelId);
    }

    [Fact]
    public void InventoryPool_ExposesNoWayToChangeItsCounters()
    {
        // Invariant 1 asserted as a property of the type, not of a call site. A public Hold(),
        // Release() or SetCapacity() here would be a read-check-write in C#: correct in a unit
        // test and wrong the moment two buyers arrive at once. Every counter change belongs in
        // IInventoryRepository's conditional SQL.
        //
        // This test exists because the mistake is so natural to make. Someone adding
        // `pool.Hold(2)` for convenience would not be obviously wrong to a reviewer, and nothing
        // else in the suite would fail.
        var mutators = typeof(InventoryPool)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .ToList();

        mutators.ShouldBeEmpty(
            "InventoryPool must expose no instance methods. Counter changes go through "
            + "IInventoryRepository's conditional SQL (CLAUDE.md invariant 1), so a method here "
            + "would be a read-check-write that oversells under contention.");
    }

    [Fact]
    public void InventoryPool_HasNoPubliclySettableCounters()
    {
        var settable = typeof(InventoryPool)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod?.IsPublic == true)
            .Select(p => p.Name)
            .ToList();

        settable.ShouldBeEmpty("Inventory counters must not be settable from outside the aggregate.");
    }
}
