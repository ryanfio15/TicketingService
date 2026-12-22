using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Admin;
using Ticketing.Application.Auditing;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Channels;
using Ticketing.Application.Idempotency;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Orders;
using Ticketing.Application.Payments;
using Ticketing.Application.Pricing;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Pricing;
using Ticketing.Infrastructure.Admin;
using Ticketing.Infrastructure.Auditing;
using Ticketing.Infrastructure.Catalog;
using Ticketing.Infrastructure.Channels;
using Ticketing.Infrastructure.Idempotency;
using Ticketing.Infrastructure.Inventory;
using Ticketing.Infrastructure.Messaging;
using Ticketing.Infrastructure.Orders;
using Ticketing.Infrastructure.Payments;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Persistence.Seeding;
using Ticketing.Infrastructure.Pricing;
using Ticketing.Infrastructure.Tickets;

namespace Ticketing.Infrastructure;

/// <summary>
/// Wires the infrastructure implementations of the Application layer's ports. Called from the
/// composition root in the API and the worker, and nowhere else.
/// </summary>
public static class DependencyInjection
{
    /// <summary>Registers persistence and related services.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Application configuration.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // The connection string is resolved from the container when the context is built, not
        // read here. WebApplicationFactory adds its configuration sources during Build(), after
        // this method has run, so a registration-time read silently ignores a test's override
        // and the tests then write to whatever the committed appsettings points at -- which is
        // the developer's own database. Same reasoning as the JWT and health-check options.
        services.AddDbContext<TicketingDbContext>((serviceProvider, options) =>
            options.UseSqlServer(ConnectionString(serviceProvider), sql =>
            {
                // Transient SQL errors are retried around the whole transaction, so a retry
                // never repeats half a unit of work (spec section 13).
                sql.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(10),
                    errorNumbersToAdd: null);

                sql.MigrationsHistoryTable("__EFMigrationsHistory");
            }));

        // CLAUDE.md forbids DateTime.UtcNow anywhere; everything that needs the clock injects
        // TimeProvider, and tests substitute FakeTimeProvider. Registered here because this is
        // the composition root both the API and the worker call.
        services.TryAddSingleton(TimeProvider.System);

        // SeedOptions is bound by the composition root, not here: binding needs
        // Microsoft.Extensions.Options.ConfigurationExtensions, which the Web SDK provides to
        // the API but which this class library does not reference. See AddTicketingSeeding.
        services.AddScoped<DbSeeder>();

        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IAuditLog, EfAuditLog>();
        services.AddScoped<IAuditQuery, EfAuditQuery>();
        services.AddScoped<IVenueRepository, VenueRepository>();
        services.AddScoped<IChannelRepository, ChannelRepository>();
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IProductReadinessReader, ProductReadinessReader>();
        services.AddScoped<ITicketTypeRepository, TicketTypeRepository>();
        services.AddScoped<ISlotRepository, SlotRepository>();
        services.AddScoped<IAppUserRepository, AppUserRepository>();
        services.AddScoped<IUserStatusReader, EfUserStatusReader>();
        services.AddScoped<IIdempotencyStore, EfIdempotencyStore>();

        // Hot paths: hand-written SQL on their own connections, bypassing the DbContext
        // (CLAUDE.md invariant 1, spec section 6).
        services.AddScoped<ISqlConnectionFactory, SqlConnectionFactory>();
        services.AddScoped<IInventoryRepository, InventoryRepository>();
        services.AddScoped<IInventoryPoolRepository, InventoryPoolRepository>();

        // Availability cache. Registered whether or not Redis is configured: the adapter treats a
        // null multiplexer as a permanent cache miss, so a deployment without Redis reads SQL
        // every time rather than failing to start. Spec section 6's 2-second TTL is the default.
        // Read key by key rather than with Bind(), for the same reason SeedOptions is bound in
        // the composition root: Bind lives in Microsoft.Extensions.Options.ConfigurationExtensions,
        // which the Web SDK gives the API but this class library does not reference.
        services.AddOptions<AvailabilityCacheOptions>()
            .Configure<IConfiguration>((cacheOptions, config) =>
            {
                var ttl = config[
                    $"{AvailabilityCacheOptions.SectionName}:{nameof(AvailabilityCacheOptions.TtlMilliseconds)}"];

                if (int.TryParse(ttl, CultureInfo.InvariantCulture, out var milliseconds))
                {
                    cacheOptions.TtlMilliseconds = milliseconds;
                }
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // Registered as a nullable factory rather than a plain AddSingleton<IConnectionMultiplexer>
        // because "Redis is not configured" must be representable. The alternative -- registering
        // nothing -- turns a missing connection string into a DI resolution failure at the first
        // availability read rather than a documented degradation to SQL.
        services.AddSingleton<RedisConnection>(serviceProvider =>
        {
            var redis = serviceProvider.GetRequiredService<IConfiguration>()
                .GetConnectionString("Redis");

            if (string.IsNullOrWhiteSpace(redis))
            {
                return new RedisConnection(null);
            }

            var config = ConfigurationOptions.Parse(redis);

            // The cache must never be the reason a request fails, so a Redis that is down at
            // startup is tolerated and reconnected to in the background rather than aborting.
            config.AbortOnConnectFail = false;

            return new RedisConnection(ConnectionMultiplexer.Connect(config));
        });

        services.AddScoped<IAvailabilityCache, RedisAvailabilityCache>();

        // Application services are plain classes called directly by controllers; there is no
        // mediator indirection (CLAUDE.md).
        services.AddScoped<VenueService>();

        // Channels (spec section 8). The guard is the port the selling paths in Orders use to
        // ask this module whether a sale is allowed.
        services.AddScoped<ChannelService>();
        services.AddScoped<IChannelGuard, ChannelGuard>();
        services.AddScoped<ProductService>();
        services.AddScoped<TicketTypeService>();
        services.AddScoped<SlotService>();
        services.AddScoped<AuditService>();
        services.AddScoped<AppUserService>();
        services.AddScoped<InventoryService>();

        // Pricing. The engine is a pure function with no state, so a singleton is right.
        services.AddSingleton<IPricingEngine, PricingEngine>();
        services.AddScoped<IPriceRuleRepository, PriceRuleRepository>();
        services.AddScoped<IPromoCodeStore, PromoCodeStore>();
        services.AddScoped<PriceRuleService>();
        services.AddScoped<QuoteService>();

        // Slot cancellation (spec section 11). The request-side service is the admin API's; the
        // processor is the worker's, and is registered here because both hosts share this file.
        services.AddScoped<ISlotCancellationRepository, SlotCancellationRepository>();
        services.AddScoped<SlotCancellationService>();
        services.AddScoped<SlotCancellationProcessor>();

        // Orders and payments (spec section 9).
        services.AddScoped<ICartRepository, CartRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<IPaymentRepository, PaymentRepository>();
        services.AddScoped<IInboxRepository, InboxRepository>();
        services.AddScoped<IOutbox, EfOutbox>();
        services.AddScoped<IOutboxReader, EfOutboxReader>();
        services.AddScoped<CartService>();
        services.AddScoped<CheckoutService>();
        services.AddScoped<OrderService>();
        services.AddScoped<PaymentWebhookService>();
        services.AddScoped<OrderReconciler>();
        services.AddScoped<IRefundRepository, RefundRepository>();
        services.AddScoped<RefundService>();
        services.AddScoped<IExchangeRepository, ExchangeRepository>();
        services.AddScoped<ExchangeService>();

        // Tickets (spec section 10). Issuance runs inside the confirmation transaction, so it is
        // registered alongside the order services rather than behind a consumer.
        services.AddScoped<ITicketRepository, TicketRepository>();
        services.AddScoped<TicketIssuer>();
        services.AddScoped<TicketService>();
        services.AddScoped<ITicketSigner, TicketSigner>();
        services.AddScoped<ITicketRedemptionRepository, TicketRedemptionRepository>();
        services.AddScoped<IRedemptionLog, RedemptionLog>();
        services.AddScoped<RedemptionService>();
        services.AddScoped<VoidService>();
        services.AddScoped<ISigningKeyReader, SigningKeyReader>();
        services.AddScoped<ManifestService>();
        services.AddScoped<BatchRedemptionService>();

        services
            .AddOptions<SigningOptions>()
            .Configure<IConfiguration>((signing, config) =>
                signing.MasterKey = config[
                    $"{SigningOptions.SectionName}:{nameof(SigningOptions.MasterKey)}"]
                    ?? string.Empty)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // Publishing is the worker's job only (invariant 5). Registered here because the worker
        // shares these registrations, and a singleton because a RabbitMQ connection is expensive
        // and designed to be long-lived.
        services.AddSingleton<IEventPublisher, RabbitMqEventPublisher>();

        // The payment provider. Selected by configuration so a deployment without Stripe
        // credentials -- every automated test, and local development -- runs on the in-memory
        // adapter rather than failing to start. CLAUDE.md requires the fake for tests: a suite
        // that depends on a third party's sandbox fails for reasons unrelated to the code.
        // Fails at startup, naming the setting, rather than letting the gateway's constructor
        // throw on first resolution -- which showed up as a 500 from POST /carts.
        services
            .AddOptions<PaymentsOptions>()
            .Configure<IConfiguration>((payments, config) =>
            {
                payments.Provider = config[$"{PaymentsOptions.SectionName}:Provider"];
                payments.StripeSecretKey = config[$"{PaymentsOptions.SectionName}:Stripe:SecretKey"];
                payments.StripeWebhookSecret =
                    config[$"{PaymentsOptions.SectionName}:Stripe:WebhookSecret"];
            })
            .Validate(
                payments => payments.MissingSettings().Count == 0,
                "Payments:Provider is stripe but its credentials are missing. Set them with "
                + "dotnet user-secrets, or unset Payments:Provider to use the in-memory fake.")
            .ValidateOnStart();

        services.AddSingleton<IPaymentGateway>(serviceProvider =>
        {
            var provider = serviceProvider.GetRequiredService<IConfiguration>()["Payments:Provider"];

            return string.Equals(provider, "stripe", StringComparison.OrdinalIgnoreCase)
                ? new StripePaymentGateway(
                    serviceProvider.GetRequiredService<IConfiguration>(),
                    serviceProvider.GetRequiredService<TimeProvider>())
                : new FakePaymentGateway();
        });

        // Stage 7 behind a port (ADR 0005). The configured-rate adapter is the only one today;
        // the tax-service adapter joins it rather than replacing it, once a provider is chosen.
        services.AddOptions<TaxOptions>()
            .Configure<IConfiguration>((taxOptions, config) =>
            {
                var section = config.GetSection(TaxOptions.SectionName + ":Rates");
                foreach (var rate in section.GetChildren())
                {
                    if (decimal.TryParse(
                            rate.Value,
                            NumberStyles.Number,
                            CultureInfo.InvariantCulture,
                            out var percentage))
                    {
                        taxOptions.Rates[rate.Key] = percentage;
                    }
                }
            })
            .ValidateOnStart();

        services.AddScoped<ITaxCalculator, ConfiguredRateTaxCalculator>();

        return services;
    }

    private static string ConnectionString(IServiceProvider serviceProvider) =>
        serviceProvider.GetRequiredService<IConfiguration>().GetConnectionString("Ticketing")
        ?? throw new InvalidOperationException("Connection string 'Ticketing' is not configured.");
}
