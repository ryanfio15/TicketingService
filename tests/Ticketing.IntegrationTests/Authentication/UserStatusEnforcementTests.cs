using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Time.Testing;
using Ticketing.Api.Authentication;
using Ticketing.Application.Admin;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Contracts;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Authentication;

/// <summary>
/// Disabling a user has to stop their next request, not merely record that someone wanted it to
/// (ADR 0004). These cases drive the whole pipeline: a real token that was valid a moment ago is
/// replayed unchanged after the record is withdrawn.
/// </summary>
/// <remarks>
/// The token is never re-minted between the accepted and the refused call. That is the point: the
/// API cannot un-issue a token, so if the second call were allowed, nothing about disabling would
/// be enforceable until the token expired on its own.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class UserStatusEnforcementTests : IAsyncLifetime
{
    private readonly TicketingApiFactory _factory;

    public UserStatusEnforcementTests(DatabaseFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Request_AfterTheUserIsDisabled_Returns403WithTheDisabledCode()
    {
        var organizationId = Guid.CreateVersion7();
        var subject = $"keycloak|{Guid.CreateVersion7()}";

        using var admin = CreateAdminClient(organizationId);
        var userId = await CreateUserAsync(admin, subject, Roles.ProductManager);

        using var user = CreateUserClient(organizationId, subject, Roles.ProductManager);

        // Valid before the change, with this exact token.
        var before = await user.GetAsync(WhoAmI, TestContext.Current.CancellationToken);
        before.StatusCode.ShouldBe(HttpStatusCode.OK);

        await DisableAsync(admin, userId);

        var after = await user.GetAsync(WhoAmI, TestContext.Current.CancellationToken);

        after.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var problem = await after.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("APP_USER_DISABLED");
        problem.Status.ShouldBe(403);

        // CLAUDE.md requires every error to be an RFC 9457 document with a traceId, including
        // the ones written outside MVC.
        problem.TraceId.ShouldNotBeNullOrEmpty();
        after.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task Request_OnAnInstanceThatDidNotDisableTheUser_IsRefusedWithinAMinute()
    {
        var organizationId = Guid.CreateVersion7();
        var subject = $"keycloak|{Guid.CreateVersion7()}";
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());

        await using var other = new TicketingApiFactory { Clock = clock };
        other.ConfigurationOverrides["ConnectionStrings:Ticketing"] =
            _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"];

        using var admin = CreateAdminClient(organizationId);
        var userId = await CreateUserAsync(admin, subject, Roles.ProductManager);

        using var user = CreateUserClient(other, organizationId, subject, Roles.ProductManager);
        (await user.GetAsync(WhoAmI, TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        await DisableAsync(admin, userId);

        // Remembered, which is what spares the control database a read for every request.
        clock.Advance(TimeSpan.FromSeconds(59));
        (await user.GetAsync(WhoAmI, TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        clock.Advance(TimeSpan.FromSeconds(1));
        (await user.GetAsync(WhoAmI, TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Request_AfterTheUserIsDisabled_IsRefusedOnAdminEndpointsToo()
    {
        // whoami is the cheapest probe, but the check must sit in the pipeline rather than on one
        // controller, so a role-gated endpoint is covered as well.
        var organizationId = Guid.CreateVersion7();
        var subject = $"keycloak|{Guid.CreateVersion7()}";

        using var admin = CreateAdminClient(organizationId);
        var userId = await CreateUserAsync(admin, subject, Roles.ProductManager);
        await DisableAsync(admin, userId);

        using var user = CreateUserClient(organizationId, subject, Roles.ProductManager);

        var response = await user.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Should Not Exist", "UTC", 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        // Distinguishable from an ordinary role refusal, which carries no code at all. An
        // operator diagnosing a locked-out colleague needs to know which of the two it was.
        problem!.Code.ShouldBe("APP_USER_DISABLED");
    }

    [Fact]
    public async Task Request_AfterTheUserIsEnabledAgain_IsAccepted()
    {
        var organizationId = Guid.CreateVersion7();
        var subject = $"keycloak|{Guid.CreateVersion7()}";

        using var admin = CreateAdminClient(organizationId);
        var userId = await CreateUserAsync(admin, subject, Roles.Support);
        await DisableAsync(admin, userId);

        using var user = CreateUserClient(organizationId, subject, Roles.Support);
        var refused = await user.GetAsync(WhoAmI, TestContext.Current.CancellationToken);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var enable = await admin.PostAsync(
            new Uri($"/api/v1/users/{userId}/enable", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);
        enable.StatusCode.ShouldBe(HttpStatusCode.OK);

        var restored = await user.GetAsync(WhoAmI, TestContext.Current.CancellationToken);

        restored.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Request_FromASubjectWithNoRecord_IsStillAuthorizedByItsTokenClaims()
    {
        // The recorded status is a deny list, not an allow list: the identity provider asserts
        // roles, so a token without a local record authorizes on its claims. Pinned by a test
        // because the alternative reading would silently lock out every machine and every person
        // whose record has not been created yet.
        using var stranger = CreateUserClient(
            Guid.CreateVersion7(),
            $"keycloak|{Guid.CreateVersion7()}",
            Roles.ProductManager);

        var response = await stranger.GetAsync(WhoAmI, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Request_FromAMachineToken_IsNotCheckedAgainstUserRecords()
    {
        // A client-credentials token has no sub, because it identifies an application rather than
        // a person. There is no user record to withdraw, so it must not pay for the lookup or be
        // refused by it.
        using var machine = _factory.CreateClient();
        machine.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(),
                roles: [Roles.ProductManager],
                clientId: "partner-integration"));

        var response = await machine.GetAsync(WhoAmI, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Request_WhenTheSameSubjectIsDisabledInAnotherOrganization_IsUnaffected()
    {
        // Tenant scoping: one organization withdrawing access must not withdraw it everywhere.
        // The same person can legitimately hold roles in two organizations.
        var subject = $"keycloak|{Guid.CreateVersion7()}";
        var disablingOrg = Guid.CreateVersion7();
        var otherOrg = Guid.CreateVersion7();

        using var disablingAdmin = CreateAdminClient(disablingOrg);
        var userId = await CreateUserAsync(disablingAdmin, subject, Roles.Finance);
        await DisableAsync(disablingAdmin, userId);

        using var elsewhere = CreateUserClient(otherOrg, subject, Roles.Finance);

        var response = await elsewhere.GetAsync(WhoAmI, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task HealthEndpoint_IsUnaffectedByADisabledToken()
    {
        // The check keys off endpoint metadata, so an anonymous endpoint stays anonymous even
        // when a withdrawn token happens to be attached. A probe must not start failing because
        // of whose credentials were lying around.
        var organizationId = Guid.CreateVersion7();
        var subject = $"keycloak|{Guid.CreateVersion7()}";

        using var admin = CreateAdminClient(organizationId);
        var userId = await CreateUserAsync(admin, subject, Roles.GateStaff);
        await DisableAsync(admin, userId);

        using var user = CreateUserClient(organizationId, subject, Roles.GateStaff);

        var response = await user.GetAsync(
            new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static Uri WhoAmI => new("/api/v1/whoami", UriKind.Relative);

    private static async Task<Guid> CreateUserAsync(HttpClient admin, string subject, string role)
    {
        var response = await admin.PostAsJsonAsync(
            "/api/v1/users",
            new CreateAppUserRequest(subject, "Test Person", null, [role]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        var user = await response.Content.ReadTicketingJsonAsync<AppUserResponse>(
            TestContext.Current.CancellationToken);

        return user!.Id;
    }

    private static async Task DisableAsync(HttpClient admin, Guid userId)
    {
        using var response = await admin.PostAsync(
            new Uri($"/api/v1/users/{userId}/disable", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private HttpClient CreateAdminClient(Guid organizationId) =>
        CreateUserClient(organizationId, subject: null, Roles.OrgAdmin);

    private HttpClient CreateUserClient(Guid organizationId, string? subject, string role) =>
        CreateUserClient(_factory, organizationId, subject, role);

    private static HttpClient CreateUserClient(
        TicketingApiFactory factory,
        Guid organizationId,
        string? subject,
        string role)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: organizationId,
                roles: [role],
                subject: subject));

        return client;
    }

    private sealed record ProblemDocument(string? Code, string? TraceId, int? Status);
}
