using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Ticketing.Application.Abstractions;
using Ticketing.Infrastructure.Reporting;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.IntegrationTests.Infrastructure;

/// <summary>
/// Runs the real API in the Testing environment, where a symmetric signing key stands in for
/// Keycloak. Tests mint their own tokens with exactly the roles and scopes a case needs;
/// authorization itself is never disabled (CLAUDE.md).
/// </summary>
public sealed class TicketingApiFactory : WebApplicationFactory<Program>
{
    /// <summary>
    /// Turns off configuration hot-reload for every host this assembly builds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Not a tuning knob — without it the suite exhausts the operating system's inotify instances
    /// and a host fails to start partway through the run. xUnit constructs a test class once per
    /// test method, so each test that owns a factory builds its own host, and
    /// <c>WebApplication.CreateBuilder</c> registers a <c>FileSystemWatcher</c> per JSON
    /// configuration source to watch for edits. Several hundred hosts means over a thousand
    /// watchers, and Linux runners cap inotify instances at 1,280 by default.
    /// </para>
    /// <para>
    /// It failed on CI and not locally because Windows has no equivalent limit, which is worth
    /// remembering: the integration suite's resource use is invisible on the development machine.
    /// </para>
    /// <para>
    /// Set in a static constructor so it lands before the first host is built. Nothing in these
    /// tests edits a settings file mid-run, so reloading was never doing anything for them.
    /// </para>
    /// </remarks>
    static TicketingApiFactory() =>
        Environment.SetEnvironmentVariable("DOTNET_hostBuilder__reloadConfigOnChange", "false");

    /// <summary>
    /// Redis the hosts this factory builds should use. Set once by <see cref="DatabaseFixture"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Static because a host is built per test and none of them can reach the collection fixture,
    /// while every one of them needs the container rather than <c>appsettings.json</c>'s
    /// <c>localhost:6379</c>.
    /// </para>
    /// <para>
    /// This exists because leaving the default in place does not fail, it lies. A developer
    /// running `docker compose up -d` has Redis on 6379, so the suite passed locally while every
    /// API host quietly used the compose container instead of the fixture's; on a runner nothing
    /// listens there, the rate limiter fails open as designed, and the five RateLimitingTests
    /// cases that assert a 429 failed — after every rate-limited request had spent the
    /// five-second Redis backlog timeout, which turned one shard into a 28-minute job. The
    /// environment supplied the value and the tests never noticed, which is the hazard ADR 0007
    /// is about.
    /// </para>
    /// </remarks>
    public static string? RedisConnectionString { get; set; }

    /// <summary>
    /// Shards every host runs with besides its own database. Empty unless the run asked for them:
    /// see <see cref="DatabaseFixture.ShardedRunVariable"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ExtraShards { get; set; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The reporting database of those shards, or null.</summary>
    public static string? ReportingConnectionString { get; set; }

    /// <summary>
    /// What the worker does every few seconds: brings lists and reports up to date. Does nothing without a
    /// reporting database.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    public async Task CopyToReportingAsync(CancellationToken cancellationToken)
    {
        foreach (var shard in Services.GetRequiredService<ShardScopes>().All)
        {
            await using var scope = shard.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ReportingCopier>().CopyAsync(cancellationToken);
        }
    }

    /// <summary>Signing key used only by this factory. Must be at least 256 bits for HS256.</summary>
    public const string SigningKey = "integration-test-signing-key-which-is-long-enough-for-hs256";

    /// <summary>Issuer the API is configured to expect.</summary>
    public const string Issuer = "https://test-issuer.ticketing.local";

    /// <summary>Audience the API is configured to expect.</summary>
    public const string Audience = "ticketing-api";

    /// <summary>Connection strings the health checks point at. Overridden per test.</summary>
    public IDictionary<string, string?> ConfigurationOverrides { get; } =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    /// <summary>
    /// Replaces the request-scoped tenant context, for tests that resolve application services
    /// directly instead of calling an endpoint.
    /// </summary>
    /// <remarks>
    /// Needed because the real <c>HttpContextTenantContext</c> reads the organization from the
    /// token, and a service resolved outside a request has no token, so it fails closed to
    /// <c>Guid.Empty</c> and matches no rows. Setting this exercises the real DI graph, the real
    /// repositories and the real SQL, with only the claim source substituted — which is the point
    /// for the inventory concurrency tests, where the subject under test is the SQL statement
    /// rather than the web layer.
    /// </remarks>
    public TestTenantContext? TenantOverride { get; set; }

    /// <summary>
    /// Replaces the host's clock, for tests that have to cross a time boundary.
    /// </summary>
    /// <remarks>
    /// A dependency substitution rather than a configuration one, so it is on the right side of
    /// ADR 0007's line: <c>FakeTimeProvider</c> answers the same contract <c>TimeProvider.System</c>
    /// does. CLAUDE.md requires it outright — waiting on the real clock for a 24-hour webhook
    /// retry window is not a test anybody would run.
    ///
    /// Only use it where the data under test also comes from the injected clock. Where a column
    /// was written by the database or by an earlier real-clock call, moving the service's clock
    /// creates a disagreement and the test asserts against that instead of the real comparison —
    /// which is why <c>OrderReconcilerTests</c> ages its rows rather than setting this.
    /// </remarks>
    public TimeProvider? Clock { get; set; }

    /// <summary>Changes the host's services last, before it starts.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; set; }

    private readonly Lock _hostGate = new();

