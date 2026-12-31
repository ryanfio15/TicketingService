using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Admin.Services;

/// <summary>
/// The one way this application talks to the API. Screens call methods here; no component
/// constructs a URL or touches <see cref="HttpClient"/> itself.
/// </summary>
/// <remarks>
/// <para>
/// The version lives in one place for the reason CLAUDE.md gives for versioning at all: a move
/// to v2 should be a single edit, and no screen should be able to straddle two versions.
/// </para>
/// <para>
/// This type deliberately answers with <see cref="ApiResult{T}"/> rather than throwing. A 403
/// from the API is a normal answer to "may this person do this", not a fault, and a screen that
/// has to catch an exception to render "you do not have access" ends up catching everything
/// else with it.
/// </para>
/// </remarks>
/// <param name="http">The configured, token-attaching client.</param>
/// <param name="json">The shared serialisation options (ADR 0006).</param>
public sealed class TicketingApi(HttpClient http, JsonSerializerOptions json)
{
    private const string Version = "api/v1";

    /// <summary>Describes the signed-in caller as the API sees them.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The caller's organization, roles and scopes.</returns>
    /// <remarks>
    /// Asked once after signing in. The token already carries the roles, but what matters is
    /// what the <em>API</em> concluded from it: a mismatch between the realm's claim mapping and
    /// the API's policies is invisible in the token itself and shows up here as an organization
    /// of <c>null</c> or an empty role list.
    /// </remarks>
    public Task<ApiResult<WhoAmIResponse>> GetWhoAmIAsync(CancellationToken cancellationToken) =>
        GetAsync<WhoAmIResponse>($"{Version}/whoami", cancellationToken);

    /// <summary>Lists the organization's venues.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>One page of venues.</returns>
    public Task<ApiResult<Page<VenueResponse>>> GetVenuesAsync(CancellationToken cancellationToken) =>
        GetAsync<Page<VenueResponse>>($"{Version}/venues", cancellationToken);

    /// <summary>Lists products, newest first.</summary>
    /// <param name="status">Show only products in this state, or null for all.</param>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>One page of products.</returns>
    public Task<ApiResult<Page<ProductResponse>>> GetProductsAsync(
        ProductStatus? status,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var query = new List<string>();
        if (status is { } value)
        {
            // By name, not by number: ADR 0006 applies to the query string as much as to bodies.
            query.Add($"status={value}");
        }

        if (!string.IsNullOrEmpty(cursor))
        {
            query.Add($"cursor={Uri.EscapeDataString(cursor)}");
        }

        var path = $"{Version}/products";

        return GetAsync<Page<ProductResponse>>(
            query.Count == 0 ? path : $"{path}?{string.Join('&', query)}",
            cancellationToken);
    }

    /// <summary>Reads one product.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The product, including the ETag an update has to send back.</returns>
    public Task<ApiResult<ProductResponse>> GetProductAsync(
        Guid id, CancellationToken cancellationToken) =>
        GetAsync<ProductResponse>($"{Version}/products/{id}", cancellationToken);

    /// <summary>Creates a product. It starts in <c>Draft</c>.</summary>
    /// <param name="request">The product to create.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The created product.</returns>
    public Task<ApiResult<ProductResponse>> CreateProductAsync(
        CreateProductRequest request, CancellationToken cancellationToken) =>
        SendAsync<ProductResponse>(
            HttpMethod.Post, $"{Version}/products", request, null, cancellationToken);

    /// <summary>Changes a product's descriptive fields.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="request">The new values.</param>
    /// <param name="etag">The ETag last read, sent as <c>If-Match</c>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The updated product.</returns>
    /// <remarks>
    /// The ETag is not optional: the API answers 428 without <c>If-Match</c> and 412 when it is
    /// stale, which is how two people editing the same product at once is resolved rather than
    /// one silently overwriting the other.
    /// </remarks>
    public Task<ApiResult<ProductResponse>> UpdateProductAsync(
        Guid id,
        UpdateProductRequest request,
        string etag,
        CancellationToken cancellationToken) =>
        SendAsync<ProductResponse>(
            HttpMethod.Put, $"{Version}/products/{id}", request, etag, cancellationToken);

