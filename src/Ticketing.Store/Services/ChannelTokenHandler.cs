using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Ticketing.Store.Services;

/// <summary>
/// Attaches this storefront's own access token to every call it makes to the API.
/// </summary>
/// <remarks>
/// <para>
/// A visitor to a storefront has no account and no token; the sale belongs to the web channel, and
/// this server is what holds that channel's credentials. So the token is per <em>application</em>,
/// not per visitor, and is fetched once and reused until it is nearly expired.
/// </para>
/// <para>
/// Fetched under a semaphore rather than per request. Without it, an on-sale that wakes a cold
/// storefront would send one token request per concurrent visitor to the identity provider at the
/// exact moment it can least afford them.
/// </para>
/// </remarks>
/// <param name="http">A client for the token endpoint. Deliberately not the API client.</param>
/// <param name="options">The storefront's credentials.</param>
/// <param name="timeProvider">Clock, so expiry is tested rather than guessed.</param>
/// <param name="logger">Log sink.</param>
public sealed partial class ChannelTokenHandler(
    HttpClient http,
    IOptions<StoreOptions> options,
    TimeProvider timeProvider,
    ILogger<ChannelTokenHandler> logger) : DelegatingHandler
{
    // Renewed early, because a token that expires between this check and the API reading it would
    // present as a 401 on a page a visitor is looking at.
    private static readonly TimeSpan RenewBefore = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expiresAt;

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gate.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (IsFresh())
        {
            return _token!;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Checked again inside the gate: by the time a queued caller gets here, the first one
            // through has usually already fetched it.
            if (IsFresh())
            {
                return _token!;
            }

            using var content = new FormUrlEncodedContent(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = options.Value.ClientId,
                    ["client_secret"] = options.Value.ClientSecret,
                });

            using var response = await http
                .PostAsync(new Uri("protocol/openid-connect/token", UriKind.Relative), content, cancellationToken)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            var issued = await response.Content
                .ReadFromJsonAsync<TokenResponse>(cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    "The identity provider returned an empty token response.");

            _token = issued.AccessToken;
            _expiresAt = timeProvider.GetUtcNow().AddSeconds(issued.ExpiresIn);

            TokenIssued(logger, issued.ExpiresIn);

            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsFresh() =>
        _token is { Length: > 0 } && timeProvider.GetUtcNow() + RenewBefore < _expiresAt;

    [LoggerMessage(
        EventId = 3000,
        Level = LogLevel.Information,
        Message = "Storefront obtained a channel token, valid for {ExpiresIn} seconds.")]
    private static partial void TokenIssued(ILogger logger, int expiresIn);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
