using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Ticketing.Application.Payments;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Infrastructure.Payments;

/// <summary>
/// An in-memory payment provider for tests and local development
/// (docs/design/phase1.md section 9, CLAUDE.md testing rules).
/// </summary>
/// <remarks>
/// <para>
/// CLAUDE.md requires that automated tests use this rather than Stripe: a suite that depends on a
/// third party's sandbox fails for reasons that have nothing to do with the code. Stripe's own
/// adapter is exercised by hand in test mode.
/// </para>
/// <para>
/// It is deliberately more than a stub. It enforces idempotency the way a real provider does —
/// the same key returns the same intent — and it refuses to refund more than was taken, because
/// those are the behaviours the saga depends on, and a fake that accepted anything would let the
/// saga's bugs through.
/// </para>
/// <para>
/// Tests drive outcomes by amount rather than by reaching into the fake: a total ending in
/// <c>.99</c> declines, which is enough to exercise the decline path end to end without a test
/// having to know this type exists.
/// </para>
/// </remarks>
internal sealed class FakePaymentGateway : IPaymentGateway
{
    /// <summary>Minor-unit remainder that makes this fake decline a payment.</summary>
    /// <remarks>
    /// Chosen rather than a flag so a test can exercise a decline through the real HTTP surface:
    /// price a basket to end in .99 and the provider says no, as one would.
    /// </remarks>
    public const int DeclineCents = 99;

    private static readonly ConcurrentDictionary<string, Intent> Intents = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> KeyToRef = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, RefundResult> KeyToRefund = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public string Provider => "fake";

    /// <inheritdoc />
    public Task<Result<PaymentIntentResult>> CreateTopUpIntentAsync(
        Guid organizationId,
        Guid orderId,
        Money amount,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        // Same shape as an order intent; only where the amount comes from differs.
        var providerRef = KeyToRef.GetOrAdd(
            idempotencyKey, _ => "pi_fake_" + Guid.CreateVersion7().ToString("N"));

        var intent = Intents.GetOrAdd(providerRef, _ => new Intent(
            amount.Amount,
            amount.Currency.Code,
            PaymentStatus.Pending,
            0m,
            orderId));

        return Task.FromResult(Result<PaymentIntentResult>.Success(new PaymentIntentResult(
            providerRef,
            "secret_" + providerRef,
            intent.Status)));
    }

    /// <inheritdoc />
    public Task<Result<PaymentIntentResult>> CreateIntentAsync(
        Order order,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        // Same key, same intent -- the behaviour the saga relies on when a client retries a
        // checkout whose response was lost.
        var providerRef = KeyToRef.GetOrAdd(idempotencyKey, _ => "pi_fake_" + Guid.CreateVersion7().ToString("N"));

        var intent = Intents.GetOrAdd(providerRef, _ => new Intent(
            order.Total,
            order.Currency,
            PaymentStatus.Pending,
            0m,
            order.Id));

        return Task.FromResult(Result<PaymentIntentResult>.Success(new PaymentIntentResult(
            providerRef,
            "secret_" + providerRef,
            intent.Status)));
    }

    /// <summary>Where this fake pretends its hosted payment page lives.</summary>
    /// <remarks>
    /// A reserved name that resolves nowhere, so a test or a stray browser following it fails
    /// obviously rather than reaching something real.
    /// </remarks>
    public const string HostedPageOrigin = "https://pay.invalid";

    /// <inheritdoc />
    public Task<Result<CheckoutSessionResult>> CreateCheckoutSessionAsync(
        Order order,
        CheckoutReturnUrls returnUrls,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(returnUrls);

        // The same key map as CreateIntentAsync, deliberately: a client that checked out, lost the
        // response and retried must reach the same payment whichever surface each attempt asked
        // for. Keeping a separate map would have let one order carry two payable intents.
        var providerRef = KeyToRef.GetOrAdd(
            idempotencyKey, _ => "pi_fake_" + Guid.CreateVersion7().ToString("N"));

        var intent = Intents.GetOrAdd(providerRef, _ => new Intent(
            order.Total,
            order.Currency,
            PaymentStatus.Pending,
            0m,
            order.Id));

        // The reference travels in the URL, and both return URLs are echoed, so a test can read
        // which payment to confirm and prove the ones it sent were passed on. A real provider's
        // page would collect the card here; this one is a string.
        var page = new UriBuilder($"{HostedPageOrigin}/checkout/{providerRef}")
        {
            Query = $"success={Uri.EscapeDataString(returnUrls.SuccessUrl)}"
                    + $"&cancel={Uri.EscapeDataString(returnUrls.CancelUrl)}",
        };

        return Task.FromResult(Result<CheckoutSessionResult>.Success(new CheckoutSessionResult(
            providerRef,
            page.Uri.ToString(),
            intent.Status)));
    }

