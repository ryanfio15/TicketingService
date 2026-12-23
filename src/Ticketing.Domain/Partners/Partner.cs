using Ticketing.Domain.Channels;
using Ticketing.Domain.Common;

namespace Ticketing.Domain.Partners;

/// <summary>Where a partner is in the onboarding sequence (spec section 12.6).</summary>
public enum PartnerStatus
{
    /// <summary>Being set up. Its channel cannot sell yet.</summary>
    Onboarding = 1,

    /// <summary>Live and selling.</summary>
    Active = 2,

    /// <summary>Stopped. Admissions already sold stay valid.</summary>
    Suspended = 3,
}

/// <summary>
/// An external reseller or online travel agent that sells through its own channel
/// (spec section 12.6).
/// </summary>
/// <remarks>
/// The partner is the commercial record: who they are, what they are owed or owe, and where to
/// notify them. The channel is the selling configuration, and the credentials live at the
/// identity provider. Keeping the three apart matters because they are changed by different
/// people at different times: commercial terms by whoever signed the deal, the channel by an
/// operator, credentials by whoever can reach Keycloak.
/// </remarks>
public sealed class Partner : AggregateRoot
{
    private Partner(
        Guid id,
        Guid organizationId,
        string legalName,
        string contactEmail,
        string? contactPhone,
        ChannelPaymentMode paymentMode,
        decimal ratePercent) : base(id)
    {
        OrganizationId = organizationId;
        LegalName = legalName;
        ContactEmail = contactEmail;
        ContactPhone = contactPhone;
        PaymentMode = paymentMode;
        RatePercent = ratePercent;
        Status = PartnerStatus.Onboarding;
    }

    private Partner()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The name on the contract.</summary>
    public string LegalName { get; private set; } = string.Empty;

    /// <summary>Where statements and incident notices go.</summary>
    public string ContactEmail { get; private set; } = string.Empty;

    /// <summary>Optional telephone contact.</summary>
    public string? ContactPhone { get; private set; }

    /// <summary>Who collects the buyer's money.</summary>
    public ChannelPaymentMode PaymentMode { get; private set; }

    /// <summary>
    /// The commercial rate, as a percentage. Its meaning follows
    /// <see cref="PaymentMode"/>: under <see cref="ChannelPaymentMode.Collected"/> it is the
    /// commission due to the partner on what we collected, and under
    /// <see cref="ChannelPaymentMode.OnAccount"/> it is the partner's net rate — the share of
    /// face value they owe us for what they sold.
    /// </summary>
    /// <remarks>
    /// One field rather than a nullable commission and a nullable net rate, because exactly one
    /// of those is meaningful at a time and two fields make three invalid states representable:
    /// both set, neither set, and the wrong one set for the mode. The reconciliation report
    /// reads the mode to know which direction the money goes (spec section 12.7).
    /// </remarks>
    public decimal RatePercent { get; private set; }

    /// <summary>Where the partner is in the onboarding sequence.</summary>
    public PartnerStatus Status { get; private set; }

    /// <summary>
    /// The identity provider's client id for this partner, or null before credentials are
    /// issued. Never the secret: that exists only at the provider and in the one response that
    /// returned it.
    /// </summary>
    public string? ClientId { get; private set; }

    /// <summary>When credentials were last issued or rotated.</summary>
    public DateTimeOffset? CredentialsIssuedAt { get; private set; }

    /// <summary>Where outbound webhooks are delivered, or null if none is registered.</summary>
    public string? WebhookUrl { get; private set; }

    /// <summary>
    /// The subscriber's webhook signing secret, encrypted at rest. Null when no webhook is
    /// registered.
    /// </summary>
    /// <remarks>
    /// Encrypted rather than hashed, and the difference is not a detail. A client secret is only
    /// ever *verified*, so a one-way hash is enough and is strictly safer. A webhook secret has
    /// to be used to compute the <c>X-Signature</c> HMAC on every delivery, so it must be
    /// recoverable. It is wrapped with AES-GCM under the configured master key, exactly as
    /// ADR 0008 wraps the private half of a signing key, so the two have one answer to "where
    /// does the key live" rather than two.
    /// </remarks>
    public byte[]? WebhookSecretCiphertext { get; private set; }

    /// <summary>When the webhook was last registered or its secret rotated.</summary>
    public DateTimeOffset? WebhookRegisteredAt { get; private set; }

    /// <summary>Whether this partner has everything it needs to go live.</summary>
    /// <remarks>
    /// Spec section 12.6 activates last, after credentials and a webhook exist. A webhook is
    /// deliberately *not* required: a partner may legitimately poll instead of subscribing, and
    /// insisting on one would block onboarding for a reseller that does not want it.
    /// </remarks>
    public bool IsReadyToActivate => ClientId is not null;