    /// <summary>Publishes a product, so it can be sold.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="request">What to expect when sales open.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The published product.</returns>
    public Task<ApiResult<ProductResponse>> PublishProductAsync(
        Guid id, PublishProductRequest request, CancellationToken cancellationToken) =>
        SendAsync<ProductResponse>(
            HttpMethod.Post, $"{Version}/products/{id}/publish", request, null, cancellationToken);

    /// <summary>Archives a product, so it can no longer be sold.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The archived product.</returns>
    public Task<ApiResult<ProductResponse>> ArchiveProductAsync(
        Guid id, CancellationToken cancellationToken) =>
        SendAsync<ProductResponse>(
            HttpMethod.Post, $"{Version}/products/{id}/archive", null, null, cancellationToken);

    /// <summary>Lists a product's slots in time order.</summary>
    /// <param name="productId">The product whose slots to list.</param>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>One page of slots.</returns>
    public Task<ApiResult<Page<SlotResponse>>> GetSlotsAsync(
        Guid productId, string? cursor, CancellationToken cancellationToken) =>
        GetAsync<Page<SlotResponse>>(
            string.IsNullOrEmpty(cursor)
                ? $"{Version}/products/{productId}/slots"
                : $"{Version}/products/{productId}/slots?cursor={Uri.EscapeDataString(cursor)}",
            cancellationToken);

    /// <summary>Creates a run of slots from a repeating pattern.</summary>
    /// <param name="productId">The product to add them to.</param>
    /// <param name="request">The pattern.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>How many were created, and the first and last start time.</returns>
    public Task<ApiResult<CreateSlotsResponse>> CreateSlotsAsync(
        Guid productId, CreateSlotsRequest request, CancellationToken cancellationToken) =>
        SendAsync<CreateSlotsResponse>(
            HttpMethod.Post,
            $"{Version}/products/{productId}/slots",
            request,
            null,
            cancellationToken);

    /// <summary>Cancels a slot, voiding its tickets and refunding its orders.</summary>
    /// <param name="id">The slot id.</param>
    /// <param name="request">Why it is being cancelled.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The cancellation, which the worker then carries out.</returns>
    public Task<ApiResult<SlotCancellationResponse>> CancelSlotAsync(
        Guid id, CancelSlotRequest request, CancellationToken cancellationToken) =>
        SendAsync<SlotCancellationResponse>(
            HttpMethod.Post, $"{Version}/slots/{id}/cancel", request, null, cancellationToken);

    /// <summary>Lists a product's ticket types.</summary>
    /// <param name="productId">The product whose ticket types to list.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>One page of ticket types.</returns>
    public Task<ApiResult<Page<TicketTypeResponse>>> GetTicketTypesAsync(
        Guid productId, CancellationToken cancellationToken) =>
        GetAsync<Page<TicketTypeResponse>>(
            $"{Version}/products/{productId}/ticket-types", cancellationToken);

    /// <summary>Adds a ticket type to a product.</summary>
    /// <param name="productId">The product to add it to.</param>
    /// <param name="request">The ticket type to create.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The created ticket type.</returns>
    public Task<ApiResult<TicketTypeResponse>> CreateTicketTypeAsync(
        Guid productId, CreateTicketTypeRequest request, CancellationToken cancellationToken) =>
        SendAsync<TicketTypeResponse>(
            HttpMethod.Post,
            $"{Version}/products/{productId}/ticket-types",
            request,
            null,
            cancellationToken);

    /// <summary>Takes a ticket type off sale.</summary>
    /// <param name="productId">The product it belongs to.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The deactivated ticket type.</returns>
    public Task<ApiResult<TicketTypeResponse>> DeactivateTicketTypeAsync(
        Guid productId, Guid id, CancellationToken cancellationToken) =>
        SendAsync<TicketTypeResponse>(
            HttpMethod.Post,
            $"{Version}/products/{productId}/ticket-types/{id}/deactivate",
            null,
            null,
            cancellationToken);

