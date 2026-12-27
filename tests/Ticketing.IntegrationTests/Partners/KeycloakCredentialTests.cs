using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Ticketing.Application.Partners;
using Ticketing.Domain.Partners;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Partners;

/// <summary>
/// Partner credentials against a real Keycloak running the development realm (spec section 12.6).
/// </summary>
/// <remarks>
/// Every other test uses the fake, which cannot show whether Keycloak accepts these requests or
/// whether the tokens it then issues carry the claims this API reads.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class KeycloakCredentialTests(KeycloakCredentialTests.KeycloakFixture keycloak)
    : IClassFixture<KeycloakCredentialTests.KeycloakFixture>
{
    [Fact]
    public async Task Issue_CreatesAClientWhoseTokensCarryItsClaims()
    {
        var request = new PartnerCredentialRequest(
            Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), null);

        var issued = await IssueAsync(request);

        issued.TokenEndpoint.ShouldBe($"{keycloak.BaseUrl}/realms/ticketing/protocol/openid-connect/token");

        var token = await SignInAsync(issued);
        token.ShouldNotBeNull();
        token.Audiences.ShouldContain("ticketing-api");
        Claim(token, "org_id").ShouldBe(request.OrganizationId.ToString());
        Claim(token, "partner_id").ShouldBe(request.PartnerId.ToString());
        Claim(token, "channel_id").ShouldBe(request.ChannelId.ToString());

        // What rate limits tell apps apart by.
        Claim(token, "client_id").ShouldBe(issued.ClientId);
    }

    [Fact]
    public async Task Issue_Again_ReplacesTheSecretAndAddsAChannelAssignedSince()
    {
        var request = new PartnerCredentialRequest(
            Guid.CreateVersion7(), Guid.CreateVersion7(), null, null);

        var first = await IssueAsync(request);
        Claim((await SignInAsync(first))!, "channel_id").ShouldBeNull();

        var channelId = Guid.CreateVersion7();
        var second = await IssueAsync(request with
        {
            ChannelId = channelId,
            ExistingClientId = first.ClientId,
        });

        second.ClientId.ShouldBe(first.ClientId);
        (await SignInAsync(first)).ShouldBeNull("the old secret must stop working");
        Claim((await SignInAsync(second))!, "channel_id").ShouldBe(channelId.ToString());

        // And a channel that changes again.
        var moved = Guid.CreateVersion7();
        var third = await IssueAsync(request with
        {
            ChannelId = moved,
            ExistingClientId = first.ClientId,
        });

        Claim((await SignInAsync(third))!, "channel_id").ShouldBe(moved.ToString());
    }

    [Fact]
    public async Task Issue_WhenKeycloakRefusesOurOwnCredentials_ReportsAFailure()
    {
        await using var factory = keycloak.CreateFactory(adminSecret: "wrong");
        await using var scope = factory.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider
            .GetRequiredService<IPartnerCredentialProvisioner>()
            .IssueAsync(
                new PartnerCredentialRequest(
                    Guid.CreateVersion7(), Guid.CreateVersion7(), null, null),
                Token);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PartnerErrors.CredentialProvisioningFailed);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string? Claim(JsonWebToken token, string name) =>
        token.TryGetPayloadValue<string>(name, out var value) ? value : null;

    private async Task<IssuedCredentials> IssueAsync(PartnerCredentialRequest request)
    {
        await using var factory = keycloak.CreateFactory();
        await using var scope = factory.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider
            .GetRequiredService<IPartnerCredentialProvisioner>()
            .IssueAsync(request, Token);

        result.IsSuccess.ShouldBeTrue();

        return result.Value;
    }

    /// <summary>Gets a token the way a partner would, or null when Keycloak refuses.</summary>
    private static async Task<JsonWebToken?> SignInAsync(IssuedCredentials credentials)
    {
        using var client = new HttpClient();
        using var response = await client.PostAsync(
            new Uri(credentials.TokenEndpoint),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = credentials.ClientId,
                ["client_secret"] = credentials.Secret,
            }),
            Token);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return null;
        }

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);

        return new JsonWebToken(body.GetProperty("access_token").GetString());
    }

    /// <summary>One Keycloak for the class, on the same image and realm as docker compose.</summary>
    public sealed class KeycloakFixture : IAsyncLifetime
    {
        private const int Port = 8080;

        private readonly IContainer _container =
            new ContainerBuilder("quay.io/keycloak/keycloak:26.4")
                .WithPortBinding(Port, assignRandomHostPort: true)
                .WithResourceMapping(
                    File.ReadAllBytes(RealmPath()),
                    FilePath.Of("/opt/keycloak/data/import/ticketing-realm.json"))
                .WithCommand("start-dev", "--import-realm")
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(
                    request => request.ForPort(Port).ForPath("/realms/ticketing")))
                .Build();

        /// <summary>Where the container can be reached.</summary>
        public string BaseUrl => $"http://{_container.Hostname}:{_container.GetMappedPublicPort(Port)}";

        public async ValueTask InitializeAsync() => await _container.StartAsync();

        public async ValueTask DisposeAsync() => await _container.DisposeAsync();

        /// <summary>A host configured to use this Keycloak for partner credentials.</summary>
        public TicketingApiFactory CreateFactory(string adminSecret = "admin-dev-secret")
        {
            var factory = new TicketingApiFactory();
            factory.ConfigurationOverrides["Keycloak:Enabled"] = "true";
            factory.ConfigurationOverrides["Keycloak:BaseUrl"] = BaseUrl;
            factory.ConfigurationOverrides["Keycloak:AdminClientId"] = "ticketing-admin";
            factory.ConfigurationOverrides["Keycloak:AdminClientSecret"] = adminSecret;

            return factory;
        }

        private static string RealmPath()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);

            while (directory is not null
                && !File.Exists(Path.Combine(directory.FullName, "Ticketing.slnx")))
            {
                directory = directory.Parent;
            }

            return Path.Combine(
                directory?.FullName ?? throw new InvalidOperationException("No repository root."),
                "docker", "keycloak", "ticketing-realm.json");
        }
    }
}
