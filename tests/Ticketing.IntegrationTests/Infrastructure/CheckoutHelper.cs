using System.Net;
using System.Net.Http.Json;
using Ticketing.Application.Orders;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Venues;

namespace Ticketing.IntegrationTests.Infrastructure;

/// <summary>
/// Drives a purchase over HTTP for tests whose subject is what happens *after* checkout.
/// </summary>
/// <remarks>
/// Shared rather than copied so that a change to the purchase contract breaks one place. It
/// deliberately exercises the real endpoints, including the <c>Idempotency-Key</c> each one
/// requires, instead of inserting orders directly: a test that seeds an order by hand cannot
/// notice when checkout stops producing the shape the rest of the system expects.
/// </remarks>
internal static class CheckoutHelper
{
    /// <summary>A seeded product that can be sold.</summary>
    /// <param name="VenueId">The venue.</param>
    /// <param name="ProductId">The product.</param>
    /// <param name="SlotId">A slot 30 days out, lasting two hours.</param>
    /// <param name="TicketTypeId">An adult ticket type at 25.00 USD.</param>
    internal sealed record SellableProduct(
        Guid VenueId,
        Guid ProductId,
        Guid SlotId,
        Guid TicketTypeId);

    /// <summary>Seeds a venue, product, slot, ticket type and inventory pool.</summary>
    /// <param name="fixture">The database fixture.</param>
    /// <param name="tenant">Tenant context for the seeding connection.</param>
    /// <param name="organizationId">The owning organization.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <param name="capacity">Units in the pool.</param>
    /// <returns>The identifiers a purchase needs.</returns>
    public static async Task<SellableProduct> SeedSellableProductAsync(
        DatabaseFixture fixture,
        TestTenantContext tenant,
        Guid organizationId,
        CancellationToken cancellationToken,
        int capacity = 100)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        await using var context = fixture.CreateContext(tenant);

        var venue = Venue.Create(organizationId, "Helper Venue", "America/New_York", 500).Value;
        venue.SetTaxJurisdiction("US-NY");

        var product = Product.Create(
            organizationId, venue.Id, "Helper Product", ProductKind.Event, null, capacity).Value;

        var start = DateTimeOffset.UtcNow.AddDays(30);
        var slot = Slot.Create(
            organizationId, product.Id, start, start.AddHours(2), null, start).Value;

        var adult = TicketType.Create(
            organizationId, product.Id, "ADULT", "Adult",
            Money.Of(25.00m, Currency.Usd), 1, 50).Value;

        var pool = InventoryPool.Open(organizationId, slot.Id, capacity).Value;

        context.Venues.Add(venue);
        context.Products.Add(product);
        context.Slots.Add(slot);
        context.TicketTypes.Add(adult);
        context.InventoryPools.Add(pool);

        await context.SaveChangesAsync(cancellationToken);

        return new SellableProduct(venue.Id, product.Id, slot.Id, adult.Id);
    }

    /// <summary>Opens a cart.</summary>
    /// <param name="client">An authenticated client.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The new cart's id.</returns>
    public static async Task<Guid> CreateCartAsync(
        HttpClient client,
        CancellationToken cancellationToken)
    {
        using var response = await PostJsonAsync(
            client, "/api/v1/carts", new CreateCartRequest(), cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        var cart = await response.Content.ReadTicketingJsonAsync<CartResponse>(cancellationToken);

        return cart!.Id;
    }

    /// <summary>Adds a line, which places the hold.</summary>
    /// <param name="client">An authenticated client.</param>
    /// <param name="cartId">The cart.</param>
    /// <param name="slotId">The slot to hold against.</param>
    /// <param name="ticketTypeId">The admission category.</param>
    /// <param name="quantity">How many units.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    public static async Task AddItemAsync(
        HttpClient client,
        Guid cartId,
        Guid slotId,
        Guid ticketTypeId,
        int quantity,
        CancellationToken cancellationToken)
    {
        using var response = await PostJsonAsync(
            client,
            $"/api/v1/carts/{cartId}/items",
            new AddCartItemRequest(slotId, ticketTypeId, quantity),
            cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>Checks the cart out, creating a pending order.</summary>
    /// <param name="client">An authenticated client.</param>
    /// <param name="cartId">The cart.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The order's id.</returns>
    public static async Task<Guid> CheckoutAsync(
        HttpClient client,
        Guid cartId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/carts/{cartId}/checkout");

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        using var response = await client.SendAsync(request, cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var checkout = await response.Content
            .ReadTicketingJsonAsync<CheckoutResponse>(cancellationToken);

        return checkout!.Order.Id;
    }

    private static Task<HttpResponseMessage> PostJsonAsync<T>(
        HttpClient client,
        string path,
        T body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);

        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return client.SendAsync(request, cancellationToken);
    }
}
