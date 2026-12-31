using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Common;
using Ticketing.Application.Sharding;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Pricing;

namespace Ticketing.Application.Pricing;

/// <summary>
/// Prices a basket without holding inventory (spec section 7, <c>POST /quotes</c>).
/// </summary>
/// <param name="engine">The pure pricing pipeline.</param>
/// <param name="rules">Pricing rule persistence.</param>
/// <param name="slots">Slot persistence, for the start times date rules compare against.</param>
/// <param name="products">Product persistence, for the rule set and publish state.</param>
/// <param name="ticketTypes">Ticket type persistence, for base prices.</param>
/// <param name="venues">Venue persistence, for the tax jurisdiction.</param>
/// <param name="tax">Stage 7 (ADR 0005).</param>
/// <param name="promoCodes">Promo-code use counts, read advisorily at quote time.</param>
/// <param name="router">Says whether an event is on the current shard.</param>
/// <param name="shards">Prices the events that are not.</param>
/// <param name="tenantContext">The organization and channel the caller acts for.</param>
/// <param name="timeProvider">The clock the quote is stamped with.</param>
/// <remarks>
/// <para>
/// This service gathers the facts; the engine does the arithmetic. The split is what keeps
/// pricing deterministic: everything that varies — the clock, the database, an external tax call
/// — is resolved here into a <see cref="PricingContext"/>, and the engine is then a pure function
/// of that value.
/// </para>
/// <para>
/// <c>POST /quotes</c> deliberately takes no inventory. A buyer browsing prices must not be able
/// to withhold units from everyone else, so a quote can be refused at checkout if the slot sold
/// out in between — which is also why the response says a quote is not a promise.
/// </para>
/// </remarks>
public sealed class QuoteService(
    IPricingEngine engine,
    IPriceRuleRepository rules,
    ISlotRepository slots,
    IProductRepository products,
    ITicketTypeRepository ticketTypes,
    IVenueRepository venues,
    ITaxCalculator tax,
    IPromoCodeStore promoCodes,
    IShardRouter router,
    IShardRunner shards,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Prices a basket.</summary>
    /// <param name="request">The basket and any promo code.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The itemised quote, or a validation, conflict or not-found error.</returns>
    public async Task<Result<QuoteResponse>> QuoteAsync(
        QuoteRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Lines is null || request.Lines.Count == 0)
        {
            return Result<QuoteResponse>.Failure(PricingErrors.BasketEmpty);
        }

        var events = await SplitByEventAsync(request.Lines, cancellationToken).ConfigureAwait(false);

        if (events is [{ IsHere: true }])
        {
            return await QuoteOneEventAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // Each event has its own rules, promo codes and tax, so each is priced by itself, where it is.
        var quotes = new List<QuoteResponse>(events.Count);

        foreach (var (isHere, lines) in events)
        {
            var part = request with { Lines = lines };

            var quote = isHere
                ? await QuoteOneEventAsync(part, cancellationToken).ConfigureAwait(false)
                : await shards
                    .RunNearAsync<QuoteService, Result<QuoteResponse>>(
                        lines[0].SlotId,
                        (there, token) => there.QuoteAsync(part, token),
                        cancellationToken)
                    .ConfigureAwait(false);

            if (quote.IsFailure)
            {
                return quote;
            }

            quotes.Add(quote.Value);
        }

        return Combine(request.Lines, quotes);
    }

    private async Task<List<(bool IsHere, IReadOnlyList<QuoteLineRequest> Lines)>> SplitByEventAsync(
        IReadOnlyList<QuoteLineRequest> lines,
        CancellationToken cancellationToken)
    {
        var events = new List<(bool IsHere, IReadOnlyList<QuoteLineRequest> Lines)>();

        foreach (var slice in lines.GroupBy(line => RoutedId.SliceOf(line.SlotId)))
        {
            var inSlice = slice.ToList();

            if (!await router.IsHereAsync(inSlice[0].SlotId, cancellationToken).ConfigureAwait(false))
            {
                events.Add((false, inSlice));

                continue;
            }

            if (inSlice.TrueForAll(line => line.SlotId == inSlice[0].SlotId))
            {
                events.Add((true, inSlice));

                continue;
            }

            // Everything created before slices existed shares one, so a slice can hold many events.
            var products = new Dictionary<Guid, Guid>();

            foreach (var slotId in inSlice.Select(line => line.SlotId).Distinct())
            {
                var slot = await slots.GetAsync(slotId, cancellationToken).ConfigureAwait(false);

                // A slot that does not exist is reported when its line is priced.
                products[slotId] = slot?.ProductId ?? Guid.Empty;
            }

            events.AddRange(inSlice
                .GroupBy(line => products[line.SlotId])
                .Select(product => (true, (IReadOnlyList<QuoteLineRequest>)[.. product])));
        }

        return events;
    }

    private Result<QuoteResponse> Combine(
        IReadOnlyList<QuoteLineRequest> requested,
        List<QuoteResponse> quotes)
    {
        var code = quotes[0].Total.Currency;

        if (quotes.Exists(quote => quote.Total.Currency != code))
        {
            return Result<QuoteResponse>.Failure(PricingErrors.CurrencyMismatch);
        }

        var positions = requested
            .Select((line, position) => (Key: (line.SlotId, line.TicketTypeId), position))
            .DistinctBy(line => line.Key)
            .ToDictionary(line => line.Key, line => line.position);

        var total = quotes.Sum(quote => quote.Total.ToMoney().Value.Amount);

        return Result<QuoteResponse>.Success(new QuoteResponse(
            [.. quotes
                .SelectMany(quote => quote.Lines)
                .OrderBy(line => positions[(line.SlotId, line.TicketTypeId)])],
            MoneyDto.From(Money.Of(total, Currency.FromCode(code).Value)),

            // One estimated event is enough for finance to look at the order.
            quotes.Exists(quote => quote.TaxSource == TaxSource.ConfiguredRateFallback)
                ? TaxSource.ConfiguredRateFallback
                : quotes.Select(quote => quote.TaxSource).FirstOrDefault(source => source is not null),
            timeProvider.GetUtcNow()));
    }

    private async Task<Result<QuoteResponse>> QuoteOneEventAsync(
        QuoteRequest request,
        CancellationToken cancellationToken)
    {
        var gathered = await GatherAsync(request, cancellationToken).ConfigureAwait(false);
        if (gathered.IsFailure)
        {
            return Result<QuoteResponse>.Failure(gathered.Error);
        }

        var (entries, productId, jurisdiction, currency) = gathered.Value;

        var context = new PricingContext(
            entries,
            currency,
            timeProvider.GetUtcNow(),
            // From the token, never the request, so a client cannot quote at a partner's net rate.
            tenantContext.ChannelId,
            request.PromoCode,
            request.CustomerReference);

        var configured = await rules.ListActiveAsync(productId, cancellationToken).ConfigureAwait(false);

        // An exhausted code must not appear to apply. The count is advisory -- it can go stale
        // between here and checkout, where the conditional consume is the authority -- but
        // showing a buyer a discount that checkout will then refuse is worse than not showing it.
        var applicable = new List<IPriceRule>(configured.Count);

        foreach (var rule in configured)
        {
            if (rule.PromoCode is not null && (rule.TotalUseLimit is not null || rule.PerCustomerLimit is not null))
            {
                var customerUses = await promoCodes
                    .CountCustomerUsesAsync(rule.Id, request.CustomerReference, cancellationToken)
                    .ConfigureAwait(false);

                if (!rule.HasUsesRemaining(customerUses))
                {
                    continue;
                }
            }

            applicable.Add(rule.ToPriceRule());
        }

        var quote = engine.Calculate(context, applicable);

        if (quote.IsFailure)
        {
            return Result<QuoteResponse>.Failure(quote.Error);
        }

        var taxed = await ApplyTaxAsync(context, quote.Value, jurisdiction, cancellationToken)
            .ConfigureAwait(false);

        return Result<QuoteResponse>.Success(ToResponse(taxed.Quote, taxed.Source, context.AsOf));
    }

    /// <summary>
    /// Runs stage 7, which the engine deliberately leaves out because it may be a network call.
    /// </summary>
    /// <remarks>
    /// The tax source is carried out with the quote. ADR 0005 requires it: whichever outage policy
    /// is eventually chosen, an order priced from a fallback has to be findable afterwards, and
    /// nothing downstream can tell the difference without being told.
    /// </remarks>
    private async Task<(PriceQuote Quote, TaxSource? Source)> ApplyTaxAsync(
        PricingContext context,
        PriceQuote quote,
        string? jurisdiction,
        CancellationToken cancellationToken)
    {
        var taxed = new List<LineItem>(quote.Lines.Count);
        TaxSource? source = null;

        foreach (var line in quote.Lines)
        {
            var taxLine = await tax
                .CalculateAsync(context, line, jurisdiction, cancellationToken)
                .ConfigureAwait(false);

            if (taxLine is null)
            {
                // No jurisdiction, or a zero rate. Untaxed is a real answer, not a failure.
                taxed.Add(line);

                continue;
            }

            source = taxLine.Source;

            taxed.Add(line.With(new PriceComponent(
                PricingStage.Tax,
                taxLine.Label,
                Money.Of(context.Currency.Round(taxLine.Amount), context.Currency))));
        }

        return (PriceQuote.From(taxed, quote.Currency), source);
    }

    /// <summary>
    /// Loads everything the basket refers to and turns it into priceable entries.
    /// </summary>
    /// <remarks>
    /// Every line must belong to the same product. Pricing rules are configured per product, so a
    /// basket spanning two products has no single rule set, and quietly applying one product's
    /// rules to another's tickets would be worse than refusing.
    /// </remarks>
    private async Task<Result<(List<BasketEntry> Entries, Guid ProductId, string? Jurisdiction, Currency Currency)>>
        GatherAsync(QuoteRequest request, CancellationToken cancellationToken)
    {
        var entries = new List<BasketEntry>(request.Lines.Count);
        Guid? productId = null;
        Currency? currency = null;

        foreach (var line in request.Lines)
        {
            var slot = await slots.GetAsync(line.SlotId, cancellationToken).ConfigureAwait(false);
            if (slot is null)
            {
                return Failure(SlotErrors.NotFound);
            }

            if (productId is { } existing && existing != slot.ProductId)
            {
                return Failure(PricingErrors.CurrencyMismatch);
            }

            productId = slot.ProductId;

            var ticketType = await ticketTypes
                .GetAsync(slot.ProductId, line.TicketTypeId, cancellationToken)
                .ConfigureAwait(false);

            if (ticketType is null || !ticketType.IsActive)
            {
                return Failure(TicketTypeErrors.NotFound);
            }

            if (ticketType.BasePrice is not { } basePrice)
            {
                // The publish gate refuses a product with an unpriced ticket type, so this is
                // reachable only for an unpublished product or one edited since. Either way the
                // honest answer is that it cannot be sold, not a quote of zero.
                return Failure(PricingErrors.TicketTypeUnpriced);
            }

            currency ??= basePrice.Currency;

            entries.Add(new BasketEntry(
                line.SlotId,
                line.TicketTypeId,
                line.Quantity,
                basePrice,
                slot.StartsAt));
        }

        var product = await products
            .GetAsync(productId!.Value, cancellationToken)
            .ConfigureAwait(false);

        if (product is null)
        {
            return Failure(ProductErrors.NotFound);
        }

        var venue = await venues.GetAsync(product.VenueId, cancellationToken).ConfigureAwait(false);

        return Result<(List<BasketEntry>, Guid, string?, Currency)>.Success(
            (entries, productId.Value, venue?.TaxJurisdiction, currency!.Value));
    }

    private static Result<(List<BasketEntry>, Guid, string?, Currency)> Failure(Error error) =>
        Result<(List<BasketEntry>, Guid, string?, Currency)>.Failure(error);

    private static QuoteResponse ToResponse(
        PriceQuote quote,
        TaxSource? taxSource,
        DateTimeOffset quotedAt) =>
        new(
            [.. quote.Lines.Select(line => new QuoteLineResponse(
                line.SlotId,
                line.TicketTypeId,
                line.Quantity,
                MoneyDto.From(line.UnitPrice),
                MoneyDto.From(line.Total),
                [.. line.Components.Select(component => new PriceComponentResponse(
                    component.Stage,
                    component.Label,
                    MoneyDto.From(component.Amount)))]))],
            MoneyDto.From(quote.Total),
            taxSource,
            quotedAt);
}
