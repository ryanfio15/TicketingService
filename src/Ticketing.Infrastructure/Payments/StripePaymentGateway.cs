using System.Globalization;
using Microsoft.Extensions.Configuration;
using Stripe;
using Stripe.Checkout;
using Ticketing.Application.Payments;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using DomainPaymentStatus = Ticketing.Domain.Payments.PaymentStatus;

namespace Ticketing.Infrastructure.Payments;

/// <summary>
/// Stripe adapter, in test mode for Phase 1 (docs/design/phase1.md section 9).
/// </summary>
/// <param name="configuration">Application configuration, for the keys.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// <para>
/// <strong>No card data passes through here</strong> (CLAUDE.md invariant 6). This creates an
/// intent and hands back a client secret; the browser collects the card in Stripe's own hosted
/// fields and posts it straight to Stripe. The API never sees a card number, which is what keeps
/// PCI scope at SAQ A.
/// </para>
/// <para>
/// Amounts go to Stripe as integer minor units, converted once here at the boundary (spec
/// section 9). Everything inside the application stays <c>decimal</c>, because a currency's minor
/// unit is a presentation detail of this provider's API, not a property of money.
/// </para>
/// <para>
/// <strong>Not covered by automated tests.</strong> CLAUDE.md requires the suite to use the fake,
/// so this adapter is exercised by the manual test-mode run in <c>docs/demos</c>. That is a real
/// gap and it is deliberate: a CI run that fails because Stripe's sandbox is slow teaches nothing.
/// </para>
/// </remarks>
internal sealed class StripePaymentGateway : IPaymentGateway
{
    private readonly string _webhookSecret;
    private readonly PaymentIntentService _intents;
    private readonly SessionService _sessions;
    private readonly RefundService _refunds;
    private readonly BalanceTransactionService _balanceTransactions;
    private readonly TimeProvider _timeProvider;

