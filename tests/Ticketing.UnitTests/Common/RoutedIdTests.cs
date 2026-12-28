using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;

namespace Ticketing.UnitTests.Common;

[Trait("Category", "Unit")]
public sealed class RoutedIdTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(65_536)]
    [InlineData(int.MaxValue)]
    public void SliceOf_CreatedId_ReturnsItsSlice(int slice) =>
        RoutedId.SliceOf(RoutedId.Create(slice)).ShouldBe(slice);

    [Fact]
    public void SliceOf_IdMadeBeforeSlicesExisted_IsTheFirst() =>
        RoutedId.SliceOf(Guid.CreateVersion7()).ShouldBe(RoutedId.First);

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff")]
    [InlineData("0199a000-0000-8000-8000-000000000000")]
    [InlineData("0199a000-0000-8000-8000-0000ffffffff")]
    public void SliceOf_MadeUpId_IsTheFirst(string id) =>
        RoutedId.SliceOf(Guid.Parse(id)).ShouldBe(RoutedId.First);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Create_SliceBelowTheFirst_Throws(int slice) =>
        Should.Throw<ArgumentOutOfRangeException>(() => RoutedId.Create(slice));

    [Fact]
    public void Create_AnotherSlice_IsAValidVersion8Uuid()
    {
        var id = RoutedId.Create(7);

        id.Version.ShouldBe(8);
        (id.Variant & 0b1100).ShouldBe(0b1000);
    }

    [Fact]
    public void Create_ManyInOneSlice_NeverRepeats()
    {
        var ids = Enumerable.Range(0, 100_000).Select(_ => RoutedId.Create(9)).ToHashSet();

        ids.Count.ShouldBe(100_000);
    }

    [Fact]
    public void Create_EverythingSoldForAProduct_StaysInItsSlice()
    {
        // One id anywhere in this chain that fell back to the first slice would be looked up in the
        // wrong database.
        const int Slice = 12;
        var organizationId = Guid.CreateVersion7();
        var now = DateTimeOffset.UnixEpoch.AddYears(57);

        var product = Product.Create(
            organizationId, Guid.CreateVersion7(), "Show", ProductKind.Event, null, 10, slice: Slice).Value;
        var slot = Slot.Create(
            organizationId, product.Id, now.AddDays(1), now.AddDays(1).AddHours(1), null, now.AddDays(1)).Value;
        var type = TicketType.Create(
            organizationId, product.Id, "ADULT", "Adult", Money.Of(5m, Currency.Usd), 1, 5).Value;
        var pool = InventoryPool.Open(organizationId, slot.Id, 10).Value;
        var hold = Hold.Place(
            organizationId, pool.Id, slot.Id, type.Id, 1, now, now.AddMinutes(5)).Value;
        var cart = Cart.Open(organizationId, null, null, now, slot.Id).Value;
        var line = OrderLine.Freeze(slot.Id, type.Id, hold.Id, 1, 5m, 5m, "USD", "[]").Value;
        var order = Order.Create(organizationId, cart.Id, null, null, "USD", [line], now).Value;
        var ticket = Ticket.Issue(
            organizationId, order.Id, line.Id, slot.Id, type.Id, now, now.AddDays(2), now).Value;
        var refund = Refund.Record(
            organizationId, order.Id, "Asked", 5m, 0m, "USD", "someone", now).Value;

        Guid[] ids =
        [
            product.Id, slot.Id, type.Id, pool.Id, hold.Id, cart.Id, line.Id, order.Id, ticket.Id,
            refund.Id,
        ];

        ids.ShouldAllBe(id => RoutedId.SliceOf(id) == Slice);
    }
}