    /// <inheritdoc />
    /// <remarks>
    /// The base property builds the host on first use without a lock, so a concurrency test whose
    /// thousand tasks all touch it first builds a thousand hosts: gigabytes of memory, minutes of
    /// waiting, and far less contention on the row under test than it claims.
    /// </remarks>
    public override IServiceProvider Services
    {
        get
        {
            lock (_hostGate)
            {
                return base.Services;
            }
        }
    }

    /// <summary>Starts the API host now, rather than when a test first needs it.</summary>
    /// <remarks>
    /// Call it before running tasks in parallel. Otherwise the first task starts the host while the
    /// rest block on <see cref="Services"/>, holding every thread-pool thread. Starting the host and
    /// opening SQL connections both need one, so everything stalls until connections time out.
    /// </remarks>
    public void StartHost() => _ = Services;

    /// <summary>Mints a signed token for the given claims.</summary>
    /// <param name="organizationId">Value of the org_id claim, if any.</param>
    /// <param name="roles">Realm roles to include.</param>
    /// <param name="scopes">Scopes to include in the space-delimited scope claim.</param>
    /// <param name="channelId">Value of the channel_id claim, if any.</param>
    /// <param name="venueId">
    /// Value of the venue_id claim, for a gate device. Redemption binds its venue guard from
    /// this claim and never from the request, so a test of WrongVenue has to mint it here.
    /// </param>
    /// <param name="audience">Override the audience, to test rejection.</param>
    /// <param name="issuer">Override the issuer, to test rejection.</param>
    /// <param name="expires">Override expiry, to test rejection.</param>
    /// <param name="subject">
    /// The <c>sub</c> claim. Defaults to a fresh value, so a case that does not care cannot
    /// collide with another test's user record. Pass one explicitly to match an
    /// <c>AppUser</c> the test created, which is how the disabled-user checks are driven.
    /// </param>
    /// <param name="clientId">
    /// Issues a machine token instead: <c>azp</c> is set and <c>sub</c> is omitted entirely,
    /// which is the shape a client-credentials grant produces.
    /// </param>
    /// <returns>A signed JWT.</returns>
    public static string CreateToken(
        Guid? organizationId = null,
        IEnumerable<string>? roles = null,
        IEnumerable<string>? scopes = null,
        Guid? channelId = null,
        Guid? venueId = null,
        string? audience = null,
        string? issuer = null,
        DateTime? expires = null,
        string? subject = null,
        string? clientId = null)
    {
        var claims = new List<Claim>
        {
            new("preferred_username", clientId ?? "test-user"),
        };

        // The shapes Keycloak 26 really issues. Every token has a subject and an azp; only a
        // service account's has client_id. A person's azp is the app they signed in with, so it
        // is the same for everybody.
        claims.Add(new Claim("sub", subject ?? Guid.CreateVersion7().ToString()));
        claims.Add(new Claim("azp", clientId ?? "ticketing-web"));

        if (clientId is not null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        if (organizationId is not null)
        {
            claims.Add(new Claim("org_id", organizationId.Value.ToString()));
        }

        if (channelId is not null)
        {
            claims.Add(new Claim("channel_id", channelId.Value.ToString()));
        }

        if (venueId is not null)
        {
            claims.Add(new Claim("venue_id", venueId.Value.ToString()));
        }

        foreach (var role in roles ?? [])
        {
            // "roles", not ClaimTypes.Role: this must be the shape Keycloak's realm-roles
            // mapper produces, or the suite proves authorization works against a token no
            // real caller ever presents.
            claims.Add(new Claim("roles", role));
        }

        if (scopes is not null)
        {
            claims.Add(new Claim("scope", string.Join(' ', scopes)));
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey));

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Issuer,
            Audience = audience ?? Audience,
            Subject = new ClaimsIdentity(claims),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(15),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    /// <inheritdoc />
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseEnvironment("Testing");

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Authentication:Authority"] = Issuer,
                ["Authentication:Audience"] = Audience,
                ["Authentication:RequireHttpsMetadata"] = "false",
                ["Authentication:TestSigningKey"] = SigningKey,

                // Barcode signing is wrapped under this (ADR 0008), and options validation runs
                // on start, so a host cannot boot without one. A fixed test value keeps runs
                // reproducible; it protects nothing, because the keys it wraps are thrown away
                // with the container.
                ["Signing:MasterKey"] = "integration-test-signing-master-key-not-a-secret",
            };

            // Before the per-test overrides, so a test that wants a deliberately unreachable
            // Redis -- proving the limiter fails open -- can still say so.
            if (RedisConnectionString is not null)
            {
                settings["ConnectionStrings:Redis"] = RedisConnectionString;
            }

            foreach (var (name, connectionString) in ExtraShards)
            {
                settings[$"Shards:{name}"] = connectionString;
            }

            if (ReportingConnectionString is not null)
            {
                settings["ConnectionStrings:Reporting"] = ReportingConnectionString;
            }

            foreach (var (key, value) in ConfigurationOverrides)
            {
                settings[key] = value;
            }

            configuration.AddInMemoryCollection(settings);
        });

        builder.ConfigureTestServices(services =>
        {
            if (TenantOverride is not null)
            {
                services.AddScoped<ITenantContext>(_ => TenantOverride);
            }

            if (Clock is not null)
            {
                services.AddSingleton(Clock);
            }

            ConfigureServices?.Invoke(services);
        });
    }
}