    /// <summary>Creates a partner, in <see cref="PartnerStatus.Onboarding"/>.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="legalName">The name on the contract. Required, at most 200 characters.</param>
    /// <param name="contactEmail">Where statements go. Required, at most 256 characters.</param>
    /// <param name="contactPhone">Optional telephone contact.</param>
    /// <param name="paymentMode">Who collects the buyer's money.</param>
    /// <param name="ratePercent">Commission or net rate, from 0 to 100.</param>
    /// <returns>The partner, or a validation error.</returns>
    public static Result<Partner> Create(
        Guid organizationId,
        string? legalName,
        string? contactEmail,
        string? contactPhone,
        ChannelPaymentMode paymentMode,
        decimal ratePercent)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<Partner>.Failure(PartnerErrors.OrganizationRequired);
        }

        var trimmedName = legalName?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 200)
        {
            return Result<Partner>.Failure(PartnerErrors.LegalNameRequired);
        }

        var trimmedEmail = contactEmail?.Trim();
        if (string.IsNullOrEmpty(trimmedEmail)
            || trimmedEmail.Length > 256
            || !IsPlausibleEmail(trimmedEmail))
        {
            return Result<Partner>.Failure(PartnerErrors.ContactEmailRequired);
        }

        if (!Enum.IsDefined(paymentMode))
        {
            return Result<Partner>.Failure(PartnerErrors.PaymentModeInvalid);
        }

        if (ratePercent is < 0m or > 100m)
        {
            return Result<Partner>.Failure(PartnerErrors.RateInvalid);
        }

        var trimmedPhone = contactPhone?.Trim();
        if (trimmedPhone is { Length: > 32 })
        {
            return Result<Partner>.Failure(PartnerErrors.ContactPhoneInvalid);
        }

        return Result<Partner>.Success(new Partner(
            NewId(),
            organizationId,
            trimmedName,
            trimmedEmail,
            string.IsNullOrEmpty(trimmedPhone) ? null : trimmedPhone,
            paymentMode,
            ratePercent));
    }

    /// <summary>Edits the commercial record.</summary>
    /// <param name="legalName">The name on the contract.</param>
    /// <param name="contactEmail">Where statements go.</param>
    /// <param name="contactPhone">Optional telephone contact.</param>
    /// <param name="ratePercent">Commission or net rate, from 0 to 100.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// The payment mode is not editable. It decides which direction money flows and is baked into
    /// every statement already produced, so switching it would silently restate history; a
    /// different arrangement is a new partner record.
    /// </remarks>
    public Result Update(
        string? legalName,
        string? contactEmail,
        string? contactPhone,
        decimal ratePercent)
    {
        var trimmedName = legalName?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 200)
        {
            return Result.Failure(PartnerErrors.LegalNameRequired);
        }

        var trimmedEmail = contactEmail?.Trim();
        if (string.IsNullOrEmpty(trimmedEmail)
            || trimmedEmail.Length > 256
            || !IsPlausibleEmail(trimmedEmail))
        {
            return Result.Failure(PartnerErrors.ContactEmailRequired);
        }

        if (ratePercent is < 0m or > 100m)
        {
            return Result.Failure(PartnerErrors.RateInvalid);
        }

        var trimmedPhone = contactPhone?.Trim();
        if (trimmedPhone is { Length: > 32 })
        {
            return Result.Failure(PartnerErrors.ContactPhoneInvalid);
        }

        LegalName = trimmedName;
        ContactEmail = trimmedEmail;
        ContactPhone = string.IsNullOrEmpty(trimmedPhone) ? null : trimmedPhone;
        RatePercent = ratePercent;

        return Result.Success();
    }

    /// <summary>Records that credentials were issued or rotated at the provider.</summary>
    /// <param name="clientId">The provider's client id.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// Called only after the provider has confirmed the change. Recording it first would leave a
    /// partner that looks credentialed with nothing that can authenticate, which is worse than
    /// a failed request: the next step is activation, and that would succeed.
    /// </remarks>
    public Result RecordCredentials(string? clientId, DateTimeOffset now)
    {
        var trimmed = clientId?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 128)
        {
            return Result.Failure(PartnerErrors.ClientIdInvalid);
        }

        ClientId = trimmed;
        CredentialsIssuedAt = now;

        return Result.Success();
    }

    /// <summary>Registers or replaces the webhook endpoint and its signing secret.</summary>
    /// <param name="url">An absolute HTTPS URL.</param>
    /// <param name="secretCiphertext">The signing secret, already encrypted.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result RegisterWebhook(string? url, byte[]? secretCiphertext, DateTimeOffset now)
    {
        var trimmed = url?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 512)
        {
            return Result.Failure(PartnerErrors.WebhookUrlInvalid);
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            return Result.Failure(PartnerErrors.WebhookUrlInvalid);
        }

        // HTTPS only. The payload names orders and admissions, and the signature proves who sent
        // it, not that nobody read it on the way.
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            return Result.Failure(PartnerErrors.WebhookUrlNotHttps);
        }

        if (secretCiphertext is null or { Length: 0 })
        {
            return Result.Failure(PartnerErrors.WebhookSecretRequired);
        }

        WebhookUrl = trimmed;
        WebhookSecretCiphertext = secretCiphertext;
        WebhookRegisteredAt = now;

        return Result.Success();
    }

    /// <summary>Removes the webhook registration.</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result RemoveWebhook()
    {
        WebhookUrl = null;
        WebhookSecretCiphertext = null;
        WebhookRegisteredAt = null;

        return Result.Success();
    }

    /// <summary>Takes the partner live (spec section 12.6, step 6).</summary>
    /// <returns>Success, or <see cref="PartnerErrors.NotReadyToActivate"/>.</returns>
    /// <remarks>
    /// Refused without credentials. An active partner with nothing that can authenticate is a
    /// support call rather than a sale, and the operator who activated it would have no reason
    /// to suspect anything was missing.
    /// </remarks>
    public Result Activate()
    {
        if (!IsReadyToActivate)
        {
            return Result.Failure(PartnerErrors.NotReadyToActivate);
        }

        Status = PartnerStatus.Active;

        return Result.Success();
    }

    /// <summary>Stops the partner. Admissions already sold stay valid.</summary>
    /// <returns>Success. Idempotent.</returns>
    /// <remarks>
    /// Suspending the partner does not suspend its channels here: that is done by the service,
    /// which can reach them. Doing it from inside this aggregate would need it to hold the
    /// channels, and a partner with a thousand slots' worth of configuration loaded to set one
    /// status is the wrong shape.
    /// </remarks>
    public Result Suspend()
    {
        Status = PartnerStatus.Suspended;

        return Result.Success();
    }

    /// <summary>
    /// A deliberately shallow check: it has an at-sign with something either side and no spaces.
    /// </summary>
    /// <remarks>
    /// Validating an address properly is not possible by inspection, and the strict-looking
    /// patterns people reach for reject real addresses. This catches the typo that matters —
    /// a name or a blank where an address belongs — and leaves the rest to the first statement
    /// that bounces.
    /// </remarks>
    private static bool IsPlausibleEmail(string value)
    {
        var at = value.IndexOf('@', StringComparison.Ordinal);

        return at > 0
            && at < value.Length - 1
            && value.IndexOf('@', at + 1) < 0
            && !value.Any(char.IsWhiteSpace);
    }
}

