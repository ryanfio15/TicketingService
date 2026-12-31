using System.Net;
using Ticketing.Application.Auditing;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Admin;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Common;
using Ticketing.Domain.Idempotency;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Organizations;
using Ticketing.Domain.Partners;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Pricing;
using Ticketing.Domain.Reconciliation;
using Ticketing.Domain.Reporting;
using Ticketing.Domain.Sharding;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Venues;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Api.Errors;

/// <summary>
/// The single place that turns a domain <see cref="Error"/> into an HTTP status code.
/// Controllers never build an error body or pick a status themselves
/// (CLAUDE.md API conventions).
/// </summary>
/// <remarks>
/// Mappings are explicit rather than inferred from the code's shape. A rule like "anything
/// ending in _INVALID is a 422" quietly does the wrong thing the first time an error does not
/// fit the pattern, and the status code is part of the API contract: clients branch on it
/// before reading the body. <c>ErrorCatalogTests</c> fails the build when a new domain error
/// is added without a mapping here.
/// </remarks>
public static class ErrorCatalog
{
    private static readonly Dictionary<string, HttpStatusCode> Mappings = new(StringComparer.Ordinal)
    {
        // The event is between two databases for a few seconds.
        [SliceErrors.Moving.Code] = HttpStatusCode.ServiceUnavailable,

        // Validation: well-formed request, fails a business rule.
        [CurrencyErrors.Invalid.Code] = HttpStatusCode.UnprocessableEntity,
        [MoneyErrors.CurrencyMismatch.Code] = HttpStatusCode.UnprocessableEntity,
        [MoneyErrors.NegativeQuantity.Code] = HttpStatusCode.UnprocessableEntity,
        [OrganizationErrors.NameRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [OrganizationErrors.IdRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [VenueErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [VenueErrors.NameRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [VenueErrors.TimeZoneInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [VenueErrors.CapacityInvalid.Code] = HttpStatusCode.UnprocessableEntity,

        // Only reachable from seeding, which chooses the identity itself, so a client can never
        // provoke it. Mapped anyway because the catalogue is exhaustive by design.
        [VenueErrors.IdRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [VenueErrors.TaxJurisdictionInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [AuditErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [OutboxErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [ShardTaskErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [IdempotencyErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,

        // Same key, different body. The client must fix the request, so 422 not 409.
        [IdempotencyErrors.KeyReusedWithDifferentBody.Code] = HttpStatusCode.UnprocessableEntity,

        // Pagination: the client sent a cursor this API did not issue.
        [PaginationErrors.CursorInvalid.Code] = HttpStatusCode.UnprocessableEntity,

        // Audit queries: an entity id without the entity type it belongs to.
        [AuditQueryErrors.EntityRequiredWithId.Code] = HttpStatusCode.UnprocessableEntity,

        // Money on the wire: the amount was not a plain invariant-culture decimal string.
        [MoneyFormatErrors.AmountInvalid.Code] = HttpStatusCode.UnprocessableEntity,

        // Conflicts with current state. The client should retry or show the user.
        [IdempotencyErrors.InProgress.Code] = HttpStatusCode.Conflict,
        [IdempotencyErrors.AlreadyCompleted.Code] = HttpStatusCode.Conflict,
        [OutboxErrors.AlreadyDispatched.Code] = HttpStatusCode.Conflict,
        [ShardTaskErrors.AlreadyAnswered.Code] = HttpStatusCode.Conflict,
        [ShardTaskErrors.AlreadyComplete.Code] = HttpStatusCode.Conflict,
        [ShardTaskErrors.NotAnswered.Code] = HttpStatusCode.Conflict,
        [VenueErrors.NameTaken.Code] = HttpStatusCode.Conflict,

        // Product configuration and publish rules (spec section 12.6). An incomplete product is
        // a state conflict, not a malformed request: the caller must add ticket types or slots,
        // not fix the body they sent.
        [ProductErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [ProductErrors.VenueRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [ProductErrors.NameRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [ProductErrors.KindInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ProductErrors.DescriptionTooLong.Code] = HttpStatusCode.UnprocessableEntity,
        [ProductErrors.CapacityInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ProductErrors.HoldMinutesInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ProductErrors.ExpectedOrdersInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ProductErrors.ArchivedIsReadOnly.Code] = HttpStatusCode.Conflict,
        [ProductErrors.NoTicketTypes.Code] = HttpStatusCode.Conflict,
        [ProductErrors.TicketTypeWithoutPrice.Code] = HttpStatusCode.Conflict,
        [ProductErrors.NoFutureSlots.Code] = HttpStatusCode.Conflict,

        // Ticket types: the admission categories and their base prices.
        [TicketTypeErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketTypeErrors.ProductRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketTypeErrors.CodeInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketTypeErrors.NameRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketTypeErrors.PriceNegative.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketTypeErrors.QuantityRangeInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketTypeErrors.CodeTaken.Code] = HttpStatusCode.Conflict,

        // Slots: the dated occurrences, and the recurrence rules that generate them. An
        // unusable rule is a malformed request (422); a clash with slots that already exist is
        // a state conflict (409).
        [SlotErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.ProductRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.TimesInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.SalesWindowInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.RecurrenceDatesInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.RecurrenceTooLong.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.RecurrenceTimesInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.RecurrenceIntervalInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.DurationInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.RecurrenceMatchesNothing.Code] = HttpStatusCode.UnprocessableEntity,

        // The caller must split the run, which is a change to the request they sent.
        [SlotErrors.BatchTooLarge.Code] = HttpStatusCode.UnprocessableEntity,

        [SlotErrors.CancelledIsReadOnly.Code] = HttpStatusCode.Conflict,
        [SlotErrors.AlreadyExists.Code] = HttpStatusCode.Conflict,

        // Users and roles (spec 12.6, ADR 0004). Losing the last administrator is a state
        // conflict: the request is well formed, but the organization cannot be left that way.
        [AppUserErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [AppUserErrors.SubjectRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [AppUserErrors.DisplayNameRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [AppUserErrors.EmailInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [AppUserErrors.RolesRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [AppUserErrors.RoleUnknown.Code] = HttpStatusCode.UnprocessableEntity,
        [AppUserErrors.SubjectTaken.Code] = HttpStatusCode.Conflict,
        [AppUserErrors.LastAdministrator.Code] = HttpStatusCode.Conflict,

        // Inventory (spec section 6). Insufficient is a 409 and not a 422: the request was
        // perfectly valid, and the same request may well succeed a second later when someone
        // else's hold lapses. Telling a client to "fix the request" would be wrong advice.
        [InventoryErrors.Insufficient.Code] = HttpStatusCode.Conflict,
        [InventoryErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [InventoryErrors.SlotRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [InventoryErrors.TicketTypeRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [InventoryErrors.CapacityNegative.Code] = HttpStatusCode.UnprocessableEntity,
        [InventoryErrors.QuantityInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [InventoryErrors.ExpiryInvalid.Code] = HttpStatusCode.UnprocessableEntity,

        // The hold lapsed, converted or was released before this call. A state conflict: the
        // caller must start again with a fresh hold, not correct their request.
        [InventoryErrors.HoldNotConvertible.Code] = HttpStatusCode.Conflict,
        [InventoryErrors.HoldNotExtendable.Code] = HttpStatusCode.Conflict,

        // State conflicts, not malformed requests: the slot's window or the pool's committed
        // units are what stand in the way, and the same request may succeed later.
        [InventoryErrors.NotOnSale.Code] = HttpStatusCode.Conflict,
        [InventoryErrors.CapacityBelowCommitted.Code] = HttpStatusCode.Conflict,
        [InventoryErrors.AllotmentExceedsShared.Code] = HttpStatusCode.Conflict,
        [InventoryErrors.AllotmentBelowCommitted.Code] = HttpStatusCode.Conflict,
        [InventoryErrors.AllotmentSettingsOnSharedPool.Code] = HttpStatusCode.UnprocessableEntity,

        // The caller asked for a quantity this ticket type does not allow. They must change it.
        [InventoryErrors.QuantityOutsideTicketTypeLimits.Code] = HttpStatusCode.UnprocessableEntity,

        // A slot with no pool is a provisioning fault rather than a client mistake, but 404 is
        // still the honest answer: there is no inventory at that address to act on.
        [InventoryErrors.PoolNotFound.Code] = HttpStatusCode.NotFound,

        // Pricing (spec section 7, ADR 0005). A misconfigured rule is a malformed request; a
        // basket that prices below zero or names an unpriced ticket type is a state conflict,
        // because the request was fine and the configuration is what is wrong.
        [PricingErrors.LineIncomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [PricingErrors.QuantityInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [PricingErrors.BasePriceNegative.Code] = HttpStatusCode.UnprocessableEntity,
        [PricingErrors.BasketEmpty.Code] = HttpStatusCode.UnprocessableEntity,
        [PricingErrors.CurrencyMismatch.Code] = HttpStatusCode.UnprocessableEntity,
        [PricingErrors.RuleInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [PricingErrors.NegativeTotal.Code] = HttpStatusCode.Conflict,
        [PricingErrors.TicketTypeUnpriced.Code] = HttpStatusCode.Conflict,
        [PricingErrors.RedemptionIncomplete.Code] = HttpStatusCode.UnprocessableEntity,

        // The code ran out while the buyer was deciding. A state conflict: the request was fine
        // and the same basket priced without the code will go through.
        [PricingErrors.PromoCodeExhausted.Code] = HttpStatusCode.Conflict,

        [PricingErrors.RuleNotFound.Code] = HttpStatusCode.NotFound,

        // Carts, orders and payments (spec section 9).
        [CartErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [CartErrors.CustomerReferenceInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [CartErrors.Empty.Code] = HttpStatusCode.Conflict,
        [CartErrors.NotOpen.Code] = HttpStatusCode.Conflict,
        [CartErrors.TooManyItems.Code] = HttpStatusCode.Conflict,
        [CartErrors.NotFound.Code] = HttpStatusCode.NotFound,
        [CartErrors.ItemNotFound.Code] = HttpStatusCode.NotFound,

        [OrderErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [OrderErrors.NoLines.Code] = HttpStatusCode.UnprocessableEntity,
        [OrderErrors.TotalNegative.Code] = HttpStatusCode.UnprocessableEntity,
        [OrderErrors.RefundAmountInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [OrderErrors.NotFound.Code] = HttpStatusCode.NotFound,

        // State conflicts. The request was well formed; the order simply cannot do that now.
        [OrderErrors.InvalidState.Code] = HttpStatusCode.Conflict,
        [OrderErrors.RefundExceedsTotal.Code] = HttpStatusCode.Conflict,
        [OrderErrors.HoldLapsed.Code] = HttpStatusCode.Conflict,

        // Spec section 9 names this one explicitly: checkout returns it with the new quote
        // instead of silently charging a total the buyer never agreed to.
        [OrderErrors.PriceChanged.Code] = HttpStatusCode.Conflict,

        [PaymentErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [PaymentErrors.AmountInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [PaymentErrors.InvalidState.Code] = HttpStatusCode.Conflict,
        [PaymentErrors.RefundExceedsPayment.Code] = HttpStatusCode.Conflict,
        [PaymentErrors.NotFound.Code] = HttpStatusCode.NotFound,

        // The provider could not be reached. 503 rather than 500: nothing here is broken, the
        // dependency is, and the caller should retry rather than report a bug.
        [PaymentErrors.ProviderUnavailable.Code] = HttpStatusCode.ServiceUnavailable,
        [ReportingErrors.NotReady.Code] = HttpStatusCode.ServiceUnavailable,

        // A webhook whose signature did not verify. 400 and never retryable.
        [PaymentErrors.WebhookSignatureInvalid.Code] = HttpStatusCode.BadRequest,

        // 422, not 400: the request parsed, and the URL is a perfectly good URL. What is wrong is
        // that this deployment does not recognise its origin, which is a business rule (ADR 0032).
        [PaymentErrors.ReturnUrlNotAllowed.Code] = HttpStatusCode.UnprocessableEntity,

        // Tickets (spec sections 10 and 11). Issuance validation is 422; everything that means
        // "this ticket cannot do that now" is a state conflict.
        [TicketErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketErrors.OrderRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketErrors.SlotRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketErrors.TicketTypeRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketErrors.ValidityWindowInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketErrors.MaxRedemptionsInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketErrors.VoidReasonRequired.Code] = HttpStatusCode.UnprocessableEntity,

        // Note that a scan never reaches these. Spec section 10 makes rejection a normal
        // outcome, so POST /redemptions answers 200 with a result rather than an error body —
        // these statuses apply when the same rule is broken through an after-sale endpoint.
        [TicketErrors.CodeMalformed.Code] = HttpStatusCode.UnprocessableEntity,
        [TicketErrors.NotVoidable.Code] = HttpStatusCode.Conflict,
        [TicketErrors.NotRefundable.Code] = HttpStatusCode.Conflict,
        [TicketErrors.NotExchangeable.Code] = HttpStatusCode.Conflict,
        [TicketErrors.NotReissuable.Code] = HttpStatusCode.Conflict,
        [TicketErrors.AlreadyRedeemed.Code] = HttpStatusCode.Conflict,
        [TicketErrors.NotFound.Code] = HttpStatusCode.NotFound,
        [ProductErrors.RefundPolicyInvalid.Code] = HttpStatusCode.UnprocessableEntity,

        // Refunds (spec section 11).
        [RefundErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [RefundErrors.ReasonRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [RefundErrors.AmountInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [RefundErrors.FeeInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [RefundErrors.NoTickets.Code] = HttpStatusCode.UnprocessableEntity,
        [RefundErrors.TicketsNotOnOrder.Code] = HttpStatusCode.UnprocessableEntity,
        [RefundErrors.InvalidState.Code] = HttpStatusCode.Conflict,
        [RefundErrors.InProgress.Code] = HttpStatusCode.Conflict,
        [RefundErrors.NotFound.Code] = HttpStatusCode.NotFound,

        // Exchanges (spec section 11).
        [ExchangeErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [ExchangeErrors.QuantityInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ExchangeErrors.AmountsInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ExchangeErrors.NoTickets.Code] = HttpStatusCode.UnprocessableEntity,
        [ExchangeErrors.TicketsNotOnOrder.Code] = HttpStatusCode.UnprocessableEntity,
        [ExchangeErrors.InvalidState.Code] = HttpStatusCode.Conflict,
        [ExchangeErrors.NotFound.Code] = HttpStatusCode.NotFound,

        // Slot cancellation (spec section 11).
        [SlotErrors.CancellationIncomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.CancellationReasonRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [SlotErrors.CancellationFinished.Code] = HttpStatusCode.Conflict,
        [SlotErrors.CancellationNotFound.Code] = HttpStatusCode.NotFound,

        // Spec section 11 step 1 names this one: no inventory on the target slot answers 409,
        // and the original tickets are untouched.
        [ExchangeErrors.TargetUnavailable.Code] = HttpStatusCode.Conflict,
        [ExchangeErrors.InProgress.Code] = HttpStatusCode.Conflict,
        [ExchangeErrors.OneEventAtATime.Code] = HttpStatusCode.UnprocessableEntity,

        // The product says it is too late. A state conflict rather than a validation failure:
        // the request was well formed and would have worked yesterday.
        [RefundErrors.CutoffPassed.Code] = HttpStatusCode.Conflict,

        // 403, not 422. The caller is authenticated and the request is valid; their role simply
        // does not reach this amount, and spec section 11 expects Finance to be able to.
        [RefundErrors.ExceedsAuthority.Code] = HttpStatusCode.Forbidden,
        [TicketErrors.DeviceRequired.Code] = HttpStatusCode.UnprocessableEntity,

        // A gate token with no venue_id claim cannot have the venue guard applied to it, so the
        // scan is refused outright rather than admitted without the check (spec section 10).
        [TicketErrors.GateVenueRequired.Code] = HttpStatusCode.Forbidden,

        // A barcode that does not parse or does not verify. 422 when it arrives through an
        // after-sale endpoint; a gate scan reports it as a result on a 200 instead.
        [TicketErrors.BarcodeInvalid.Code] = HttpStatusCode.UnprocessableEntity,

        // A key stored without all of its parts is a bug in this service, not a client error.
        [TicketErrors.SigningKeyIncomplete.Code] = HttpStatusCode.InternalServerError,

        [InboxErrors.Incomplete.Code] = HttpStatusCode.BadRequest,

        // Authenticated, and the token is sound, but this organization has withdrawn their
        // access. 403 rather than 401: re-authenticating would succeed and change nothing.
        [AppUserErrors.Disabled.Code] = HttpStatusCode.Forbidden,

        // Absent, or belonging to another tenant. 404 either way so ids cannot be probed.
        [AppUserErrors.NotFound.Code] = HttpStatusCode.NotFound,
        [SlotErrors.NotFound.Code] = HttpStatusCode.NotFound,
        [TicketTypeErrors.NotFound.Code] = HttpStatusCode.NotFound,
        [VenueErrors.NotFound.Code] = HttpStatusCode.NotFound,
        [ProductErrors.NotFound.Code] = HttpStatusCode.NotFound,
        [ProductErrors.VenueNotFound.Code] = HttpStatusCode.NotFound,

        // Optimistic concurrency on admin edits (spec section 4).
        [ConcurrencyErrors.IfMatchRequired.Code] = HttpStatusCode.PreconditionRequired,
        [ConcurrencyErrors.ETagStale.Code] = HttpStatusCode.PreconditionFailed,

        // Channel configuration (spec section 8).
        [ChannelErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.NameRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.CodeRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.TypeInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.PaymentModeInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.CatalogModeInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.OnAccountRequiresPartner.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.SalesWindowOffsetInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.MaxTicketsPerOrderInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.HoldMinutesInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.RateLimitTierInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.CatalogProductInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.CatalogNotRestricted.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.PartnerRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.PartnerRequiresPartnerType.Code] = HttpStatusCode.UnprocessableEntity,
        [ChannelErrors.CodeTaken.Code] = HttpStatusCode.Conflict,
        [ChannelErrors.PartnerHasChannel.Code] = HttpStatusCode.Conflict,
        [ChannelErrors.PartnerFixed.Code] = HttpStatusCode.Conflict,

        // Absent, or named by a token belonging to another tenant. 404 either way: saying
        // "forbidden" would confirm that a channel with that id exists somewhere.
        [ChannelErrors.NotFound.Code] = HttpStatusCode.NotFound,
        [ChannelErrors.CatalogProductNotFound.Code] = HttpStatusCode.NotFound,

        // The channel is configured but closed to this sale. A state conflict rather than a
        // validation failure: the body is correct and there is nothing in it to fix.
        [ChannelErrors.Suspended.Code] = HttpStatusCode.Conflict,
        [ChannelErrors.ProductNotInCatalog.Code] = HttpStatusCode.Conflict,
        [ChannelErrors.SalesWindowClosed.Code] = HttpStatusCode.Conflict,
        [ChannelErrors.OrderLimitExceeded.Code] = HttpStatusCode.Conflict,

        // Partner onboarding (spec section 12.6).
        [PartnerErrors.OrganizationRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [PartnerErrors.LegalNameRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [PartnerErrors.ContactEmailRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [PartnerErrors.ContactPhoneInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [PartnerErrors.PaymentModeInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [PartnerErrors.RateInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [PartnerErrors.WebhookUrlInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [PartnerErrors.WebhookUrlNotHttps.Code] = HttpStatusCode.UnprocessableEntity,
        [PartnerErrors.WebhookSecretRequired.Code] = HttpStatusCode.UnprocessableEntity,
        [PartnerErrors.NotFound.Code] = HttpStatusCode.NotFound,
        [PartnerErrors.WebhookNotRegistered.Code] = HttpStatusCode.NotFound,

        // Activation was asked for before credentials exist: a state conflict, since the body is
        // correct and the fix is another call rather than a different request.
        [PartnerErrors.NotReadyToActivate.Code] = HttpStatusCode.Conflict,

        // The identity provider returned something unusable. Not the caller's fault, and not a
        // bug in this service either, so 502 rather than 422 or 500.
        [PartnerErrors.ClientIdInvalid.Code] = HttpStatusCode.BadGateway,

        // The provider refused or was unreachable, and nothing was changed. 502 tells the
        // operator to retry rather than to alter the request.
        [PartnerErrors.CredentialProvisioningFailed.Code] = HttpStatusCode.BadGateway,

        // Outbound webhook deliveries (spec section 8).
        [WebhookErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [WebhookErrors.NotFound.Code] = HttpStatusCode.NotFound,

        // Replaying something that is not dead-lettered is a state conflict: the request is
        // well formed and the fix is to pick a different delivery.
        [WebhookErrors.NotReplayable.Code] = HttpStatusCode.Conflict,

        // Reporting (spec section 12.7).
        [ReportingErrors.RangeInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ReportingErrors.RollupIncomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [ReportingErrors.VenueNotFound.Code] = HttpStatusCode.NotFound,

        // Reconciliation findings (spec section 12.7).
        [ReconciliationErrors.Incomplete.Code] = HttpStatusCode.UnprocessableEntity,
        [ReconciliationErrors.KindInvalid.Code] = HttpStatusCode.UnprocessableEntity,
        [ReconciliationErrors.NotFound.Code] = HttpStatusCode.NotFound,
    };

    /// <summary>Every error code that has an explicit mapping.</summary>
    public static IReadOnlyCollection<string> MappedCodes => Mappings.Keys;

    /// <summary>
    /// Maps an error to its HTTP status code.
    /// </summary>
    /// <param name="error">The domain error.</param>
    /// <returns>
    /// The mapped status, or <see cref="HttpStatusCode.InternalServerError"/> for an unmapped
    /// code. An unmapped code is a bug in this catalog, not a client error, so it must not be
    /// reported as a 4xx that makes the caller think they did something wrong.
    /// </returns>
    public static HttpStatusCode ToStatusCode(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);

        return Mappings.TryGetValue(error.Code, out var status)
            ? status
            : HttpStatusCode.InternalServerError;
    }

    /// <summary>Whether a code has an explicit mapping.</summary>
    /// <param name="code">The error code.</param>
    /// <returns>True when mapped.</returns>
    public static bool IsMapped(string code) => Mappings.ContainsKey(code);
}
