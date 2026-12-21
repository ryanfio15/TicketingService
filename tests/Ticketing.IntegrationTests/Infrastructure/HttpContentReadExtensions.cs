using System.Net.Http.Json;
using Ticketing.Api.Serialization;

namespace Ticketing.IntegrationTests.Infrastructure;

/// <summary>Reads a response body with the API's own JSON options.</summary>
/// <remarks>
/// Not a convenience. <c>ReadFromJsonAsync&lt;T&gt;</c> with no options uses the framework's web
/// defaults, which do not convert enum names — so once the API began sending
/// <c>"status": "Confirmed"</c> (ADR 0006), a test reading with the defaults would fail on a
/// response that is perfectly correct. Sharing <see cref="TicketingJson.Options"/> means the
/// suite reads exactly what the server writes, and a change to the wire shape cannot be masked
/// by the test client having its own idea of it.
/// </remarks>
internal static class HttpContentReadExtensions
{
    /// <summary>Deserialises a response body as the API serialised it.</summary>
    /// <typeparam name="T">The expected payload type.</typeparam>
    /// <param name="content">The response content.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The deserialised payload, or null when the body is JSON null.</returns>
    public static Task<T?> ReadTicketingJsonAsync<T>(
        this HttpContent content,
        CancellationToken cancellationToken) =>
        content.ReadFromJsonAsync<T>(TicketingJson.Options, cancellationToken);

    /// <summary>Gets and deserialises as the API serialised it.</summary>
    /// <typeparam name="T">The expected payload type.</typeparam>
    /// <param name="client">The client to request with.</param>
    /// <param name="requestUri">The relative request path.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The deserialised payload, or null when the body is JSON null.</returns>
    public static Task<T?> GetTicketingJsonAsync<T>(
        this HttpClient client,
        string requestUri,
        CancellationToken cancellationToken) =>
        client.GetFromJsonAsync<T>(requestUri, TicketingJson.Options, cancellationToken);

    /// <summary>Gets and deserialises as the API serialised it.</summary>
    /// <typeparam name="T">The expected payload type.</typeparam>
    /// <param name="client">The client to request with.</param>
    /// <param name="requestUri">The relative request path.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The deserialised payload, or null when the body is JSON null.</returns>
    public static Task<T?> GetTicketingJsonAsync<T>(
        this HttpClient client,
        Uri requestUri,
        CancellationToken cancellationToken) =>
        client.GetFromJsonAsync<T>(requestUri, TicketingJson.Options, cancellationToken);
}
