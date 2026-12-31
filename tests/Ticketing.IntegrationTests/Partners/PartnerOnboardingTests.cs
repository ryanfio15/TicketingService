using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Channels;
using Ticketing.Application.Partners;
using Ticketing.Contracts;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Partners;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Partners;

/// <summary>
/// Partner onboarding, in the order spec section 12.6 sets out.
/// </summary>
/// <remarks>
/// Credentials come from the in-memory provisioner, which is a dependency substitution and so
/// within what ADR 0007 allows: it answers the same contract the Keycloak adapter does. What the
/// real adapter adds — that Keycloak accepts the client shape — is not something a test against a
/// fake can establish, and is recorded as unverified in docs/progress.md rather than implied here.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PartnerOnboardingTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    public PartnerOnboardingTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Onboarding_RunsThroughTheStepsInOrder()
    {
        using var admin = CreateClient(Roles.OrgAdmin);

        // 1. The partner.
        var partner = await CreatePartnerAsync(admin);
        partner.Status.ShouldBe(PartnerStatus.Onboarding);
        partner.ClientId.ShouldBeNull();

        // 2. Its channel, assigned to the partner.
        var channelId = await CreatePartnerChannelAsync(admin, partner.Id);

        // 3. Credentials. The secret appears here and nowhere else.
        var credentials = await IssueCredentialsAsync(admin, partner.Id);
        credentials.ClientId.ShouldNotBeNullOrWhiteSpace();
        credentials.Secret.ShouldNotBeNullOrWhiteSpace();
        credentials.TokenEndpoint.ShouldNotBeNullOrWhiteSpace();

        // 5. The webhook.
        var webhook = await RegisterWebhookAsync(admin, partner.Id, "https://reseller.example/hooks");
        webhook.Secret.ShouldNotBeNullOrWhiteSpace();

        // 6. Live.
        var activated = await ActivateAsync(admin, partner.Id);
        activated.Status.ShouldBe(PartnerStatus.Active);
        activated.ClientId.ShouldBe(credentials.ClientId);
        activated.WebhookUrl.ShouldBe("https://reseller.example/hooks");

        channelId.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task Activate_BeforeCredentials_IsRefused()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var partner = await CreatePartnerAsync(admin);

        using var response = await admin.PostAsync(
            new Uri($"/api/v1/partners/{partner.Id}/activate", UriKind.Relative),
            content: null,
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(PartnerErrors.NotReadyToActivate.Code);
    }

    [Fact]
    public async Task IssueCredentials_NeverReturnsTheSameSecretTwice()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var partner = await CreatePartnerAsync(admin);

        var first = await IssueCredentialsAsync(admin, partner.Id);
        var second = await IssueCredentialsAsync(admin, partner.Id);

        // Rotation keeps the client and replaces the secret. A rotation that returned the same
        // value would look like it worked and leave the old secret live.
        second.ClientId.ShouldBe(first.ClientId);
        second.Secret.ShouldNotBe(first.Secret);
    }

    [Fact]
    public async Task IssueCredentials_StoresTheClientIdAndNoSecret()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var partner = await CreatePartnerAsync(admin);

        var credentials = await IssueCredentialsAsync(admin, partner.Id);

        await using var context = _fixture.CreateContext(Tenant());
        var stored = await context.Partners.AsNoTracking()
            .SingleAsync(p => p.Id == partner.Id, Token);

        stored.ClientId.ShouldBe(credentials.ClientId);
        stored.CredentialsIssuedAt.ShouldNotBeNull();

        // Invariant-adjacent, and worth pinning: the secret is stored hashed at the provider and
        // not at all here, so a lost one is rotated rather than recovered. Nothing on the
        // aggregate can hold it.
        typeof(Partner).GetProperties()
            .Select(property => property.Name)
            .ShouldNotContain(name => name.Contains("Secret", StringComparison.Ordinal)
                && !name.Contains("Webhook", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RegisterWebhook_EncryptsTheSecretAtRest()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var partner = await CreatePartnerAsync(admin);

        var registered = await RegisterWebhookAsync(
            admin, partner.Id, "https://reseller.example/hooks");

        await using var context = _fixture.CreateContext(Tenant());
        var stored = await context.Partners.AsNoTracking()
            .SingleAsync(p => p.Id == partner.Id, Token);

        var ciphertext = stored.WebhookSecretCiphertext.ShouldNotBeNull();

        // The plaintext must not be sitting in the column.
        System.Text.Encoding.UTF8.GetString(ciphertext).ShouldNotContain(registered.Secret);

        // And it must come back out, because every delivery has to sign with it.
        await using var scope = _factory.Services.CreateAsyncScope();
        var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();

        protector.Unprotect(ciphertext).ShouldBe(registered.Secret);
    }

    [Fact]
    public async Task RegisterWebhook_WithATamperedCiphertext_FailsLoudly()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var partner = await CreatePartnerAsync(admin);
        await RegisterWebhookAsync(admin, partner.Id, "https://reseller.example/hooks");

        await using var context = _fixture.CreateContext(Tenant());
        var stored = await context.Partners.SingleAsync(p => p.Id == partner.Id, Token);

        var tampered = stored.WebhookSecretCiphertext!.ToArray();
        tampered[^1] ^= 0xFF;

        await using var scope = _factory.Services.CreateAsyncScope();
        var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();

        // A tampered secret must fail rather than sign deliveries with something unknown.
        Should.Throw<System.Security.Cryptography.CryptographicException>(
            () => protector.Unprotect(tampered));
    }

    [Fact]
    public async Task RegisterWebhook_WithAShortSecret_IsRefused()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var partner = await CreatePartnerAsync(admin);

        // Short enough to guess is worse than none: it looks like protection.
        using var response = await PutWebhookAsync(
            admin, partner.Id, "https://reseller.example/hooks", secret: "hunter2");

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(PartnerErrors.WebhookSecretRequired.Code);
    }

    [Fact]
    public async Task RegisterWebhook_OverPlainHttp_IsRefused()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var partner = await CreatePartnerAsync(admin);

        using var response = await PutWebhookAsync(
            admin, partner.Id, "http://reseller.example/hooks", secret: null);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(PartnerErrors.WebhookUrlNotHttps.Code);
    }

    [Fact]
    public async Task Get_ForAnotherOrganizationsPartner_IsNotFound()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var partner = await CreatePartnerAsync(admin);

        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(),
                roles: [Roles.OrgAdmin]));

        using var response = await stranger.GetAsync(
            new Uri($"/api/v1/partners/{partner.Id}", UriKind.Relative),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Partners_RequireOrgAdmin()
    {
        // Issuing credentials grants a third party the ability to sell. Spec section 5 puts
        // partners alongside users, in OrgAdmin's hands rather than an operator's.
        using var finance = CreateClient(Roles.Finance);

        using var response = await PostPartnerAsync(finance);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Update_WithAStaleETag_Is412()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var partner = await CreatePartnerAsync(admin);

        var stale = partner.ETag;

        using var first = await PutPartnerAsync(admin, partner.Id, partner.ETag, 15m);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var second = await PutPartnerAsync(admin, partner.Id, stale, 20m);
        second.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private HttpClient CreateClient(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(organizationId: _organizationId, roles: [role]));

        return client;
    }

    private static async Task<PartnerResponse> CreatePartnerAsync(HttpClient admin)
    {
        using var response = await PostPartnerAsync(admin);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<PartnerResponse>(Token))!;
    }

    private static Task<HttpResponseMessage> PostPartnerAsync(HttpClient admin)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/partners")
        {
            Content = JsonContent.Create(new CreatePartnerRequest(
                "Reseller Ltd",
                "ops@reseller.example",
                null,
                ChannelPaymentMode.OnAccount,
                12m)),
        };

        return admin.SendAsync(request, Token);
    }

    private static Task<HttpResponseMessage> PutPartnerAsync(
        HttpClient admin,
        Guid id,
        string ifMatch,
        decimal ratePercent)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/partners/{id}")
        {
            Content = JsonContent.Create(new UpdatePartnerRequest(
                "Reseller Ltd",
                "ops@reseller.example",
                null,
                ratePercent)),
        };

        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);

        return admin.SendAsync(request, Token);
    }

    /// <summary>Creates the partner's channel, which the credential claim is taken from.</summary>
    private static async Task<Guid> CreatePartnerChannelAsync(HttpClient admin, Guid partnerId)
    {
        using var created = await admin.PostAsJsonAsync(
            "/api/v1/channels",
            new CreateChannelRequest(
                "Reseller channel",
                "RESELLER",
                ChannelType.Partner,
                ChannelPaymentMode.OnAccount),
            Token);

        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var channel = (await created.Content.ReadTicketingJsonAsync<ChannelResponse>(Token))!;

        using var request = new HttpRequestMessage(
            HttpMethod.Put, $"/api/v1/channels/{channel.Id}/partner")
        {
            Content = JsonContent.Create(new SetChannelPartnerRequest(partnerId)),
        };

        request.Headers.TryAddWithoutValidation("If-Match", channel.ETag);

        using var linked = await admin.SendAsync(request, Token);
        linked.StatusCode.ShouldBe(HttpStatusCode.OK);

        return channel.Id;
    }
    private static async Task<IssuedCredentialsResponse> IssueCredentialsAsync(
        HttpClient admin,
        Guid partnerId)
    {
        using var response = await admin.PostAsync(
            new Uri($"/api/v1/partners/{partnerId}/credentials", UriKind.Relative),
            content: null,
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content
            .ReadTicketingJsonAsync<IssuedCredentialsResponse>(Token))!;
    }

    private static async Task<RegisteredWebhookResponse> RegisterWebhookAsync(
        HttpClient admin,
        Guid partnerId,
        string url)
    {
        using var response = await PutWebhookAsync(admin, partnerId, url, secret: null);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content
            .ReadTicketingJsonAsync<RegisteredWebhookResponse>(Token))!;
    }

    private static Task<HttpResponseMessage> PutWebhookAsync(
        HttpClient admin,
        Guid partnerId,
        string url,
        string? secret)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/v1/partners/{partnerId}/webhook")
        {
            Content = JsonContent.Create(new RegisterWebhookRequest(url, secret)),
        };

        return admin.SendAsync(request, Token);
    }

    private static async Task<PartnerResponse> ActivateAsync(HttpClient admin, Guid partnerId)
    {
        using var response = await admin.PostAsync(
            new Uri($"/api/v1/partners/{partnerId}/activate", UriKind.Relative),
            content: null,
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content.ReadTicketingJsonAsync<PartnerResponse>(Token))!;
    }

    private sealed record ProblemDocument(string? Code, int? Status);
}
