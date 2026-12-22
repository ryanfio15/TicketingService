using System.Diagnostics.Metrics;

namespace Ticketing.Application.Abstractions;

/// <summary>
/// The business metrics spec section 13 asks for.
/// </summary>
/// <remarks>
/// Built on <see cref="Meter"/> from the base class library rather than on an OpenTelemetry type,
/// so the Application layer takes no dependency on a particular telemetry vendor and the hosts
/// decide where the numbers go. The API and the worker both subscribe to
/// <see cref="MeterName"/>; swapping exporters is a composition-root change and nothing here
/// moves.
///
/// Counters, not gauges, for anything that is an event: a counter survives a restart being reset
/// to zero because the backend differentiates it, while a gauge of "orders confirmed" would be
/// meaningless. The gauges in this system are all "how far behind is X", which is genuinely a
/// level and is published by the worker where the lag can actually be measured.
///
/// Tag cardinality is kept deliberately low. An organization id on every counter would be the
/// obvious thing to add and would multiply every series by the tenant count, which is how a
/// metrics bill and a dashboard both become unusable. The per-tenant question is a reporting
/// question, and spec section 12.7's reports answer it from the database.
/// </remarks>
public sealed class TicketingMetrics : IDisposable
{
    /// <summary>The meter name both hosts subscribe to.</summary>
    public const string MeterName = "Ticketing";

    private readonly Meter _meter;
    private readonly Counter<long> _holdsPlaced;
    private readonly Counter<long> _holdsRefused;
    private readonly Counter<long> _ordersConfirmed;
    private readonly Counter<long> _paymentsFailed;
    private readonly Counter<long> _refunds;
    private readonly Counter<long> _redemptions;
    private readonly Counter<long> _webhookDeliveries;

    /// <summary>Creates the instruments.</summary>
    /// <param name="meterFactory">
    /// The host's meter factory, so the meter is disposed with the container and a test can
    /// observe it without reaching for a static.
    /// </param>
    public TicketingMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);

        _meter = meterFactory.Create(MeterName);

        _holdsPlaced = _meter.CreateCounter<long>(
            "ticketing.holds.placed",
            unit: "{hold}",
            description: "Holds successfully placed on inventory.");

        _holdsRefused = _meter.CreateCounter<long>(
            "ticketing.holds.refused",
            unit: "{hold}",
            description: "Hold attempts refused, tagged with why. The sold-out rate is the "
                + "'insufficient' share of this against holds.placed.");

        _ordersConfirmed = _meter.CreateCounter<long>(
            "ticketing.orders.confirmed",
            unit: "{order}",
            description: "Orders that reached Confirmed and issued admissions.");

        _paymentsFailed = _meter.CreateCounter<long>(
            "ticketing.payments.failed",
            unit: "{payment}",
            description: "Payments the provider declined or refused.");

        _refunds = _meter.CreateCounter<long>(
            "ticketing.refunds",
            unit: "{refund}",
            description: "Refunds, tagged with their outcome.");

        _redemptions = _meter.CreateCounter<long>(
            "ticketing.redemptions",
            unit: "{scan}",
            description: "Scans at a gate, tagged with the decision. Rejections are included "
                + "because a gate report is mostly made of them.");

        _webhookDeliveries = _meter.CreateCounter<long>(
            "ticketing.webhooks.deliveries",
            unit: "{delivery}",
            description: "Outbound webhook attempts, tagged with their outcome.");
    }

    /// <summary>Records a hold that took inventory.</summary>
    /// <param name="quantity">How many units.</param>
    public void HoldPlaced(int quantity) => _holdsPlaced.Add(quantity);

    /// <summary>Records a hold attempt that was refused.</summary>
    /// <param name="reason">
    /// Why, as a low-cardinality error code. This is what makes the spec section 13 "409 sold-out
    /// rate" answerable: sold out is one reason among several, and a single refused counter could
    /// not tell a sold-out slot from a misconfigured ticket type.
    /// </param>
    public void HoldRefused(string reason) =>
        _holdsRefused.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Records an order reaching Confirmed.</summary>
    public void OrderConfirmed() => _ordersConfirmed.Add(1);

    /// <summary>Records a payment the provider would not take.</summary>
    /// <param name="reason">The provider's reason, already normalised to a short code.</param>
    public void PaymentFailed(string reason) =>
        _paymentsFailed.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Records a refund outcome.</summary>
    /// <param name="outcome">Succeeded, failed, or pending.</param>
    public void Refund(string outcome) =>
        _refunds.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>Records a scan at a gate.</summary>
    /// <param name="result">The decision, which is the tag a gate dashboard groups by.</param>
    public void Redemption(string result) =>
        _redemptions.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <summary>Records a webhook delivery attempt.</summary>
    /// <param name="outcome">Delivered, retrying, or dead-lettered.</param>
    public void WebhookDelivery(string outcome) =>
        _webhookDeliveries.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();
}
