using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ticketing.Contracts;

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
        GetAsync<WhoAmIResponse>("api/v1/whoami", cancellationToken);

    private async Task<ApiResult<T>> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http
                .GetAsync(path, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                return ApiResult<T>.Refused;
            }

            if (!response.IsSuccessStatusCode)
            {
                // RFC 9457 problem details carry a human-readable title and this system's own
                // error code; showing that beats inventing a message per screen.
                var problem = await ReadProblemAsync(response, cancellationToken)
                    .ConfigureAwait(false);

                return ApiResult<T>.Failed(problem);
            }

            var value = await response.Content
                .ReadFromJsonAsync<T>(json, cancellationToken)
                .ConfigureAwait(false);

            return value is null
                ? ApiResult<T>.Failed("The API returned an empty body.")
                : ApiResult<T>.Ok(value);
        }
        catch (HttpRequestException ex)
        {
            // Reached when the API is not running, or when the browser blocked the response for
            // want of the headers CorsExtensions adds. Both are configuration faults a developer
            // needs told plainly, not a blank screen.
            return ApiResult<T>.Failed($"The API could not be reached: {ex.Message}");
        }
    }

    private async Task<string> ReadProblemAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var problem = await response.Content
                .ReadFromJsonAsync<ProblemBody>(json, cancellationToken)
                .ConfigureAwait(false);

            return problem?.Title is { Length: > 0 } title
                ? $"{title} ({problem.Code ?? response.StatusCode.ToString()})"
                : $"The API answered {(int)response.StatusCode}.";
        }
        catch (JsonException)
        {
            // A bodyless 401 is one of these: the framework's own challenge, which spec
            // section 14 records as not carrying problem details.
            return $"The API answered {(int)response.StatusCode}.";
        }
    }

    private sealed record ProblemBody(string? Title, string? Code, string? TraceId);
}
