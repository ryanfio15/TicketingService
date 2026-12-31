using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ticketing.Contracts;

namespace Ticketing.Store.Services;

/// <summary>
/// What a shopper's basket needs from the API: carts, checkout and the order it becomes.
/// </summary>
/// <remarks>
/// <para>
/// Separate from <see cref="StoreCatalog"/> because the two differ in what they can do, not merely
/// in what they read. Everything the catalog reaches is something the organization chose to
/// publish and nothing there can change anything; this one places holds on real inventory and
/// starts real payments, under the channel's own credentials (ADR 0029).
/// </para>
/// <para>
/// <strong>No card detail passes through here, ever</strong> (invariant 6). Checkout asks the API
/// for a provider-hosted page and gets back a URL to send the shopper to; this storefront never
/// renders a card field and never sees what is typed into one (ADR 0032).
/// </para>
/// </remarks>
/// <param name="http">The API client, with the channel token already attached.</param>
/// <param name="json">The shared serialisation options (ADR 0006).</param>
/// <param name="logger">Log sink.</param>
public sealed partial class StoreBasket(
    HttpClient http,
    JsonSerializerOptions json,
    ILogger<StoreBasket> logger)
{
    private const string Version = "api/v1";

    /// <summary>Reads a cart.</summary>
    /// <param name="cartId">The cart.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The cart, or a failure when it has gone or cannot be read.</returns>
    public Task<BasketResult<CartResponse>> GetCartAsync(
        Guid cartId,
        CancellationToken cancellationToken) =>
        SendAsync<CartResponse>(
            new HttpRequestMessage(HttpMethod.Get, $"{Version}/carts/{cartId}"),
            cancellationToken);

    /// <summary>Opens a cart.</summary>
    /// <param name="slotId">
    /// The date the shopper is about to add. Sent so the order is kept with that event, which is
    /// what makes paying for it fast when events are spread over several databases.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The new cart, or a failure.</returns>
    public Task<BasketResult<CartResponse>> CreateCartAsync(
        Guid slotId,
        CancellationToken cancellationToken) =>
        SendAsync<CartResponse>(
            Idempotent(
                new HttpRequestMessage(HttpMethod.Post, $"{Version}/carts")
                {
                    Content = JsonContent.Create(
                        new CreateCartRequest(CustomerReference: null, SlotId: slotId), options: json),
                }),
            cancellationToken);

    /// <summary>Adds tickets to a cart, which places a hold on the units.</summary>
    /// <param name="cartId">The cart.</param>
    /// <param name="slotId">The date.</param>
    /// <param name="ticketTypeId">The kind of ticket.</param>
    /// <param name="quantity">How many.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The cart as it now stands, or why the units could not be held.</returns>
    public Task<BasketResult<CartResponse>> AddAsync(
        Guid cartId,
        Guid slotId,
        Guid ticketTypeId,
        int quantity,
        CancellationToken cancellationToken) =>
        SendAsync<CartResponse>(
            Idempotent(
                new HttpRequestMessage(HttpMethod.Post, $"{Version}/carts/{cartId}/items")
                {
                    Content = JsonContent.Create(
                        new AddCartItemRequest(slotId, ticketTypeId, quantity), options: json),
                }),
            cancellationToken);

    /// <summary>Removes a line, releasing its hold.</summary>
    /// <param name="cartId">The cart.</param>
    /// <param name="itemId">The line.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The cart as it now stands, or a failure.</returns>
    public Task<BasketResult<CartResponse>> RemoveAsync(
        Guid cartId,
        Guid itemId,
        CancellationToken cancellationToken) =>
        SendAsync<CartResponse>(
            new HttpRequestMessage(HttpMethod.Delete, $"{Version}/carts/{cartId}/items/{itemId}"),
            cancellationToken);

    /// <summary>Checks the basket out and asks for a provider-hosted payment page.</summary>
    /// <param name="cartId">The cart.</param>
    /// <param name="successUrl">Where the provider returns the shopper once they have paid.</param>
    /// <param name="cancelUrl">Where to send them if they change their mind.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The order and the page to send the shopper to, or why it was refused.</returns>
    /// <remarks>
    /// Both URLs are sent, which is what asks the API for a hosted page rather than a client
    /// secret. Each must be at an origin the API has been configured to allow, or the request is
    /// refused with <c>PAYMENT_RETURN_URL_NOT_ALLOWED</c> — on purpose, because a return URL taken
    /// on trust is an open redirect on a payment flow (ADR 0032 decision 4).
    /// </remarks>
    public Task<BasketResult<CheckoutResponse>> CheckoutAsync(
        Guid cartId,
        string successUrl,
        string cancelUrl,
        CancellationToken cancellationToken) =>
        SendAsync<CheckoutResponse>(
            Idempotent(
                new HttpRequestMessage(HttpMethod.Post, $"{Version}/carts/{cartId}/checkout")
                {
                    Content = JsonContent.Create(
                        new CheckoutRequest(successUrl, cancelUrl), options: json),
                }),
            cancellationToken);

    /// <summary>Reads an order, to tell the shopper where their purchase has got to.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The order, or a failure.</returns>
    public Task<BasketResult<OrderResponse>> GetOrderAsync(
        Guid orderId,
        CancellationToken cancellationToken) =>
        SendAsync<OrderResponse>(
            new HttpRequestMessage(HttpMethod.Get, $"{Version}/orders/{orderId}"),
            cancellationToken);

    /// <summary>Puts a fresh idempotency key on a request that moves something.</summary>
    /// <remarks>
    /// Required by the API on every cart write and on checkout. A new key per attempt is right
    /// here: each of these comes from a shopper pressing a button once, and a repeated press is a
    /// second intention rather than a retry of the first. The API's own idempotency protects the
    /// retries this storefront does not make.
    /// </remarks>
    private static HttpRequestMessage Idempotent(HttpRequestMessage request)
    {
        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return request;
    }

    private async Task<BasketResult<T>> SendAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
        where T : class
    {
        using (request)
        {
            try
            {
                using var response = await http
                    .SendAsync(request, cancellationToken)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var value = await response.Content
                        .ReadFromJsonAsync<T>(json, cancellationToken)
                        .ConfigureAwait(false);

                    return value is null
                        ? BasketResult<T>.Failure(null)
                        : BasketResult<T>.Success(value);
                }

                // The API's own error code is kept, because the storefront has to say different
                // things for "those seats have gone" and "the price has changed". What it must not
                // do is show the problem details themselves: they describe this organization's
                // internals to a stranger.
                var code = await ReadCodeAsync(response, cancellationToken).ConfigureAwait(false);

                WriteFailed(logger, request.RequestUri?.ToString(), (int)response.StatusCode, code);

                return BasketResult<T>.Failure(code);
            }
            catch (HttpRequestException ex)
            {
                WriteFaulted(logger, ex, request.RequestUri?.ToString());

                return BasketResult<T>.Failure(null);
            }
        }
    }

    private async Task<string?> ReadCodeAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        // A 401 or 403 from the framework has no body at all, and problem details from anywhere
        // else may not parse. Neither is worth an exception on a page a shopper is waiting for.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return null;
        }

        try
        {
            var problem = await response.Content
                .ReadFromJsonAsync<ProblemCode>(json, cancellationToken)
                .ConfigureAwait(false);

            return problem?.Code;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Just the one member of RFC 9457 problem details this storefront acts on.</summary>
    private sealed record ProblemCode(string? Code);

    [LoggerMessage(
        EventId = 3200,
        Level = LogLevel.Warning,
        Message = "Storefront basket request to {Path} was refused with {Status} ({Code}).")]
    private static partial void WriteFailed(
        ILogger logger, string? path, int status, string? code);

    [LoggerMessage(
        EventId = 3201,
        Level = LogLevel.Error,
        Message = "Storefront could not reach the API for {Path}.")]
    private static partial void WriteFaulted(ILogger logger, Exception exception, string? path);
}
