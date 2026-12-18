using Shouldly;
using Ticketing.Domain.Catalog;

namespace Ticketing.UnitTests.Catalog;

/// <summary>
/// Product rules, including the publish gate from spec section 12.6. Test-first territory:
/// publishing an unsellable product would put inventory on sale that cannot be fulfilled.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProductTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid VenueId = Guid.CreateVersion7();

    private static readonly ProductReadiness Sellable = new(
        TicketTypeCount: 2,
        EveryTicketTypeHasAPrice: true,
        FutureSlotCount: 5);

    [Fact]
    public void Create_WithValidInput_StartsInDraft()
    {
        var product = CreateProduct();

        product.IsSuccess.ShouldBeTrue();

        // A product must never be born sellable: capacity, prices and slots are configured
        // afterwards, and Draft is what stops it being sold meanwhile.
        product.Value.Status.ShouldBe(ProductStatus.Draft);
    }

    [Fact]
    public void Create_WithEmptyVenue_ReturnsVenueRequired()
    {
        var result = Product.Create(Org, Guid.Empty, "Nowhere", ProductKind.Event, null, 10);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ProductErrors.VenueRequired);
    }

    [Fact]
    public void Create_WithUndefinedKind_ReturnsKindInvalid()
    {
        // Guards against a client sending an out-of-range integer for the enum.
        var result = Product.Create(Org, VenueId, "Odd", (ProductKind)99, null, 10);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ProductErrors.KindInvalid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Create_WithNonPositiveCapacity_ReturnsCapacityInvalid(int capacity)
    {
        var result = Product.Create(Org, VenueId, "Free For All", ProductKind.Event, null, capacity);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ProductErrors.CapacityInvalid);
    }

    [Fact]
    public void Publish_WhenSellable_MovesToPublished()
    {
        var product = CreateProduct().Value;

        var result = product.Publish(Sellable);

        result.IsSuccess.ShouldBeTrue();
        product.Status.ShouldBe(ProductStatus.Published);
    }

    [Fact]
    public void Publish_WithNoTicketTypes_IsRefused()
    {
        var product = CreateProduct().Value;

        var result = product.Publish(Sellable with { TicketTypeCount = 0 });

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ProductErrors.NoTicketTypes);
        product.Status.ShouldBe(ProductStatus.Draft);
    }

    [Fact]
    public void Publish_WithAnUnpricedTicketType_IsRefused()
    {
        // A ticket type with no price would otherwise be sold for nothing.
        var product = CreateProduct().Value;

        var result = product.Publish(Sellable with { EveryTicketTypeHasAPrice = false });

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ProductErrors.TicketTypeWithoutPrice);
        product.Status.ShouldBe(ProductStatus.Draft);
    }

    [Fact]
    public void Publish_WithNoFutureSlots_IsRefused()
    {
        // Every slot in the past means nothing is actually for sale.
        var product = CreateProduct().Value;

        var result = product.Publish(Sellable with { FutureSlotCount = 0 });

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ProductErrors.NoFutureSlots);
        product.Status.ShouldBe(ProductStatus.Draft);
    }

    [Fact]
    public void Publish_WhenAlreadyPublished_IsIdempotent()
    {
        // A retried request after a dropped response must not fail.
        var product = CreateProduct().Value;
        product.Publish(Sellable);

        var again = product.Publish(Sellable);

        again.IsSuccess.ShouldBeTrue();
        product.Status.ShouldBe(ProductStatus.Published);
    }

    [Fact]
    public void Publish_WhenAlreadyPublished_DoesNotRecheckReadiness()
    {
        // Once published, a product stays published even if its configuration later changes,
        // so re-publishing must not re-run the gate and flip it back to Draft.
        var product = CreateProduct().Value;
        product.Publish(Sellable);

        var again = product.Publish(new ProductReadiness(0, false, 0));

        again.IsSuccess.ShouldBeTrue();
        product.Status.ShouldBe(ProductStatus.Published);
    }

    [Fact]
    public void Publish_WhenArchived_IsRefused()
    {
        var product = CreateProduct().Value;
        product.Archive();

        var result = product.Publish(Sellable);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ProductErrors.ArchivedIsReadOnly);
        product.Status.ShouldBe(ProductStatus.Archived);
    }

    [Fact]
    public void Update_WhenArchived_IsRefused()
    {
        // Archived products exist so historical orders still resolve. Renaming one would
        // rewrite what past buyers were sold.
        var product = CreateProduct().Value;
        product.Archive();

        var result = product.Update("New Name", null, 50);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ProductErrors.ArchivedIsReadOnly);
        product.Name.ShouldBe("Evening Show");
    }

    [Fact]
    public void Update_WhenPublished_IsAllowed()
    {
        // Editing a published product's copy is ordinary admin work and must not require
        // unpublishing it.
        var product = CreateProduct().Value;
        product.Publish(Sellable);

        var result = product.Update("Renamed While Live", "New copy", 300);

        result.IsSuccess.ShouldBeTrue();
        product.Name.ShouldBe("Renamed While Live");
        product.Status.ShouldBe(ProductStatus.Published);
    }

    [Fact]
    public void Archive_IsIdempotent()
    {
        var product = CreateProduct().Value;

        product.Archive().IsSuccess.ShouldBeTrue();
        product.Archive().IsSuccess.ShouldBeTrue();
        product.Status.ShouldBe(ProductStatus.Archived);
    }

    [Fact]
    public void Update_WithBlankDescription_ClearsItRatherThanStoringWhitespace()
    {
        var product = CreateProduct().Value;

        product.Update("Evening Show", "   ", 100).IsSuccess.ShouldBeTrue();

        product.Description.ShouldBeNull();
    }

    private static Domain.Common.Result<Product> CreateProduct() =>
        Product.Create(Org, VenueId, "Evening Show", ProductKind.Event, "Nightly", 100);
}