    /// <summary>Puts a ticket type back on sale.</summary>
    /// <param name="productId">The product it belongs to.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The activated ticket type.</returns>
    public Task<ApiResult<TicketTypeResponse>> ActivateTicketTypeAsync(
        Guid productId, Guid id, CancellationToken cancellationToken) =>
        SendAsync<TicketTypeResponse>(
            HttpMethod.Post,
            $"{Version}/products/{productId}/ticket-types/{id}/activate",
            null,
            null,
            cancellationToken);

    /// <summary>Lists the organization's partners.</summary>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>One page of partners. None of them carries a secret.</returns>
    public Task<ApiResult<Page<PartnerResponse>>> GetPartnersAsync(
        string? cursor, CancellationToken cancellationToken) =>
        GetAsync<Page<PartnerResponse>>(
            string.IsNullOrEmpty(cursor)
                ? $"{Version}/partners"
                : $"{Version}/partners?cursor={Uri.EscapeDataString(cursor)}",
            cancellationToken);

    /// <summary>Reads one partner.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The partner. Carries no secret of any kind.</returns>
    public Task<ApiResult<PartnerResponse>> GetPartnerAsync(
        Guid id, CancellationToken cancellationToken) =>
        GetAsync<PartnerResponse>($"{Version}/partners/{id}", cancellationToken);

    /// <summary>Creates a partner, in <c>Onboarding</c>.</summary>
    /// <param name="request">The partner to create.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The created partner.</returns>
    public Task<ApiResult<PartnerResponse>> CreatePartnerAsync(
        CreatePartnerRequest request, CancellationToken cancellationToken) =>
        SendAsync<PartnerResponse>(
            HttpMethod.Post, $"{Version}/partners", request, null, cancellationToken);

    /// <summary>Issues OAuth credentials for a partner.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The client id, the secret, and where to exchange them for a token.</returns>
    /// <remarks>
    /// The secret is returned once and is never readable again: the API stores only a hash of it.
    /// Whatever shows this must make that plain, and must not write it anywhere.
    /// </remarks>
    public Task<ApiResult<IssuedCredentialsResponse>> IssueCredentialsAsync(
        Guid id, CancellationToken cancellationToken) =>
        SendAsync<IssuedCredentialsResponse>(
            HttpMethod.Post, $"{Version}/partners/{id}/credentials", null, null, cancellationToken);

    /// <summary>Registers where a partner's webhooks are delivered.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="request">The URL, and the signing secret, or null to have one generated.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The registered URL and the signing secret.</returns>
    public Task<ApiResult<RegisteredWebhookResponse>> RegisterWebhookAsync(
        Guid id, RegisterWebhookRequest request, CancellationToken cancellationToken) =>
        SendAsync<RegisteredWebhookResponse>(
            HttpMethod.Put, $"{Version}/partners/{id}/webhook", request, null, cancellationToken);

    /// <summary>Lets a partner start selling.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The activated partner.</returns>
    public Task<ApiResult<PartnerResponse>> ActivatePartnerAsync(
        Guid id, CancellationToken cancellationToken) =>
        SendAsync<PartnerResponse>(
            HttpMethod.Post, $"{Version}/partners/{id}/activate", null, null, cancellationToken);

    /// <summary>Stops a partner selling, without deleting anything.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The suspended partner.</returns>
    public Task<ApiResult<PartnerResponse>> SuspendPartnerAsync(
        Guid id, CancellationToken cancellationToken) =>
        SendAsync<PartnerResponse>(
            HttpMethod.Post, $"{Version}/partners/{id}/suspend", null, null, cancellationToken);

    /// <summary>Lists a partner's webhook deliveries, newest first.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="status">Show only deliveries in this state, or null for all.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>One page of deliveries, without their payloads.</returns>
    public Task<ApiResult<Page<WebhookDeliveryResponse>>> GetDeliveriesAsync(
        Guid id, WebhookDeliveryStatus? status, CancellationToken cancellationToken) =>
        GetAsync<Page<WebhookDeliveryResponse>>(
            status is { } value
                ? $"{Version}/partners/{id}/webhook/deliveries?status={value}"
                : $"{Version}/partners/{id}/webhook/deliveries",
            cancellationToken);

