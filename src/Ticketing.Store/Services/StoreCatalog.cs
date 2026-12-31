using System.Net.Http.Json;
using System.Text.Json;
using Ticketing.Contracts;

namespace Ticketing.Store.Services;

/// <summary>
/// What this storefront reads from the API. Pages call this; none of them builds a URL.
/// </summary>
/// <remarks>
/// Only the catalog, and only reads. Everything a visitor can reach from these pages is something
/// the organization chose to publish; nothing here can change anything.
/// </remarks>
/// <param name="http">The API client, with the channel token already attached.</param>
/// <param name="json">The shared serialisation options (ADR 0006).</param>
/// <param name="logger">Log sink.</param>
public sealed partial class StoreCatalog(
    HttpClient http,
    JsonSerializerOptions json,
    ILogger<StoreCatalog> logger)
{
    private const string Version = "api/v1";

    /// <summary>Lists what is on sale.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The published products, or null when the API could not be read.</returns>
    public Task<Page<CatalogProductResponse>?> GetProductsAsync(
        CancellationToken cancellationToken) =>
        GetAsync<Page<CatalogProductResponse>>($"{Version}/catalog/products", cancellationToken);

    /// <summary>Reads one product that is on sale.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The product, or null when it is not on sale.</returns>
    public Task<CatalogProductResponse?> GetProductAsync(
        Guid id, CancellationToken cancellationToken) =>
        GetAsync<CatalogProductResponse>($"{Version}/catalog/products/{id}", cancellationToken);

    /// <summary>Lists a product's dates that are still to come.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The slots, soonest first, or null when the API could not be read.</returns>
    public Task<Page<CatalogSlotResponse>?> GetSlotsAsync(
        Guid id, CancellationToken cancellationToken) =>
        GetAsync<Page<CatalogSlotResponse>>(
            $"{Version}/catalog/products/{id}/slots", cancellationToken);

    /// <summary>Lists the tickets on sale for a product.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The ticket types, or null when the API could not be read.</returns>
    public Task<Page<CatalogTicketTypeResponse>?> GetTicketTypesAsync(
        Guid id, CancellationToken cancellationToken) =>
        GetAsync<Page<CatalogTicketTypeResponse>>(
            $"{Version}/catalog/products/{id}/ticket-types", cancellationToken);

    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            using var response = await http
                .GetAsync(path, cancellationToken)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content
                    .ReadFromJsonAsync<T>(json, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Logged with the path and status, and answered with null. A shopper is told that
            // something is unavailable; what went wrong belongs in the log, not on a page where it
            // would describe this organization's internals to a stranger.
            ReadFailed(logger, path, (int)response.StatusCode);

            return null;
        }
        catch (HttpRequestException ex)
        {
            ReadFaulted(logger, ex, path);

            return null;
        }
    }

    [LoggerMessage(
        EventId = 3100,
        Level = LogLevel.Warning,
        Message = "Storefront could not read {Path}: the API answered {Status}.")]
    private static partial void ReadFailed(ILogger logger, string path, int status);

    [LoggerMessage(
        EventId = 3101,
        Level = LogLevel.Error,
        Message = "Storefront could not reach the API for {Path}.")]
    private static partial void ReadFaulted(ILogger logger, Exception exception, string path);
}
