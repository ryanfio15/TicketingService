using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Polly;
using Ticketing.Application.Webhooks;

namespace Ticketing.Infrastructure.Webhooks;

/// <summary>
/// Posts a signed delivery over HTTP (spec section 8).
/// </summary>
/// <remarks>
/// The signature is an HMAC-SHA256 of the exact bytes sent, under the subscriber's secret. It
/// covers the timestamp and the event id as well as the body, in the form
/// <c>{timestamp}.{eventId}.{body}</c>: signing the body alone would let anyone who captured one
/// delivery replay it forever, and a receiver could not tell. That is the same construction
/// Stripe uses and this service already verifies on the way in, so a partner who has integrated
/// with Stripe recognises it.
/// </remarks>
/// <param name="httpClient">Configured with resilience and a timeout by the composition root.</param>
/// <param name="timeProvider">The clock, for the signed timestamp.</param>
internal sealed class HttpWebhookSender(HttpClient httpClient, TimeProvider timeProvider)
    : IWebhookSender
{
    /// <summary>Name of the typed client, so the composition root and this class agree.</summary>
    public const string HttpClientName = "partner-webhooks";

    /// <inheritdoc />
    public async Task<WebhookSendResult> SendAsync(
        string url,
        Guid eventId,
        string eventType,
        string payload,
        string secret,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);

        var timestamp = timeProvider
            .GetUtcNow()
            .ToUnixTimeSeconds()
            .ToString(CultureInfo.InvariantCulture);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };

            request.Headers.TryAddWithoutValidation(
                "X-Signature",
                $"t={timestamp},v1={Sign(timestamp, eventId, payload, secret)}");

            request.Headers.TryAddWithoutValidation("X-Event-Id", eventId.ToString());
            request.Headers.TryAddWithoutValidation("X-Event-Type", eventType);

            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            // Any 2xx is acceptance. Subscribers answer 200, 202 and 204 about equally often, and
            // insisting on one of them would dead-letter deliveries that were in fact received.
            return response.IsSuccessStatusCode
                ? new WebhookSendResult(true, (int)response.StatusCode, null)
                : new WebhookSendResult(
                    false,
                    (int)response.StatusCode,
                    $"The subscriber answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }
        catch (HttpRequestException ex)
        {
            // Unreachable, DNS failure, TLS refusal. An expected outcome that schedules a retry
            // rather than an exception the job must catch to stay alive.
            return new WebhookSendResult(false, null, ex.Message);
        }
        catch (ExecutionRejectedException ex)
        {
            // The resilience handler's own exceptions, which do not derive from the ones above: the
            // attempt timed out, or this subscriber's circuit breaker is open.
            return new WebhookSendResult(false, null, $"The subscriber is not answering: {ex.Message}");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new WebhookSendResult(false, null, $"The subscriber timed out: {ex.Message}");
        }
    }

    private static string Sign(string timestamp, Guid eventId, string payload, string secret)
    {
        var signed = $"{timestamp}.{eventId}.{payload}";

        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(signed));

        return Convert.ToHexStringLower(hash);
    }
}
