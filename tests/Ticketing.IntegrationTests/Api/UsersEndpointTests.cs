using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ticketing.Api.Authentication;
using Ticketing.Application.Admin;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Admin;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// User and role administration end to end. The last-administrator rule is the one that matters
/// most: breaking it leaves an organization that nobody can administer.
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class UsersEndpointTests : IAsyncLifetime
{
    private readonly TicketingApiFactory _factory;

    public UsersEndpointTests(DatabaseFixture fixture)
    {
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Create_WithRoles_Returns201Active()
    {
        using var admin = CreateClient(Guid.CreateVersion7());

        var response = await admin.PostAsJsonAsync(
            "/api/v1/users",
            new CreateAppUserRequest("keycloak|dana", "Dana Admin", "dana@example.test",
                [Roles.OrgAdmin, Roles.Finance]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        var user = await response.Content.ReadTicketingJsonAsync<AppUserResponse>(
            TestContext.Current.CancellationToken);

        user!.Status.ShouldBe(AppUserStatus.Active);
        user.Subject.ShouldBe("keycloak|dana");
        user.Roles.ShouldBe(["Finance", "OrgAdmin"]);
    }

    [Fact]
    public async Task Create_WithTheSameSubjectTwice_Returns409()
    {
        using var admin = CreateClient(Guid.CreateVersion7());

        await CreateUserAsync(admin, "keycloak|twice", Roles.BoxOffice);

        var response = await admin.PostAsJsonAsync(
            "/api/v1/users",
            new CreateAppUserRequest("keycloak|twice", "Duplicate", null, [Roles.Support]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("APP_USER_SUBJECT_TAKEN");
    }

    [Fact]
    public async Task Create_WithTheSameSubjectInAnotherOrganization_IsAllowed()
    {
        // One person may legitimately hold a record in two organizations, so the uniqueness is
        // scoped to the tenant rather than global.
        using var first = CreateClient(Guid.CreateVersion7());
        using var second = CreateClient(Guid.CreateVersion7());

        await CreateUserAsync(first, "keycloak|shared", Roles.BoxOffice);

        var response = await second.PostAsJsonAsync(
            "/api/v1/users",
            new CreateAppUserRequest("keycloak|shared", "Same Person", null, [Roles.BoxOffice]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Create_WithAnUnknownRole_Returns422()
    {
        using var admin = CreateClient(Guid.CreateVersion7());

        var response = await admin.PostAsJsonAsync(
            "/api/v1/users",
            new CreateAppUserRequest("keycloak|odd", "Odd Roles", null, ["Sysadmin"]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("APP_USER_ROLE_UNKNOWN");
    }

    [Fact]
    public async Task ReplaceRoles_SwapsTheWholeSet()
    {
        using var admin = CreateClient(Guid.CreateVersion7());
        var user = await CreateUserAsync(admin, "keycloak|swap", Roles.BoxOffice, Roles.Support);

        var response = await admin.PutAsJsonAsync(
            $"/api/v1/users/{user.Id}/roles",
            new ReplaceRolesRequest([Roles.Finance]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var updated = await response.Content.ReadTicketingJsonAsync<AppUserResponse>(
            TestContext.Current.CancellationToken);

        updated!.Roles.ShouldBe(["Finance"]);
    }

    [Fact]
    public async Task ReplaceRoles_RemovingTheLastAdministrator_Returns409()
    {
        // The rule that matters: there must always be somebody who can grant the role back.
        using var admin = CreateClient(Guid.CreateVersion7());
        var onlyAdmin = await CreateUserAsync(admin, "keycloak|only-admin", Roles.OrgAdmin);

        var response = await admin.PutAsJsonAsync(
            $"/api/v1/users/{onlyAdmin.Id}/roles",
            new ReplaceRolesRequest([Roles.BoxOffice]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("APP_USER_LAST_ADMINISTRATOR");

        // The refusal must not have changed anything.
        var current = await admin.GetTicketingJsonAsync<AppUserResponse>(
            $"/api/v1/users/{onlyAdmin.Id}", TestContext.Current.CancellationToken);

        current!.Roles.ShouldContain(Roles.OrgAdmin);
    }

    [Fact]
    public async Task ReplaceRoles_RemovingAnAdministratorWhenAnotherRemains_IsAllowed()
    {
        using var admin = CreateClient(Guid.CreateVersion7());
        var first = await CreateUserAsync(admin, "keycloak|admin-one", Roles.OrgAdmin);
        await CreateUserAsync(admin, "keycloak|admin-two", Roles.OrgAdmin);

        var response = await admin.PutAsJsonAsync(
            $"/api/v1/users/{first.Id}/roles",
            new ReplaceRolesRequest([Roles.BoxOffice]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReplaceRoles_DoesNotCountDisabledAdministrators()
    {
        // A disabled administrator cannot act, so they do not satisfy the requirement that the
        // organization keeps one.
        using var admin = CreateClient(Guid.CreateVersion7());
        var active = await CreateUserAsync(admin, "keycloak|active-admin", Roles.OrgAdmin);
        var disabled = await CreateUserAsync(admin, "keycloak|spare-admin", Roles.OrgAdmin);

        await admin.PostAsync(
            $"/api/v1/users/{disabled.Id}/disable", null, TestContext.Current.CancellationToken);

        var response = await admin.PutAsJsonAsync(
            $"/api/v1/users/{active.Id}/roles",
            new ReplaceRolesRequest([Roles.Finance]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Disable_TheLastAdministrator_Returns409()
    {
        using var admin = CreateClient(Guid.CreateVersion7());
        var onlyAdmin = await CreateUserAsync(admin, "keycloak|sole", Roles.OrgAdmin);

        var response = await admin.PostAsync(
            $"/api/v1/users/{onlyAdmin.Id}/disable", null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("APP_USER_LAST_ADMINISTRATOR");
    }

    [Fact]
    public async Task Disable_ThenEnable_RoundTripsAndIsIdempotent()
    {
        using var admin = CreateClient(Guid.CreateVersion7());
        var user = await CreateUserAsync(admin, "keycloak|toggle", Roles.BoxOffice);

        var first = await admin.PostAsync(
            $"/api/v1/users/{user.Id}/disable", null, TestContext.Current.CancellationToken);
        var second = await admin.PostAsync(
            $"/api/v1/users/{user.Id}/disable", null, TestContext.Current.CancellationToken);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);

        (await second.Content.ReadTicketingJsonAsync<AppUserResponse>(
            TestContext.Current.CancellationToken))!.Status.ShouldBe(AppUserStatus.Disabled);

        var enabled = await admin.PostAsync(
            $"/api/v1/users/{user.Id}/enable", null, TestContext.Current.CancellationToken);

        (await enabled.Content.ReadTicketingJsonAsync<AppUserResponse>(
            TestContext.Current.CancellationToken))!.Status.ShouldBe(AppUserStatus.Active);
    }

    [Fact]
    public async Task Update_WithoutIfMatch_Returns428()
    {
        using var admin = CreateClient(Guid.CreateVersion7());
        var user = await CreateUserAsync(admin, "keycloak|etag", Roles.BoxOffice);

        var response = await admin.PutAsJsonAsync(
            $"/api/v1/users/{user.Id}",
            new UpdateAppUserRequest("Renamed", null),
            TestContext.Current.CancellationToken);

        ((int)response.StatusCode).ShouldBe(428);
    }

    [Fact]
    public async Task Update_WithIfMatch_RenamesTheUser()
    {
        using var admin = CreateClient(Guid.CreateVersion7());
        var user = await CreateUserAsync(admin, "keycloak|rename", Roles.BoxOffice);

        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/users/{user.Id}")
        {
            Content = JsonContent.Create(new UpdateAppUserRequest("Renamed Person", null)),
        };
        request.Headers.TryAddWithoutValidation("If-Match", user.ETag);

        var response = await admin.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var updated = await response.Content.ReadTicketingJsonAsync<AppUserResponse>(
            TestContext.Current.CancellationToken);

        updated!.DisplayName.ShouldBe("Renamed Person");

        // The provider subject is not editable, so it must survive a profile update.
        updated.Subject.ShouldBe("keycloak|rename");
    }

    [Fact]
    public async Task Get_AnotherOrganizationsUser_Returns404()
    {
        using var owner = CreateClient(Guid.CreateVersion7());
        var user = await CreateUserAsync(owner, "keycloak|hidden", Roles.BoxOffice);

        using var stranger = CreateClient(Guid.CreateVersion7());

        var response = await stranger.GetAsync(
            $"/api/v1/users/{user.Id}", TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task List_ReturnsOnlyTheCallersOrganization()
    {
        var org = Guid.CreateVersion7();
        using var admin = CreateClient(org);

        await CreateUserAsync(admin, "keycloak|list-one", Roles.BoxOffice);
        await CreateUserAsync(admin, "keycloak|list-two", Roles.Support);

        using var otherOrg = CreateClient(Guid.CreateVersion7());
        await CreateUserAsync(otherOrg, "keycloak|elsewhere", Roles.BoxOffice);

        var page = await admin.GetTicketingJsonAsync<Page<AppUserResponse>>(
            "/api/v1/users", TestContext.Current.CancellationToken);

        page!.Items.Count.ShouldBe(2);
        page.Items.Select(u => u.Subject)
            .ShouldBe(["keycloak|list-one", "keycloak|list-two"], ignoreOrder: true);
    }

    [Fact]
    public async Task Create_WithoutOrgAdmin_Returns403()
    {
        // Managing who may do what is an administrator's job, not a product manager's.
        var org = Guid.CreateVersion7();
        using var manager = _factory.CreateClient();
        manager.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(organizationId: org, roles: [Roles.ProductManager]));

        var response = await manager.PostAsJsonAsync(
            "/api/v1/users",
            new CreateAppUserRequest("keycloak|nope", "Nope", null, [Roles.BoxOffice]),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RoleChange_IsAudited()
    {
        // Role changes are explicitly called out as sensitive actions (invariant 9).
        var org = Guid.CreateVersion7();
        using var admin = CreateClient(org);
        var user = await CreateUserAsync(admin, "keycloak|audited", Roles.BoxOffice);

        await admin.PutAsJsonAsync(
            $"/api/v1/users/{user.Id}/roles",
            new ReplaceRolesRequest([Roles.Finance]),
            TestContext.Current.CancellationToken);

        var page = await admin.GetTicketingJsonAsync<Page<Application.Auditing.AuditEntryResponse>>(
            $"/api/v1/audit?entity=AppUser&entityId={user.Id}",
            TestContext.Current.CancellationToken);

        page!.Items.Select(e => e.Action).ShouldContain("RolesChanged");

        var change = page.Items.First(e => e.Action == "RolesChanged");
        change.Before!.ShouldContain("BoxOffice");
        change.After!.ShouldContain("Finance");
    }

    private static async Task<AppUserResponse> CreateUserAsync(
        HttpClient client,
        string subject,
        params string[] roles)
    {
        var response = await client.PostAsJsonAsync(
            "/api/v1/users",
            new CreateAppUserRequest(subject, $"User {subject}", null, roles),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<AppUserResponse>(
            TestContext.Current.CancellationToken))!;
    }

    private HttpClient CreateClient(Guid organizationId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: organizationId,
                roles: [Roles.OrgAdmin]));

        return client;
    }

    private sealed record ProblemDocument(string? Code, string? TraceId, int? Status);
}