    public StripePaymentGateway(IConfiguration configuration, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var secretKey = configuration["Payments:Stripe:SecretKey"]
            ?? throw new InvalidOperationException(
                "Payments:Stripe:SecretKey is not configured. Set it with dotnet user-secrets, "
                + "never in appsettings (CLAUDE.md).");

        _webhookSecret = configuration["Payments:Stripe:WebhookSecret"]
            ?? throw new InvalidOperationException(
                "Payments:Stripe:WebhookSecret is not configured. Without it no webhook can be "
                + "verified, and an unverified webhook would let anyone confirm an order.");

        var client = new StripeClient(secretKey);
        _intents = new PaymentIntentService(client);
        _sessions = new SessionService(client);
        _refunds = new RefundService(client);
        _balanceTransactions = new BalanceTransactionService(client);
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public string Provider => "stripe";

    /// <inheritdoc />
    public async Task<Result<PaymentIntentResult>> CreateTopUpIntentAsync(
        Guid organizationId,
        Guid orderId,
        Money amount,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var intent = await _intents
                .CreateAsync(
                    new PaymentIntentCreateOptions
                    {
                        Amount = ToMinorUnits(amount.Amount, amount.Currency),
                        Currency = amount.Currency.Code.ToLowerInvariant(),
                        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["order_id"] = orderId.ToString(),
                            ["organization_id"] = organizationId.ToString(),

                            // So the reconciler and any human reading the dashboard can tell a
                            // top-up from the original sale without joining back to this API.
                            ["purpose"] = "exchange_top_up",
                        },
                        AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                        {
                            Enabled = true,
                        },
                    },
                    new RequestOptions { IdempotencyKey = idempotencyKey },
                    cancellationToken).ConfigureAwait(false);

            return Result<PaymentIntentResult>.Success(new PaymentIntentResult(
                intent.Id,
                intent.ClientSecret,
                ToDomainStatus(intent.Status)));
        }
        catch (StripeException)
        {
            return Result<PaymentIntentResult>.Failure(PaymentErrors.ProviderUnavailable);
        }
    }

    /// <inheritdoc />
    public async Task<Result<PaymentIntentResult>> CreateIntentAsync(
        Order order,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        var currency = Currency.FromCode(order.Currency);
        if (currency.IsFailure)
        {
            return Result<PaymentIntentResult>.Failure(PaymentErrors.Incomplete);
        }

        try
        {
            var intent = await _intents.CreateAsync(
                new PaymentIntentCreateOptions
                {
                    Amount = ToMinorUnits(order.Total, currency.Value),
                    Currency = order.Currency.ToLowerInvariant(),
                    // Stripe's own idempotency, keyed by the order, so a retried checkout returns
                    // the same intent rather than a second one the buyer could also pay.
                    Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["order_id"] = order.Id.ToString(),
                        ["organization_id"] = order.OrganizationId.ToString(),
                    },
                    AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                    {
                        Enabled = true,
                    },
                },
                new RequestOptions { IdempotencyKey = idempotencyKey },
                cancellationToken).ConfigureAwait(false);

            return Result<PaymentIntentResult>.Success(new PaymentIntentResult(
                intent.Id,
                intent.ClientSecret,
                ToDomainStatus(intent.Status)));
        }
        catch (StripeException)
        {
            // Deliberately not surfacing Stripe's message: it can carry request details, and the
            // caller's correct response is the same whatever it said -- the order stands, the
            // holds are live, and they may retry.
            return Result<PaymentIntentResult>.Failure(PaymentErrors.ProviderUnavailable);
        }
    }

    /// <summary>
    /// Stripe's shortest permitted session life, in minutes.
    /// </summary>
    /// <remarks>
    /// Stripe refuses an <c>expires_at</c> less than 30 minutes away, and a checkout hold lasts 15
    /// (spec section 6). The two cannot be made to agree, so the session is created at Stripe's
    /// minimum and the gap is accepted: a shopper who pays after their hold has lapsed is refunded
    /// by the late-payment path spec section 9 already defines, because invariant 1 forbids
    /// overselling to keep a payment (ADR 0032 decision 5).
    /// </remarks>
    private const int SessionMinutes = 30;

    /// <inheritdoc />
    public async Task<Result<CheckoutSessionResult>> CreateCheckoutSessionAsync(
        Order order,
        CheckoutReturnUrls returnUrls,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(returnUrls);

        var currency = Currency.FromCode(order.Currency);
        if (currency.IsFailure)
        {
            return Result<CheckoutSessionResult>.Failure(PaymentErrors.Incomplete);
        }

        try
        {
            var session = await _sessions.CreateAsync(
                new SessionCreateOptions
                {
                    Mode = "payment",
                    SuccessUrl = returnUrls.SuccessUrl,
                    CancelUrl = returnUrls.CancelUrl,
                    ExpiresAt = _timeProvider.GetUtcNow().AddMinutes(SessionMinutes).UtcDateTime,

                    // One line item for the frozen total, not one per order line. The storefront
                    // itemises the basket before the shopper leaves it, and re-deriving a
                    // breakdown here -- unit prices, quantities, fees, tax, each rounded to minor
                    // units -- is how the figure on Stripe's page comes to disagree with the frozen
                    // one in this database by a penny (invariant 4, ADR 0032 decision 3).
                    LineItems =
                    [
                        new SessionLineItemOptions
                        {
                            Quantity = 1,
                            PriceData = new SessionLineItemPriceDataOptions
                            {
                                Currency = order.Currency.ToLowerInvariant(),
                                UnitAmount = ToMinorUnits(order.Total, currency.Value),
                                ProductData = new SessionLineItemPriceDataProductDataOptions
                                {
                                    Name = "Tickets",
                                    Description = $"Order {order.Id}",
                                },
                            },
                        },
                    ],

                    // On the payment intent, not only on the session. The webhook reads order_id
                    // from the intent's metadata, and a session that carried it alone would
                    // produce payment_intent.succeeded events this API could not attribute to an
                    // order -- which is the one thing that must never happen to a payment.
                    PaymentIntentData = new SessionPaymentIntentDataOptions
                    {
                        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["order_id"] = order.Id.ToString(),
                            ["organization_id"] = order.OrganizationId.ToString(),
                        },
                    },
                    Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["order_id"] = order.Id.ToString(),
                        ["organization_id"] = order.OrganizationId.ToString(),
                    },
                    ClientReferenceId = order.Id.ToString(),
                },
                new RequestOptions { IdempotencyKey = idempotencyKey },
                cancellationToken).ConfigureAwait(false);

            // The intent's reference is what is stored, never the session's, so everything
            // downstream -- the webhook, the reconciler, refunds, the settlement comparison -- goes
            // on working without knowing which surface collected the money (ADR 0032 decision 2).
            if (string.IsNullOrEmpty(session.PaymentIntentId))
            {
                return Result<CheckoutSessionResult>.Failure(PaymentErrors.ProviderUnavailable);
            }

            return Result<CheckoutSessionResult>.Success(new CheckoutSessionResult(
                session.PaymentIntentId,
                session.Url,
                DomainPaymentStatus.Pending));
        }
        catch (StripeException)
        {
            return Result<CheckoutSessionResult>.Failure(PaymentErrors.ProviderUnavailable);
        }
    }

    /// <inheritdoc />
    public async Task<Result<DomainPaymentStatus>> GetStatusAsync(
        string providerRef,
        CancellationToken cancellationToken)
    {
        try
        {
            var intent = await _intents
                .GetAsync(providerRef, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return Result<DomainPaymentStatus>.Success(ToDomainStatus(intent.Status));
        }
        catch (StripeException)
        {
            return Result<DomainPaymentStatus>.Failure(PaymentErrors.ProviderUnavailable);
        }
    }

    /// <inheritdoc />
    public async Task<Result<DomainPaymentStatus>> CancelIntentAsync(
        string providerRef,
        CancellationToken cancellationToken)
    {
        try
        {
            var intent = await _intents
                .CancelAsync(
                    providerRef,
                    new PaymentIntentCancelOptions { CancellationReason = "abandoned" },
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return Result<DomainPaymentStatus>.Success(ToDomainStatus(intent.Status));
        }
        catch (StripeException)
        {
            // Stripe refuses to cancel an intent that is already paid or already cancelled. Which
            // of those it is, or whether Stripe is simply unreachable, is what the status says.
            return await GetStatusAsync(providerRef, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<Result<RefundResult>> RefundAsync(
        string providerRef,
        Money amount,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var refund = await _refunds.CreateAsync(
                new RefundCreateOptions
                {
                    PaymentIntent = providerRef,
                    Amount = ToMinorUnits(amount.Amount, amount.Currency),
                },
                new RequestOptions { IdempotencyKey = idempotencyKey },
                cancellationToken).ConfigureAwait(false);

            return Result<RefundResult>.Success(new RefundResult(refund.Id, amount));
        }
        catch (StripeException)
        {
            return Result<RefundResult>.Failure(PaymentErrors.ProviderUnavailable);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads Stripe's balance transactions, which is its own ledger of money that actually moved,
    /// rather than the payment intents this system already knows about. That distinction is the
    /// whole value of the check: an intent lookup can only confirm what is already on file, while
    /// the exception worth catching is a charge or refund this database has no row for.
    ///
    /// Paged until exhausted. Stopping at the first page would silently reconcile against part of
    /// a day and report everything beyond it as missing — a false alarm far worse than no check,
    /// because Finance would stop trusting the list.
    /// </remarks>
    public async Task<Result<IReadOnlyList<ProviderSettlement>>> ListSettlementsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        try
        {
            var settlements = new List<ProviderSettlement>();

            var options = new BalanceTransactionListOptions
            {
                Created = new DateRangeOptions
                {
                    GreaterThanOrEqual = from.UtcDateTime,
                    LessThan = to.UtcDateTime,
                },
                Limit = 100,
                Expand = ["data.source"],
            };

            await foreach (var transaction in _balanceTransactions
                .ListAutoPagingAsync(options, cancellationToken: cancellationToken)
                .ConfigureAwait(false))
            {
                // Only charges and refunds. Stripe's ledger also carries payouts, fees and
                // adjustments, which are real money movements but not ones this system has a
                // matching row for; counting them would make every day report extras.
                var isRefund = string.Equals(transaction.Type, "refund", StringComparison.Ordinal);
                var isCharge = string.Equals(transaction.Type, "charge", StringComparison.Ordinal);

                if (!isRefund && !isCharge)
                {
                    continue;
                }

                var intentRef = transaction.Source switch
                {
                    Charge charge => charge.PaymentIntentId,
                    Stripe.Refund refund => refund.PaymentIntentId,
                    _ => null,
                };

                if (string.IsNullOrEmpty(intentRef))
                {
                    continue;
                }

                var currency = Currency.FromCode(transaction.Currency.ToUpperInvariant());
                if (currency.IsFailure)
                {
                    continue;
                }

                settlements.Add(new ProviderSettlement(
                    intentRef,
                    transaction.Id,
                    Money.Of(
                        FromMinorUnits(Math.Abs(transaction.Amount), currency.Value),
                        currency.Value),
                    isRefund,
                    transaction.Created));
            }

            return Result<IReadOnlyList<ProviderSettlement>>.Success(settlements);
        }
        catch (StripeException)
        {
            // Reported, never guessed at: a provider that cannot be reached must produce no
            // exceptions rather than a list claiming everything is missing.
            return Result<IReadOnlyList<ProviderSettlement>>.Failure(
                PaymentErrors.ProviderUnavailable);
        }
    }

    /// <inheritdoc />
    public Result<WebhookEvent> VerifyAndParseWebhook(
        string body,
        IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        if (!headers.TryGetValue("Stripe-Signature", out var signature))
        {
            return Result<WebhookEvent>.Failure(PaymentErrors.WebhookSignatureInvalid);
        }

        try
        {
            // Verified against the raw body. Stripe signs the exact bytes, so the controller reads
            // the stream as text and never lets model binding near it.
            var stripeEvent = EventUtility.ConstructEvent(body, signature, _webhookSecret);

            if (stripeEvent.Data.Object is not PaymentIntent intent)
            {
                // An event about something other than a payment intent. Reported as a no-op
                // success upstream rather than an error, because Stripe sends many event types
                // and only some concern this API.
                return Result<WebhookEvent>.Success(new WebhookEvent(
                    stripeEvent.Id,
                    stripeEvent.Type,
                    string.Empty,
                    DomainPaymentStatus.Pending,
                    null));
            }

            return Result<WebhookEvent>.Success(new WebhookEvent(
                stripeEvent.Id,
                stripeEvent.Type,
                intent.Id,
                ToDomainStatus(intent.Status),
                intent.LastPaymentError?.Code ?? intent.CancellationReason,
                intent.Metadata?.GetValueOrDefault("order_id") is { } orderId
                    && Guid.TryParse(orderId, out var id)
                        ? id
                        : null));
        }
        catch (StripeException)
        {
            return Result<WebhookEvent>.Failure(PaymentErrors.WebhookSignatureInvalid);
        }
    }

    /// <summary>
    /// Converts a decimal amount to the integer minor units Stripe expects.
    /// </summary>
    /// <remarks>
    /// Rounded away from zero, matching the pricing engine, so the amount charged is the amount
    /// quoted. Using the currency's own minor-unit count matters: sending 1000 for ¥1000 is
    /// correct, while treating it as cents would charge a hundredth of the price.
    /// </remarks>
    private static long ToMinorUnits(decimal amount, Currency currency)
    {
        var factor = (decimal)Math.Pow(10, currency.MinorUnits);

        return (long)Math.Round(amount * factor, MidpointRounding.AwayFromZero);
    }

    private static decimal FromMinorUnits(long minorUnits, Currency currency)
    {
        var factor = (decimal)Math.Pow(10, currency.MinorUnits);

        return minorUnits / factor;
    }

    private static DomainPaymentStatus ToDomainStatus(string stripeStatus) => stripeStatus switch
    {
        "succeeded" => DomainPaymentStatus.Succeeded,
        "canceled" => DomainPaymentStatus.Failed,
        // Everything else -- requires_payment_method, requires_confirmation, requires_action,
        // processing -- is a buyer who has not finished yet, not a failure.
        _ => DomainPaymentStatus.Pending,
    };
}
