using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Admin;
using Ticketing.Application.Auditing;
using Ticketing.Application.Catalog;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Channels;
using Ticketing.Application.Idempotency;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Orders;
using Ticketing.Application.Partners;
using Ticketing.Application.Payments;
using Ticketing.Application.Pricing;
using Ticketing.Application.Reconciliation;
using Ticketing.Application.Reporting;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Application.Webhooks;
using Ticketing.Domain.Pricing;
using Ticketing.Infrastructure.Admin;
using Ticketing.Infrastructure.Auditing;
using Ticketing.Infrastructure.Catalog;
using Ticketing.Infrastructure.Channels;
using Ticketing.Infrastructure.Idempotency;
using Ticketing.Infrastructure.Inventory;
using Ticketing.Infrastructure.Messaging;
using Ticketing.Infrastructure.Orders;
using Ticketing.Infrastructure.Partners;
using Ticketing.Infrastructure.Payments;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Persistence.Seeding;
using Ticketing.Infrastructure.Pricing;
using Ticketing.Infrastructure.RateLimiting;
using Ticketing.Infrastructure.Reconciliation;
using Ticketing.Infrastructure.Reporting;
using Ticketing.Infrastructure.Security;
using Ticketing.Infrastructure.Sharding;
using Ticketing.Infrastructure.Tickets;
using Ticketing.Infrastructure.Webhooks;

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
        services.AddSingleton<ShardCatalog>();
        services.AddDbContext<TicketingDbContext>((serviceProvider, options) =>
        {
            var shards = serviceProvider.GetRequiredService<ShardCatalog>();

            TicketingDbOptions.Configure(options, shards.Control.ConnectionString);

            if (shards.IsSharded)
            {
                var session = serviceProvider.GetRequiredService<ShardSession>();

                options.AddInterceptors(
                    new ShardConnectionInterceptor(session),
                    new SliceGuardInterceptor(session));
            }
        });

        // Sharding (docs/design/phase2-scale-out.md section 4). Each request or job pass works on one
        // database at a time, chosen by the ids it is given.
        services.AddSingleton<ShardDirectory>();
        services.AddSingleton<ShardScopes>();
        services.AddSingleton<ConnectionWarmer>();
        services.AddScoped<ShardSession>();
        services.AddScoped<IShardRouter, ShardRouter>();
        services.AddScoped<ShardFanOut>();
        services.AddScoped<IShardRunner, ShardRunner>();
        services.AddScoped<IShardTaskRepository, ShardTaskRepository>();
        services.AddScoped<ShardTaskHandler>();
        services.AddScoped<ShardTaskSender>();
        services.AddScoped<ShardTaskContinuation>();
        services.AddScoped<SharedDataCopier>();

        // CLAUDE.md forbids DateTime.UtcNow anywhere; everything that needs the clock injects
        // TimeProvider, and tests substitute FakeTimeProvider. Registered here because this is
        // the composition root both the API and the worker call.
        services.TryAddSingleton(TimeProvider.System);

        // Business metrics (spec section 13). Registered here rather than in either host's
        // telemetry wiring because both hosts record them: the API when a hold is placed or a
        // ticket scanned, the worker when a delivery is attempted. Where the numbers are
        // *exported* is each host's own decision.
        services.AddMetrics();
        services.TryAddSingleton<TicketingMetrics>();

        // SeedOptions is bound by the composition root, not here: binding needs
        // Microsoft.Extensions.Options.ConfigurationExtensions, which the Web SDK provides to
        // the API but which this class library does not reference. See AddTicketingSeeding.
        services.AddScoped<DbSeeder>();

        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IAuditLog, EfAuditLog>();
        services.AddScoped<IAuditQuery, EfAuditQuery>();
        services.AddScoped<IVenueRepository, VenueRepository>();
        services.AddScoped<IChannelRepository, ChannelRepository>();
        services.AddScoped<IPartnerRepository, PartnerRepository>();
        services.AddScoped<IWebhookDeliveryRepository, WebhookDeliveryRepository>();
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IProductReadinessReader, ProductReadinessReader>();
        services.AddScoped<ITicketTypeRepository, TicketTypeRepository>();
        services.AddScoped<ISlotRepository, SlotRepository>();
        services.AddScoped<IAppUserRepository, AppUserRepository>();
        services.AddMemoryCache();
        services.AddScoped<EfUserStatusReader>();
        services.AddScoped<IUserStatusReader, CachedUserStatusReader>();
        services.AddScoped<IIdempotencyStore, EfIdempotencyStore>();

        // Hot paths: hand-written SQL on their own connections, bypassing the DbContext
        // (CLAUDE.md invariant 1, spec section 6).
        services.AddScoped<ISqlConnectionFactory, SqlConnectionFactory>();
        services.AddScoped<IInventoryRepository, InventoryRepository>();
        services.AddScoped<IInventoryPoolRepository, InventoryPoolRepository>();

        // One worker instance per job and shard at a time (spec section 13). Scoped, because the lock
        // is taken in the database of the shard the pass is for.
        services.AddScoped<IJobLock, SqlJobLock>();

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

            // Nor may it be the reason a request is slow. By default a command sent while Redis
            // is down waits out the five-second timeout before failing; both users of this
            // connection have a fallback, so they are better told at once.
            config.BacklogPolicy = BacklogPolicy.FailFast;

            return new RedisConnection(ConnectionMultiplexer.Connect(config));
        });

        services.AddScoped<IAvailabilityCache, RedisAvailabilityCache>();

        // Rate-limit counters (spec section 5). A singleton because the RateLimiter instances the
        // framework caches outlive any one request, so a scoped store would be captured and stop
        // working once the first request's scope was disposed.
        //
        // Redis when it is configured, so one client's limit holds across every instance; the
        // in-process store otherwise, which is honest about being per-instance rather than
        // silently allowing several times the configured rate.
        services.AddSingleton<IRateLimitStore>(serviceProvider =>
        {
            var connection = serviceProvider.GetRequiredService<RedisConnection>();

            return connection.Multiplexer is null
                ? new InProcessRateLimitStore(serviceProvider.GetRequiredService<TimeProvider>())
                : new RedisRateLimitStore(
                    connection,
                    serviceProvider.GetRequiredService<ILogger<RedisRateLimitStore>>());
        });

        // Application services are plain classes called directly by controllers; there is no
        // mediator indirection (CLAUDE.md).
        services.AddScoped<VenueService>();

        // Channels (spec section 8). The guard is the port the selling paths in Orders use to
        // ask this module whether a sale is allowed.
        services.AddScoped<ChannelService>();
        services.AddScoped<IChannelGuard, ChannelGuard>();

        // Partner onboarding (spec section 12.6). The credential provisioner is selected by
        // configuration in the composition root, because which one is right depends on whether a
        // real identity provider is reachable -- see AddPartnerCredentialProvisioning.
        services.AddScoped<PartnerService>();
        services.AddSingleton<ISecretProtector, AesGcmSecretProtector>();

        // Outbound webhooks (spec section 8). Fan-out and dispatch are separate passes so one
        // slow subscriber cannot delay another's events; both are the worker's.
        services.AddScoped<WebhookFanOutService>();
        services.AddScoped<WebhookDispatchService>();
        services.AddScoped<WebhookAdminService>();

        // Reporting (spec section 12.7). Reports read daily rollups rather than the order tables,
        // so no report competes with checkout for the same pages.
        services.AddScoped<IReportingRepository, ReportingRepository>();
        services.AddScoped<ReportingDatabase>();
        services.AddScoped<IReportingStatus>(provider => provider.GetRequiredService<ReportingDatabase>());
        services.AddScoped<ReportingCopier>();

        // Moving events between shards (ADR 0024).
        services.AddOptions<SliceMoverOptions>()
            .Configure<IConfiguration>((mover, config) =>
                config.GetSection(SliceMoverOptions.SectionName).Bind(mover))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddScoped<SliceMover>();

        // Shards that come and go while the system runs (ADR 0025).
        services.AddOptions<ShardPoolOptions>()
            .Configure<IConfiguration>((pool, config) =>
                config.GetSection(ShardPoolOptions.SectionName).Bind(pool))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddHostedService<ShardListRefresher>();
        services.AddOptions<KubernetesOptions>().Configure<IConfiguration>((kubernetes, config) =>
            config.GetSection(KubernetesOptions.SectionName).Bind(kubernetes));
        services.AddSingleton<SharedSqlServer>();
        services.AddHttpClient<KubernetesSqlServers>().ConfigurePrimaryHttpMessageHandler(provider =>
        {
            // The cluster signs its own certificate, and gives every pod what is needed to check it.
            var authority = Path.Combine(
                provider.GetRequiredService<IOptions<KubernetesOptions>>().Value.ServiceAccount, "ca.crt");

            return new SocketsHttpHandler
            {
                SslOptions =
                {
                    CertificateChainPolicy = new X509ChainPolicy
                    {
                        TrustMode = X509ChainTrustMode.CustomRootTrust,
                        RevocationMode = X509RevocationMode.NoCheck,
                        CustomTrustStore = { X509CertificateLoader.LoadCertificateFromFile(authority) },
                    },
                },
            };
        });
        services.AddTransient<IShardServers>(provider =>
            string.IsNullOrWhiteSpace(provider.GetRequiredService<IOptions<KubernetesOptions>>().Value.Manifests)
                ? provider.GetRequiredService<SharedSqlServer>()
                : provider.GetRequiredService<KubernetesSqlServers>());
        services.AddScoped<ShardLifecycle>();

        // Only to report how busy each shard is; a person decides what to do about it (ADR 0028).
        services.AddOptions<ShardLoadOptions>()
            .Configure<IConfiguration>((load, config) =>
                config.GetSection(ShardLoadOptions.SectionName).Bind(load))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<ShardLoadReader>();
        services.AddScoped<ReportService>();

        // Daily reconciliation (spec section 12.7), including the stuck-refund sweep M5 deferred.
        services.AddScoped<IReconciliationRepository, ReconciliationRepository>();
        services.AddScoped<ReconciliationService>();
        services.AddScoped<ReconciliationReadService>();

        // A partner's endpoint is somebody else's server: a short timeout and a circuit breaker
        // keep one unresponsive subscriber from occupying the dispatch loop (spec section 13).
        // Retries are the delivery row's job, not the handler's -- the row is what survives a
        // restart and what an admin can see and replay.
        services
            .AddHttpClient(
                HttpWebhookSender.HttpClientName,
                // Longer than an attempt, so the handler's timeout is the one that fires and its
                // circuit breaker counts it.
                client => client.Timeout = TimeSpan.FromSeconds(30))
            .AddStandardResilienceHandler(resilience =>
            {
                // The handler does not retry. Retrying here would burn attempts inside one
                // dispatch pass, against a subscriber that is probably down for longer than the
                // pass lasts, and none of it would be visible: the delivery row is what survives
                // a restart, backs off over 24 hours, and an admin can see and replay. Expressed
                // as a predicate because MaxRetryAttempts must be at least 1.
                resilience.Retry.ShouldHandle = _ => ValueTask.FromResult(false);
                resilience.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
                resilience.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(30);
                resilience.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
                resilience.CircuitBreaker.MinimumThroughput = 10;
                resilience.CircuitBreaker.FailureRatio = 0.5;
                resilience.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(30);
            })

            // A circuit breaker for each partner's server. A shared one would let a single broken
            // endpoint stop deliveries to everybody.
            .SelectPipelineByAuthority();

        // Selected by configuration, as the payment gateway is, and for the same reason: the
        // retry, backoff and dead-letter rules cannot be exercised against a real endpoint
        // without a web server in the test or a sleep long enough to cross a backoff window.
        //
        // Unlike payments, the *default* here is the real sender. A host that silently fell back
        // to the fake would accept every delivery, mark it delivered, and send nothing — a
        // failure with no symptom until a partner asked why they had never heard from us.
        services.AddScoped<IWebhookSender>(serviceProvider =>
        {
            var sender = serviceProvider.GetRequiredService<IConfiguration>()["Webhooks:Sender"];

            return string.Equals(sender, "fake", StringComparison.OrdinalIgnoreCase)
                ? new FakeWebhookSender()
                : new HttpWebhookSender(
                    serviceProvider
                        .GetRequiredService<IHttpClientFactory>()
                        .CreateClient(HttpWebhookSender.HttpClientName),
                    serviceProvider.GetRequiredService<TimeProvider>());
        });

        // The identity provider, selected by configuration for the same reasons the payment
        // provider is: every automated test and most local development runs without a reachable
        // Keycloak, and a host that cannot start is worse than one on a fake it declared.
        // Enabled is an explicit switch rather than inferred from a present section, because
        // treating missing configuration as "use the fake" is how a production deployment ends up
        // issuing credentials nobody can authenticate with.
        services
            .AddOptions<KeycloakOptions>()
            .Configure<IConfiguration>((keycloak, config) =>
                config.GetSection(KeycloakOptions.SectionName).Bind(keycloak))
            .Validate(
                keycloak => !keycloak.Enabled
                    || (!string.IsNullOrWhiteSpace(keycloak.BaseUrl)
                        && !string.IsNullOrWhiteSpace(keycloak.AdminClientId)
                        && !string.IsNullOrWhiteSpace(keycloak.AdminClientSecret)),
                "Keycloak:Enabled is true but its base URL or administrative credentials are "
                + "missing. Set them with dotnet user-secrets, or set Keycloak:Enabled to false "
                + "to use the in-memory credential provisioner.")
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // Outbound HTTP gets the standard resilience handler per spec section 13: a timeout,
        // retries with jitter, and a circuit breaker. Safe here because every admin call this
        // adapter makes is either a lookup or a create that fails on a duplicate client id.
        services
            .AddHttpClient(
                KeycloakPartnerCredentialProvisioner.HttpClientName,
                (serviceProvider, client) =>
                {
                    var keycloak = serviceProvider
                        .GetRequiredService<IOptions<KeycloakOptions>>().Value;

                    if (!string.IsNullOrWhiteSpace(keycloak.BaseUrl))
                    {
                        client.BaseAddress = new Uri(keycloak.BaseUrl.TrimEnd('/') + "/");
                    }
                })
            .AddStandardResilienceHandler();

        services.AddScoped<IPartnerCredentialProvisioner>(serviceProvider =>
        {
            var keycloak = serviceProvider.GetRequiredService<IOptions<KeycloakOptions>>();

            if (!keycloak.Value.Enabled)
            {
                return new FakePartnerCredentialProvisioner();
            }

            return new KeycloakPartnerCredentialProvisioner(
                serviceProvider
                    .GetRequiredService<IHttpClientFactory>()
                    .CreateClient(KeycloakPartnerCredentialProvisioner.HttpClientName),
                keycloak,
                serviceProvider
                    .GetRequiredService<ILogger<KeycloakPartnerCredentialProvisioner>>());
        });
        services.AddScoped<ProductService>();
        services.AddScoped<TicketTypeService>();
        services.AddScoped<SlotService>();

        // The shopper-facing half of the catalog (ADR 0029). Reads through the same repositories
        // as the three above, so the tenant filter and shard routing are the same ones.
        services.AddScoped<CatalogService>();
        services.AddScoped<AuditService>();
        services.AddScoped<AppUserService>();
        services.AddScoped<InventoryService>();
        services.AddScoped<EventHolds>();

        // Pricing. The engine is a pure function with no state, so a singleton is right.
        services.AddSingleton<IPricingEngine, PricingEngine>();
        services.AddScoped<IPriceRuleRepository, PriceRuleRepository>();
        services.AddScoped<IPromoCodeStore, PromoCodeStore>();
        services.AddScoped<PriceRuleService>();
        services.AddScoped<QuoteService>();
        services.AddScoped<PromoCodeUses>();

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
        services.AddScoped<OutboxDispatchService>();
        services.AddScoped<CartService>();
        services.AddScoped<CheckoutService>();
        services.AddScoped<OrderService>();
        services.AddScoped<PaymentWebhookService>();
        services.AddScoped<OrderReconciler>();
        services.AddScoped<SplitOrderService>();
        services.AddScoped<IRefundRepository, RefundRepository>();
        services.AddScoped<RefundSettlement>();
        services.AddScoped<RefundRecorder>();
        services.AddScoped<RefundPolicy>();
        services.AddScoped<SplitRefundService>();
        services.AddScoped<CancelledEventRefunds>();
        services.AddScoped<RefundService>();
        services.AddScoped<IExchangeRepository, ExchangeRepository>();
        services.AddScoped<ExchangeRecorder>();
        services.AddScoped<ExchangeTarget>();
        services.AddScoped<SplitExchangeService>();
        services.AddScoped<ExchangeService>();
        services.AddScoped<ExchangeReconciler>();

        // Tickets (spec section 10). Issuance runs inside the confirmation transaction, so it is
        // registered alongside the order services rather than behind a consumer.
        services.AddScoped<ITicketRepository, TicketRepository>();
        services.AddScoped<TicketIssuer>();
        services.AddScoped<OrderTickets>();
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

        // Which origins a hosted checkout may send a shopper back to (ADR 0032). Validated at
        // startup, because a misspelled origin otherwise surfaces as every shopper's checkout being
        // refused -- which looks like a bug in checkout rather than a typo in configuration. An
        // empty list is valid and refuses every hosted checkout, which is the safe default.
        services
            .AddOptions<CheckoutOptions>()
            .BindConfiguration(CheckoutOptions.SectionName)
            .Validate(
                checkout => checkout.MalformedOrigins().Count == 0,
                $"{CheckoutOptions.SectionName}:AllowedReturnOrigins contains an entry that is not "
                + "an absolute http or https origin, e.g. https://tickets.example.com.")
            .ValidateOnStart();

        // Resolved as the plain class, not as IOptions<>, because Ticketing.Application carries no
        // packages at all -- the options pattern is configured here, where configuration lives, and
        // the use case is handed the settled value. Validation still happens at startup above.
        services.AddSingleton(provider =>
            provider.GetRequiredService<IOptions<CheckoutOptions>>().Value);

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
}
