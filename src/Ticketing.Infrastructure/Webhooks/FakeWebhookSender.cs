using System.Collections.Concurrent;
using Ticketing.Application.Webhooks;

namespace Ticketing.Infrastructure.Webhooks;

/// <summary>
/// An in-memory subscriber, for tests that need delivery outcomes they control.
/// </summary>
/// <remarks>
/// The retry, backoff and dead-letter rules are the part of outbound webhooks most likely to be
/// wrong, and they cannot be tested against a real endpoint without either a web server in the
/// test or a sleep long enough to cross a backoff window. This fake lets a test say "this
/// endpoint is refusing" and then assert what the dispatcher did about it.
///
/// It records what it was sent, including the signature inputs, so a test can check that a
/// delivery carries its own event id rather than the outbox message's.
/// </remarks>
internal sealed class FakeWebhookSender : IWebhookSender
{
    private static readonly ConcurrentQueue<SentWebhook> SentWebhooks = new();
    private static int _failureCount;
    private static bool _failEverything;

    /// <summary>Everything delivered since the last reset, in order.</summary>
    public static IReadOnlyCollection<SentWebhook> Sent => [.. SentWebhooks];

    /// <summary>Forgets every recorded delivery and stops failing.</summary>
    public static void Reset()
    {
        SentWebhooks.Clear();
        Interlocked.Exchange(ref _failureCount, 0);
        _failEverything = false;
    }

    /// <summary>Makes the next <paramref name="count"/> attempts fail.</summary>
    /// <param name="count">How many attempts to refuse.</param>
    public static void FailNext(int count) => Interlocked.Exchange(ref _failureCount, count);

    /// <summary>Makes every attempt fail until <see cref="Reset"/>.</summary>
    public static void FailEverything() => _failEverything = true;

    /// <inheritdoc />
    public Task<WebhookSendResult> SendAsync(
        string url,
        Guid eventId,
        string eventType,
        string payload,
        string secret,
        CancellationToken cancellationToken)
    {
        if (_failEverything || Interlocked.Decrement(ref _failureCount) >= 0)
        {
            return Task.FromResult(
                new WebhookSendResult(false, 500, "The subscriber answered 500."));
        }

        SentWebhooks.Enqueue(new SentWebhook(url, eventId, eventType, payload, secret));

        return Task.FromResult(new WebhookSendResult(true, 200, null));
    }
}

/// <summary>A delivery the fake accepted.</summary>
/// <param name="Url">Where it was addressed.</param>
/// <param name="EventId">The id the subscriber would deduplicate on.</param>
/// <param name="EventType">What happened.</param>
/// <param name="Payload">The body.</param>
/// <param name="Secret">The secret it was signed with, so a test can verify key selection.</param>
internal sealed record SentWebhook(
    string Url,
    Guid EventId,
    string EventType,
    string Payload,
    string Secret);