    /// <inheritdoc />
    public Task<Result<PaymentStatus>> GetStatusAsync(
        string providerRef,
        CancellationToken cancellationToken) =>
        Task.FromResult(Intents.TryGetValue(providerRef, out var intent)
            ? Result<PaymentStatus>.Success(intent.Status)
            : Result<PaymentStatus>.Failure(PaymentErrors.NotFound));

    /// <inheritdoc />
    public Task<Result<PaymentStatus>> CancelIntentAsync(
        string providerRef,
        CancellationToken cancellationToken)
    {
        if (!Intents.TryGetValue(providerRef, out var intent))
        {
            return Task.FromResult(Result<PaymentStatus>.Failure(PaymentErrors.NotFound));
        }

        // A paid intent cannot be cancelled, here or at a real provider.
        if (intent.Status is PaymentStatus.Pending or PaymentStatus.Failed)
        {
            intent = intent with { Status = PaymentStatus.Failed, Cancelled = true };
            Intents[providerRef] = intent;
        }

        return Task.FromResult(Result<PaymentStatus>.Success(intent.Status));
    }

    /// <inheritdoc />
    public Task<Result<RefundResult>> RefundAsync(
        string providerRef,
        Money amount,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (RefuseRefunds)
        {
            // Spec section 11 sends a refused refund to a finance queue with the tickets left
            // invalid, and that branch is unreachable in a test otherwise: a real provider
            // refuses for reasons a fake cannot reproduce from the basket alone.
            return Task.FromResult(
                Result<RefundResult>.Failure(PaymentErrors.ProviderUnavailable));
        }

        if (!Intents.TryGetValue(providerRef, out var intent))
        {
            return Task.FromResult(Result<RefundResult>.Failure(PaymentErrors.NotFound));
        }

        // Same key, same refund, like a real provider. Callers rely on it to repeat a refund whose
        // answer was lost.
        if (KeyToRefund.TryGetValue(idempotencyKey, out var known))
        {
            return Task.FromResult(Result<RefundResult>.Success(known));
        }

        if (intent.Refunded + amount.Amount > intent.Amount)
        {
            // A real provider refuses this too. A fake that allowed it would hide a bug in the
            // refund path until it reached production.
            return Task.FromResult(
                Result<RefundResult>.Failure(PaymentErrors.RefundExceedsPayment));
        }

        Intents[providerRef] = intent with { Refunded = intent.Refunded + amount.Amount };

        var refund = new RefundResult("re_fake_" + Guid.CreateVersion7().ToString("N"), amount);
        KeyToRefund[idempotencyKey] = refund;

        return Task.FromResult(Result<RefundResult>.Success(refund));
    }

    /// <inheritdoc />
    public Result<WebhookEvent> VerifyAndParseWebhook(
        string body,
        IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        if (!headers.TryGetValue(SignatureHeader, out var signature)
            || !string.Equals(signature, Sign(body), StringComparison.Ordinal))
        {
            return Result<WebhookEvent>.Failure(PaymentErrors.WebhookSignatureInvalid);
        }

        try
        {
            var payload = JsonSerializer.Deserialize<FakeWebhookBody>(body, JsonOptions);

            if (payload is null || string.IsNullOrWhiteSpace(payload.ProviderRef))
            {
                return Result<WebhookEvent>.Failure(PaymentErrors.WebhookSignatureInvalid);
            }

            return Result<WebhookEvent>.Success(new WebhookEvent(
                payload.EventId,
                payload.EventType,
                payload.ProviderRef,
                payload.Status,
                payload.FailureReason,
                payload.OrderId));
        }
        catch (JsonException)
        {
            return Result<WebhookEvent>.Failure(PaymentErrors.WebhookSignatureInvalid);
        }
    }

    /// <summary>Header the fake carries its signature in.</summary>
    public const string SignatureHeader = "X-Fake-Signature";

    /// <summary>Makes every refund attempt fail, for the finance-queue path.</summary>
    /// <remarks>
    /// A switch rather than a magic amount, unlike the decline rule, because a refund has no
    /// basket of its own to encode a signal in. Reset between tests by <see cref="Reset"/>.
    /// </remarks>
    public static bool RefuseRefunds { get; set; }

    /// <summary>Shared secret the fake signs with. Test-only by construction.</summary>
    public const string Secret = "fake-payment-gateway-secret";