    /// <summary>Queues a failed delivery to be attempted again.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="deliveryId">The delivery to replay.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The delivery, with its attempt count reset.</returns>
    public Task<ApiResult<WebhookDeliveryResponse>> ReplayDeliveryAsync(
        Guid id, Guid deliveryId, CancellationToken cancellationToken) =>
        SendAsync<WebhookDeliveryResponse>(
            HttpMethod.Post,
            $"{Version}/partners/{id}/webhook/deliveries/{deliveryId}/replay",
            null,
            null,
            cancellationToken);

    /// <summary>Lists the organization's people.</summary>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>One page of users.</returns>
    public Task<ApiResult<Page<AppUserResponse>>> GetUsersAsync(
        string? cursor, CancellationToken cancellationToken) =>
        GetAsync<Page<AppUserResponse>>(
            string.IsNullOrEmpty(cursor)
                ? $"{Version}/users"
                : $"{Version}/users?cursor={Uri.EscapeDataString(cursor)}",
            cancellationToken);

    /// <summary>Replaces the roles a person holds.</summary>
    /// <param name="id">The user id.</param>
    /// <param name="roles">The complete set of roles they should have.</param>
    /// <param name="etag">The ETag last read, sent as <c>If-Match</c>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The updated user.</returns>
    /// <remarks>
    /// Replaces rather than adds, which is why the screen sends every role and not the one that
    /// changed. The API refuses to remove the last administrator (ADR 0004).
    /// </remarks>
    public Task<ApiResult<AppUserResponse>> ReplaceRolesAsync(
        Guid id,
        IReadOnlyList<string> roles,
        string etag,
        CancellationToken cancellationToken) =>
        SendAsync<AppUserResponse>(
            HttpMethod.Put,
            $"{Version}/users/{id}/roles",
            new ReplaceRolesRequest(roles),
            etag,
            cancellationToken);

    /// <summary>Withdraws a person's access.</summary>
    /// <param name="id">The user id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The disabled user.</returns>
    /// <remarks>
    /// Their sessions are revoked at the provider, and their token stops working here within a
    /// minute even if it has not expired (spec section 12.6).
    /// </remarks>
    public Task<ApiResult<AppUserResponse>> DisableUserAsync(
        Guid id, CancellationToken cancellationToken) =>
        SendAsync<AppUserResponse>(
            HttpMethod.Post, $"{Version}/users/{id}/disable", null, null, cancellationToken);

    /// <summary>Restores a withdrawn person's access.</summary>
    /// <param name="id">The user id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The enabled user.</returns>
    public Task<ApiResult<AppUserResponse>> EnableUserAsync(
        Guid id, CancellationToken cancellationToken) =>
        SendAsync<AppUserResponse>(
            HttpMethod.Post, $"{Version}/users/{id}/enable", null, null, cancellationToken);

    /// <summary>Reads the sales report.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="groupBy">How to group the rows.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The rows, and when the figures were last computed.</returns>
    /// <remarks>
    /// The figures come from rollups, so they are as current as the worker's last pass and the
    /// response says when that was (ADR 0009). A screen that showed them without that timestamp
    /// would be claiming a freshness they do not have.
    /// </remarks>
    public Task<ApiResult<ReportResponse<SalesReportRow>>> GetSalesReportAsync(
        DateOnly from,
        DateOnly to,
        SalesGrouping groupBy,
        CancellationToken cancellationToken) =>
        GetAsync<ReportResponse<SalesReportRow>>(
            $"{Version}/reports/sales?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}&groupBy={groupBy}",
            cancellationToken);

    /// <summary>Lists every organization on this deployment.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The organizations, with how many venues and events each has.</returns>
    /// <remarks>
    /// The platform plane (ADR 0031), not an organization's own administration. A caller without
    /// the platform role is refused by the API, whatever this application shows.
    /// </remarks>
    public Task<ApiResult<IReadOnlyList<PlatformOrganizationResponse>>> GetOrganizationsAsync(
        CancellationToken cancellationToken) =>
        GetAsync<IReadOnlyList<PlatformOrganizationResponse>>(
            $"{Version}/platform/organizations", cancellationToken);

