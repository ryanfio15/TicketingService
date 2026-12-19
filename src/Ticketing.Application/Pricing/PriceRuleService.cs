using Ticketing.Application.Abstractions;
using Ticketing.Application.Auditing;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Common;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Pricing;

namespace Ticketing.Application.Pricing;

/// <summary>
/// Pricing rule administration (spec section 4, <c>/products/{id}/price-rules</c>).
/// </summary>
/// <param name="rules">Pricing rule persistence.</param>
/// <param name="products">Product persistence, to confirm the product exists.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <remarks>
/// Every change here is audited. A pricing rule decides what buyers are charged, so "who changed
/// the discount, and when" is a question that gets asked — and unlike inventory, the answer cannot
/// be reconstructed from the data, because a deleted rule leaves nothing behind.
/// </remarks>
public sealed class PriceRuleService(
    IPriceRuleRepository rules,
    IProductRepository products,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ITenantContext tenantContext)
{
    /// <summary>Creates a rule on a product.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="request">The rule's configuration.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created rule, or a validation or not-found error.</returns>
    public async Task<Result<PriceRuleResponse>> CreateAsync(
        Guid productId,
        CreatePriceRuleRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var product = await products.GetAsync(productId, cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            return Result<PriceRuleResponse>.Failure(ProductErrors.NotFound);
        }

        if (product.Status == ProductStatus.Archived)
        {
            return Result<PriceRuleResponse>.Failure(ProductErrors.ArchivedIsReadOnly);
        }

        var rule = PriceRule.Create(
            tenantContext.OrganizationId,
            productId,
            request.Label,
            request.Stage,
            request.Kind,
            request.Value,
            request.Currency,
            request.Priority,
            request.IsStackable);

        if (rule.IsFailure)
        {
            return Result<PriceRuleResponse>.Failure(rule.Error);
        }

        var restricted = rule.Value.Restrict(
            request.ValidFrom,
            request.ValidUntil,
            request.SlotStartsFrom,
            request.SlotStartsBefore,
            request.ChannelId,
            request.TicketTypeId,
            request.MinimumQuantity,
            request.PromoCode);

        if (restricted.IsFailure)
        {
            return Result<PriceRuleResponse>.Failure(restricted.Error);
        }

        rules.Add(rule.Value);

        auditLog.Record(
            nameof(PriceRule),
            rule.Value.Id.ToString(),
            "PriceRuleCreated",
            after: Snapshot(rule.Value));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<PriceRuleResponse>.Success(ToResponse(rule.Value));
    }

    /// <summary>Lists a product's rules.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Every rule on the product, active or not.</returns>
    /// <remarks>
    /// Inactive rules are included: an administrator needs to see what is switched off, not just
    /// what is on, or a deactivated discount looks like one that was never configured.
    /// </remarks>
    public async Task<Result<IReadOnlyList<PriceRuleResponse>>> ListAsync(
        Guid productId,
        CancellationToken cancellationToken)
    {
        if (await products.GetAsync(productId, cancellationToken).ConfigureAwait(false) is null)
        {
            return Result<IReadOnlyList<PriceRuleResponse>>.Failure(ProductErrors.NotFound);
        }

        var stored = await rules.ListAsync(productId, cancellationToken).ConfigureAwait(false);

        return Result<IReadOnlyList<PriceRuleResponse>>.Success(
            [.. stored.Select(ToResponse)]);
    }

    /// <summary>Changes what a rule does.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The rule id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated rule, or a validation, concurrency or not-found error.</returns>
    public async Task<Result<PriceRuleResponse>> UpdateAsync(
        Guid productId,
        Guid id,
        UpdatePriceRuleRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var rule = await rules.GetAsync(productId, id, cancellationToken).ConfigureAwait(false);
        if (rule is null)
        {
            return Result<PriceRuleResponse>.Failure(PricingErrors.RuleNotFound);
        }

        if (!rule.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<PriceRuleResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        var before = Snapshot(rule);

        var updated = rule.Update(
            request.Label,
            request.Value,
            request.Priority,
            request.IsStackable);

        if (updated.IsFailure)
        {
            return Result<PriceRuleResponse>.Failure(updated.Error);
        }

        var toggled = request.IsActive ? rule.Activate() : rule.Deactivate();
        if (toggled.IsFailure)
        {
            return Result<PriceRuleResponse>.Failure(toggled.Error);
        }

        auditLog.Record(nameof(PriceRule), id.ToString(), "PriceRuleUpdated", before, Snapshot(rule));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<PriceRuleResponse>.Success(ToResponse(rule));
    }

    /// <summary>Deletes a rule.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The rule id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Success, or a not-found error.</returns>
    /// <remarks>
    /// A hard delete. A rule is configuration, not a record of something that happened, and prices
    /// are frozen onto <c>OrderLine</c> at checkout (invariant 4), so removing one cannot change
    /// what any buyer was charged. The audit row keeps the before-snapshot so what it used to do
    /// is still answerable.
    /// </remarks>
    public async Task<Result> DeleteAsync(
        Guid productId,
        Guid id,
        CancellationToken cancellationToken)
    {
        var rule = await rules.GetAsync(productId, id, cancellationToken).ConfigureAwait(false);
        if (rule is null)
        {
            return Result.Failure(PricingErrors.RuleNotFound);
        }

        rules.Remove(rule);

        auditLog.Record(nameof(PriceRule), id.ToString(), "PriceRuleDeleted", Snapshot(rule));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    private static PriceRuleResponse ToResponse(PriceRule rule) => new(
        rule.Id,
        rule.ProductId,
        rule.Label,
        rule.Stage,
        rule.Kind,
        rule.Value,
        rule.CurrencyCode,
        rule.Priority,
        rule.IsStackable,
        rule.IsActive,
        rule.ValidFrom,
        rule.ValidUntil,
        rule.SlotStartsFrom,
        rule.SlotStartsBefore,
        rule.ChannelId,
        rule.TicketTypeId,
        rule.MinimumQuantity,
        rule.PromoCode,
        ETag.Format(rule.RowVersion));

    private static string Snapshot(PriceRule rule) =>
        $$"""
        {"label":{{Json(rule.Label)}},"stage":"{{rule.Stage}}","kind":"{{rule.Kind}}","value":{{rule.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"priority":{{rule.Priority}},"isStackable":{{(rule.IsStackable ? "true" : "false")}},"isActive":{{(rule.IsActive ? "true" : "false")}}}
        """;

    private static string Json(string value) =>
        System.Text.Json.JsonSerializer.Serialize(value);
}