    /// <summary>Signs a body the way this fake expects it.</summary>
    /// <param name="body">The raw body.</param>
    /// <returns>The hex signature.</returns>
    /// <remarks>
    /// Exposed so tests can post a correctly signed webhook. Still a real HMAC over the exact
    /// bytes, so a test that mangles the body fails the signature check exactly as Stripe would
    /// make it fail.
    /// </remarks>
    public static string Sign(string body) =>
        Convert.ToHexString(HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Secret),
            System.Text.Encoding.UTF8.GetBytes(body ?? string.Empty)));

    /// <inheritdoc />
    /// <remarks>
    /// Reports what the fake provider believes moved: every settled intent, plus a negative
    /// entry for anything refunded against it. The window is ignored, because the fake has no
    /// clock of its own and a test that seeded an intent expects to see it — filtering by a
    /// timestamp the fake never recorded would make every reconciliation test report everything
    /// as missing.
    ///
    /// <see cref="HideFromSettlements"/> is how a test produces the exception that matters: a
    /// payment this database thinks succeeded which the provider does not report.
    /// </remarks>
    public Task<Result<IReadOnlyList<ProviderSettlement>>> ListSettlementsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (RefuseSettlementListing)
        {
            return Task.FromResult(
                Result<IReadOnlyList<ProviderSettlement>>.Failure(
                    PaymentErrors.ProviderUnavailable));
        }

        var settlements = new List<ProviderSettlement>();

        foreach (var (providerRef, intent) in Intents)
        {
            if (intent.Status != PaymentStatus.Succeeded || Hidden.ContainsKey(providerRef))
            {
                continue;
            }

            var currency = Currency.FromCode(intent.Currency).Value;

            settlements.Add(new ProviderSettlement(
                providerRef,
                $"txn_{providerRef}",
                Money.Of(intent.Amount, currency),
                IsRefund: false,
                to.AddMinutes(-1)));

            if (intent.Refunded > 0m)
            {
                settlements.Add(new ProviderSettlement(
                    providerRef,
                    $"txn_refund_{providerRef}",
                    Money.Of(intent.Refunded, currency),
                    IsRefund: true,
                    to.AddMinutes(-1)));
            }
        }

        return Task.FromResult(
            Result<IReadOnlyList<ProviderSettlement>>.Success(settlements));
    }

    /// <summary>Whether listing settlements should report the provider as unreachable.</summary>
    public static bool RefuseSettlementListing { get; set; }

    /// <summary>
    /// Stops a payment appearing in <see cref="ListSettlementsAsync"/>, as though the provider
    /// had no record of it.
    /// </summary>
    /// <param name="providerRef">The payment to hide.</param>
    public static void HideFromSettlements(string providerRef) => Hidden[providerRef] = true;

    /// <summary>
    /// Stops hiding anything, as though the provider's ledger had caught up.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="Reset"/> because the two mean different things to a test: Reset
    /// forgets every intent, so a payment that was hidden becomes a payment that never existed
    /// and the discrepancy stays. This leaves the intents in place and makes them visible again,
    /// which is what "the provider caught up" actually looks like.
    /// </remarks>
    public static void RevealAllSettlements() => Hidden.Clear();

    private static readonly ConcurrentDictionary<string, bool> Hidden = new(StringComparer.Ordinal);

    /// <summary>Marks a fake intent paid, as the provider's own UI would.</summary>
    /// <param name="providerRef">The intent to settle.</param>
    /// <returns>True when the intent existed and had not been cancelled.</returns>
    /// <remarks>
    /// Declines when the amount's minor units end in <see cref="DeclineCents"/>, so a test can
    /// drive a decline purely by what the basket costs.
    /// </remarks>
    public static bool Settle(string providerRef)
    {
        if (!Intents.TryGetValue(providerRef, out var intent) || intent.Cancelled)
        {
            return false;
        }

        var cents = (int)Math.Round(intent.Amount * 100m, MidpointRounding.AwayFromZero) % 100;

        Intents[providerRef] = intent with
        {
            Status = cents == DeclineCents ? PaymentStatus.Failed : PaymentStatus.Succeeded,
        };

        return true;
    }

    /// <summary>Builds the webhook body a settled intent would produce.</summary>
    /// <param name="providerRef">The intent.</param>
    /// <param name="eventId">The event id, so a test can replay the same delivery.</param>
    /// <returns>The JSON body.</returns>
    public static string WebhookBodyFor(string providerRef, string eventId)
    {
        var status = Intents.TryGetValue(providerRef, out var intent)
            ? intent.Status
            : PaymentStatus.Succeeded;

        var type = status == PaymentStatus.Succeeded ? "payment.succeeded" : "payment.failed";

        return JsonSerializer.Serialize(
            new FakeWebhookBody(
                eventId,
                type,
                providerRef,
                status,
                status == PaymentStatus.Failed ? "card_declined" : null,
                intent?.OrderId),
            JsonOptions);
    }

    /// <summary>Forgets every intent. Called between tests that assert on provider state.</summary>
    public static void Reset()
    {
        Intents.Clear();
        KeyToRef.Clear();
        KeyToRefund.Clear();
        Hidden.Clear();
        RefuseRefunds = false;
        RefuseSettlementListing = false;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record Intent(
        decimal Amount,
        string Currency,
        PaymentStatus Status,
        decimal Refunded,
        Guid OrderId,
        bool Cancelled = false);

    private sealed record FakeWebhookBody(
        string EventId,
        string EventType,
        string ProviderRef,
        PaymentStatus Status,
        string? FailureReason,
        Guid? OrderId = null);
}