    /// <summary>Lists one organization's venues.</summary>
    /// <param name="organizationId">The organization.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Its venues.</returns>
    public Task<ApiResult<IReadOnlyList<PlatformVenueResponse>>> GetOrganizationVenuesAsync(
        Guid organizationId, CancellationToken cancellationToken) =>
        GetAsync<IReadOnlyList<PlatformVenueResponse>>(
            $"{Version}/platform/organizations/{organizationId}/venues", cancellationToken);

    /// <summary>Lists one organization's events, across every database.</summary>
    /// <param name="organizationId">The organization.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Its events, each saying which database holds it.</returns>
    public Task<ApiResult<IReadOnlyList<PlatformProductResponse>>> GetOrganizationProductsAsync(
        Guid organizationId, CancellationToken cancellationToken) =>
        GetAsync<IReadOnlyList<PlatformProductResponse>>(
            $"{Version}/platform/organizations/{organizationId}/products", cancellationToken);

    /// <summary>Lists one event's occurrences.</summary>
    /// <param name="organizationId">The organization that owns the event.</param>
    /// <param name="productId">The event.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Its occurrences, with capacity, held and sold.</returns>
    public Task<ApiResult<IReadOnlyList<PlatformSlotResponse>>> GetOrganizationSlotsAsync(
        Guid organizationId, Guid productId, CancellationToken cancellationToken) =>
        GetAsync<IReadOnlyList<PlatformSlotResponse>>(
            $"{Version}/platform/organizations/{organizationId}/products/{productId}/slots",
            cancellationToken);

    private async Task<ApiResult<T>> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http
                .GetAsync(path, cancellationToken)
                .ConfigureAwait(false);

            return await ReadAsync<T>(response, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return Unreachable<T>(ex);
        }
    }

    private async Task<ApiResult<T>> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        string? etag,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);

            if (body is not null)
            {
                request.Content = JsonContent.Create(body, body.GetType(), options: json);
            }

            if (etag is { Length: > 0 })
            {
                // Quoted and weak-aware: EntityTagHeaderValue.Parse rejects a bare value, and the
                // API's own ETags arrive quoted, so this passes back exactly what it was given.
                request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
            }

            using var response = await http
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            return await ReadAsync<T>(response, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return Unreachable<T>(ex);
        }
        catch (FormatException)
        {
            return ApiResult<T>.Failed(
                "The concurrency token this screen was holding is not a valid ETag. Reload and "
                + "try again.");
        }
    }

    private async Task<ApiResult<T>> ReadAsync<T>(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            return ApiResult<T>.Refused;
        }

        if (!response.IsSuccessStatusCode)
        {
            // RFC 9457 problem details carry a human-readable title and this system's own
            // error code; showing that beats inventing a message per screen.
            var problem = await ReadProblemAsync(response, cancellationToken).ConfigureAwait(false);

            return ApiResult<T>.Failed(problem);
        }

        var value = await response.Content
            .ReadFromJsonAsync<T>(json, cancellationToken)
            .ConfigureAwait(false);

        return value is null
            ? ApiResult<T>.Failed("The API returned an empty body.")
            : ApiResult<T>.Ok(value);
    }

    // Reached when the API is not running, or when the browser blocked the response for want of
    // the headers CorsExtensions adds. Both are configuration faults a developer needs told
    // plainly, not a blank screen.
    private static ApiResult<T> Unreachable<T>(HttpRequestException ex) =>
        ApiResult<T>.Failed($"The API could not be reached: {ex.Message}");

    private async Task<string> ReadProblemAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;

        try
        {
            var problem = await response.Content
                .ReadFromJsonAsync<ProblemBody>(json, cancellationToken)
                .ConfigureAwait(false);

            if (problem?.Title is not { Length: > 0 } title)
            {
                // A bodyless 401 is one of these: the framework's own challenge, which
                // docs/progress.md records as not carrying problem details.
                return string.Create(
                    CultureInfo.InvariantCulture, $"The API answered {status}.");
            }

            return problem.Code is { Length: > 0 } code
                ? $"{title} ({code})"
                : title;
        }
        catch (JsonException)
        {
            return string.Create(CultureInfo.InvariantCulture, $"The API answered {status}.");
        }
    }

    private sealed record ProblemBody(string? Title, string? Code, string? TraceId);
}