/// <summary>Error codes raised by <see cref="Partner"/>.</summary>
public static class PartnerErrors
{
    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "PARTNER_ORGANIZATION_REQUIRED",
        "A partner must belong to an organization.");

    /// <summary>The legal name was missing, blank, or too long.</summary>
    public static readonly Error LegalNameRequired = new(
        "PARTNER_LEGAL_NAME_REQUIRED",
        "Partner legal name is required and must be at most 200 characters.");

    /// <summary>The contact email was missing, blank, too long, or not an address.</summary>
    public static readonly Error ContactEmailRequired = new(
        "PARTNER_CONTACT_EMAIL_REQUIRED",
        "A partner needs a contact email address.");

    /// <summary>The contact phone was too long.</summary>
    public static readonly Error ContactPhoneInvalid = new(
        "PARTNER_CONTACT_PHONE_INVALID",
        "Partner contact phone must be at most 32 characters.");

    /// <summary>The payment mode was not one of the defined values.</summary>
    public static readonly Error PaymentModeInvalid = new(
        "PARTNER_PAYMENT_MODE_INVALID",
        "Partner payment mode must be Collected or OnAccount.");

    /// <summary>The commission or net rate was outside 0 to 100.</summary>
    public static readonly Error RateInvalid = new(
        "PARTNER_RATE_INVALID",
        "Partner commission or net rate must be between 0 and 100 percent.");

    /// <summary>The provider returned a client id that cannot be stored.</summary>
    public static readonly Error ClientIdInvalid = new(
        "PARTNER_CLIENT_ID_INVALID",
        "The identity provider returned an unusable client id.");

    /// <summary>The webhook URL was missing, too long, or not a URL.</summary>
    public static readonly Error WebhookUrlInvalid = new(
        "PARTNER_WEBHOOK_URL_INVALID",
        "A webhook URL must be an absolute URL of at most 512 characters.");

    /// <summary>The webhook URL was not HTTPS.</summary>
    public static readonly Error WebhookUrlNotHttps = new(
        "PARTNER_WEBHOOK_URL_NOT_HTTPS",
        "A webhook URL must use HTTPS.");

    /// <summary>No webhook signing secret was supplied.</summary>
    public static readonly Error WebhookSecretRequired = new(
        "PARTNER_WEBHOOK_SECRET_REQUIRED",
        "A webhook registration needs a signing secret.");

    /// <summary>Activation was refused because credentials have not been issued.</summary>
    public static readonly Error NotReadyToActivate = new(
        "PARTNER_NOT_READY_TO_ACTIVATE",
        "A partner needs credentials before it can be activated.");

    /// <summary>No partner with that id exists in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "PARTNER_NOT_FOUND",
        "No partner with that id exists.");

    /// <summary>No webhook is registered for this partner.</summary>
    public static readonly Error WebhookNotRegistered = new(
        "PARTNER_WEBHOOK_NOT_REGISTERED",
        "This partner has no webhook registered.");

    /// <summary>The identity provider refused or could not be reached.</summary>
    public static readonly Error CredentialProvisioningFailed = new(
        "PARTNER_CREDENTIAL_PROVISIONING_FAILED",
        "The identity provider could not issue credentials. Nothing was changed.");
}
