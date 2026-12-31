using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Ticketing.Api.Authentication;

using Ticketing.Application.Channels;
using Ticketing.Application.Orders;
using Ticketing.Application.Partners;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Partners;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Channels;

/// <summary>
/// Channel administration and the selling rules it imposes (docs/design/phase1.md section 8).
/// </summary>
/// <remarks>
/// Driven over HTTP throughout, with the channel arriving in the token's <c>channel_id</c> claim
/// exactly as a real caller's does. <c>TenantOverride</c> is deliberately never set: these
/// endpoints read the organization and the channel from the token, and substituting either would
/// assert against a configuration no deployment uses (ADR 0007).
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ChannelFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _productId;
    private Guid _slotId;
    private Guid _ticketTypeId;

    public ChannelFlowTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        var seeded = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token);

        _productId = seeded.ProductId;
        _slotId = seeded.SlotId;
        _ticketTypeId = seeded.TicketTypeId;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Create_StartsSuspendedAndSellsNothing()
    {
        using var admin = CreateClient(Roles.OrgAdmin);

        var channel = await CreateChannelAsync(admin, "WEB");

        // Spec section 12.6 makes activation the last onboarding step, after credentials and a
        // webhook exist. A channel that sells on creation cannot have that order enforced.
        channel.Status.ShouldBe(ChannelStatus.Suspended);

        using var seller = CreateSellingClient(channel.Id);
        using var response = await PostCartAsync(seller);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ChannelErrors.Suspended.Code);
    }

    [Fact]
    public async Task Activate_LetsTheChannelOpenCarts()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "WEB");

        await ActivateAsync(admin, channel.Id);

        using var seller = CreateSellingClient(channel.Id);
        using var response = await PostCartAsync(seller);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        var cart = await response.Content.ReadTicketingJsonAsync<CartResponse>(Token);
        cart!.ChannelId.ShouldBe(
            channel.Id,
            "the cart binds the channel from the token, never from the body");
    }

    [Fact]
    public async Task Suspend_StopsNewCartsButLetsAnOpenOneCheckOut()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "WEB");
        await ActivateAsync(admin, channel.Id);

        using var seller = CreateSellingClient(channel.Id);

        // A buyer already part-way through, with units held.
        var cartId = await CheckoutHelper.CreateCartAsync(seller, Token);
        await CheckoutHelper.AddItemAsync(seller, cartId, _slotId, _ticketTypeId, 2, Token);

        await SuspendAsync(admin, channel.Id);

        // Spec section 8: suspending rejects *new* carts. This buyer's inventory is already out
        // of everyone else's reach, so refusing them would strand the hold to no benefit.
        var orderId = await CheckoutHelper.CheckoutAsync(seller, cartId, Token);
        orderId.ShouldNotBe(Guid.Empty);

        using var refused = await PostCartAsync(seller);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task AddItem_WithProductOutsideTheChannelsCatalog_IsRefused()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "PARTNER", ChannelType.Partner);
        await ActivateAsync(admin, channel.Id);

        // A partner channel defaults to listed-only with nothing listed, so it sells nothing
        // until somebody says what it may sell.
        using var seller = CreateSellingClient(channel.Id);
        var cartId = await CheckoutHelper.CreateCartAsync(seller, Token);

        using var response = await PostItemAsync(seller, cartId, quantity: 1);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ChannelErrors.ProductNotInCatalog.Code);

        // And nothing was taken from the pool on the way to refusing.
        await using var context = _fixture.CreateContext(Tenant());
        var pool = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId && p.ChannelId == null, Token);

        pool.Held.ShouldBe(0, "the channel check runs before the hold statement");
    }

    [Fact]
    public async Task AddItem_OnceTheProductIsListed_Succeeds()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "PARTNER", ChannelType.Partner);
        await SetCatalogAsync(admin, channel.Id, ChannelCatalogMode.ListedOnly, [_productId]);
        await ActivateAsync(admin, channel.Id);

        await using (var check = _fixture.CreateContext(Tenant()))
        {
            var stored = await check.Channels.AsNoTracking()
                .SingleAsync(c => c.Id == channel.Id, Token);

            stored.CatalogMode.ShouldBe(ChannelCatalogMode.ListedOnly);
            stored.Catalog.Select(e => e.ProductId).ShouldContain(_productId);
        }

        using var seller = CreateSellingClient(channel.Id);
        var cartId = await CheckoutHelper.CreateCartAsync(seller, Token);

        using var response = await PostItemAsync(seller, cartId, quantity: 1);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SetCatalog_WithAProductThatDoesNotExist_IsRefused()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "PARTNER", ChannelType.Partner);

        // Caught where an operator can still act on it. Stored, it would leave the channel
        // configured and every basket refused with a message about the catalogue, not the typo.
        using var response = await PutCatalogAsync(
            admin,
            channel.Id,
            channel.ETag,
            ChannelCatalogMode.ListedOnly,
            [Guid.CreateVersion7()]);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ChannelErrors.CatalogProductNotFound.Code);
    }

    [Fact]
    public async Task AddItem_AfterTheChannelsSalesWindowCloses_IsRefused()
    {
        using var admin = CreateClient(Roles.OrgAdmin);

        // A slot two days out, against a channel that stops selling seven days ahead. The shared
        // seeded slot is 30 days out and the offset ceiling is 28 days, so no legal offset could
        // close the window on it -- the slot has to come nearer instead.
        var (nearSlotId, nearTicketTypeId) = await SeedSlotAsync(DateTimeOffset.UtcNow.AddDays(2));

        var channel = await CreateChannelAsync(
            admin,
            "LATE",
            salesWindowOffsetMinutes: 7 * 24 * 60);

        await ActivateAsync(admin, channel.Id);

        using var seller = CreateSellingClient(channel.Id);
        var cartId = await CheckoutHelper.CreateCartAsync(seller, Token);

        using var response = await PostItemAsync(
            seller, cartId, quantity: 1, nearSlotId, nearTicketTypeId);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ChannelErrors.SalesWindowClosed.Code);
    }

    [Fact]
    public async Task AddItem_BeyondTheChannelsOrderLimit_CountsTheWholeBasket()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "CAPPED", maxTicketsPerOrder: 4);
        await ActivateAsync(admin, channel.Id);

        using var seller = CreateSellingClient(channel.Id);
        var cartId = await CheckoutHelper.CreateCartAsync(seller, Token);

        // Three, then two. Neither line exceeds the cap of four on its own, which is exactly the
        // case a per-line check would wave through.
        await CheckoutHelper.AddItemAsync(seller, cartId, _slotId, _ticketTypeId, 3, Token);

        using var response = await PostItemAsync(seller, cartId, quantity: 2);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ChannelErrors.OrderLimitExceeded.Code);
    }

    [Fact]
    public async Task AddItem_WithAHoldOverride_UsesTheChannelsDuration()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "QUICK", holdMinutesOverride: 2);
        await ActivateAsync(admin, channel.Id);

        using var seller = CreateSellingClient(channel.Id);
        var cartId = await CheckoutHelper.CreateCartAsync(seller, Token);
        await CheckoutHelper.AddItemAsync(seller, cartId, _slotId, _ticketTypeId, 1, Token);

        await using var context = _fixture.CreateContext(Tenant());
        var hold = await context.Holds.AsNoTracking()
            .Where(h => h.SlotId == _slotId && h.Status == HoldStatus.Active)
            .SingleAsync(Token);

        // The product's default is 10 minutes; this channel asked for 2.
        var minutes = (hold.ExpiresAt - hold.CreatedAt).TotalMinutes;
        minutes.ShouldBeInRange(1.5, 2.5);
    }

    [Fact]
    public async Task AddItem_WithNoChannelClaim_StillSells()
    {
        // The box office. Staff tokens carry no channel_id, so these sales are unchannelled --
        // the gap recorded in docs/progress.md. Pinned by a test because the alternative
        // readings are both worse: refusing them stops the box office selling, and inventing a
        // channel attributes sales to one nobody configured.
        using var staff = CreateClient(Roles.BoxOffice);

        var cartId = await CheckoutHelper.CreateCartAsync(staff, Token);
        await CheckoutHelper.AddItemAsync(staff, cartId, _slotId, _ticketTypeId, 1, Token);

        await using var context = _fixture.CreateContext(Tenant());
        var cart = await context.Carts.AsNoTracking().SingleAsync(c => c.Id == cartId, Token);

        cart.ChannelId.ShouldBeNull();
    }

    [Fact]
    public async Task CreateCart_WithAChannelClaimFromAnotherOrganization_IsNotFound()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "WEB");
        await ActivateAsync(admin, channel.Id);

        // A real channel id, presented by a token for a different tenant. 404 rather than 403:
        // saying "forbidden" would confirm the channel exists.
        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(),
                roles: [Roles.BoxOffice],
                channelId: channel.Id));

        using var response = await PostCartAsync(stranger);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ChannelErrors.NotFound.Code);
    }

    [Fact]
    public async Task Create_WithADuplicateCode_IsRefused()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        await CreateChannelAsync(admin, "WEB");

        using var response = await PostChannelAsync(admin, new CreateChannelRequest(
            "Another web store",

            // Lower case, to prove the uniqueness check compares the normalized form. Two
            // channels differing only in case would make a partner statement ambiguous.
            "web",
            ChannelType.Web));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ChannelErrors.CodeTaken.Code);
    }

    [Fact]
    public async Task Create_OnAccountWithoutAPartnerType_IsRefused()
    {
        using var admin = CreateClient(Roles.OrgAdmin);

        using var response = await PostChannelAsync(admin, new CreateChannelRequest(
            "Web store",
            "WEB",
            ChannelType.Web,
            ChannelPaymentMode.OnAccount));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ChannelErrors.OnAccountRequiresPartner.Code);
    }

    [Fact]
    public async Task Create_WithABlankName_Is422NotBadRequest()
    {
        using var admin = CreateClient(Roles.OrgAdmin);

        // The M5 lesson: [Required] on the DTO would make this a 400, where the error contract
        // says a well-formed request breaking a business rule is a 422.
        using var response = await PostChannelAsync(admin, new CreateChannelRequest(
            "   ",
            "WEB",
            ChannelType.Web));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ChannelErrors.NameRequired.Code);
    }

    [Fact]
    public async Task Update_WithAStaleETag_Is412()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "WEB");

        var stale = channel.ETag;
        await UpdateAsync(admin, channel.Id, channel.ETag, "Renamed once");

        using var response = await PutChannelAsync(admin, channel.Id, stale, "Renamed twice");

        response.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
    }

    [Fact]
    public async Task Update_WithNoIfMatch_Is428()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "WEB");

        using var response = await PutChannelAsync(admin, channel.Id, ifMatch: null, "Renamed");

        response.StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
    }

    [Fact]
    public async Task Get_ForAnotherOrganizationsChannel_IsNotFound()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "WEB");

        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(),
                roles: [Roles.OrgAdmin]));

        using var response = await stranger.GetAsync(
            new Uri($"/api/v1/channels/{channel.Id}", UriKind.Relative),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SetPartner_CanBeCorrectedUntilThePartnerHasCredentials()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "RESELL", ChannelType.Partner);
        var wrong = await CreatePartnerAsync(admin);
        var right = await CreatePartnerAsync(admin);

        channel = await SetPartnerAsync(admin, channel, wrong);
        channel = await SetPartnerAsync(admin, channel, right);
        channel.PartnerId.ShouldBe(right);

        using (var issued = await admin.PostAsync(
            new Uri($"/api/v1/partners/{right}/credentials", UriKind.Relative), null, Token))
        {
            issued.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        // Those credentials name this channel, so the partner would go on selling through it.
        using var response = await PutPartnerAsync(admin, channel.Id, channel.ETag, wrong);
        await ShouldBeProblemAsync(response, HttpStatusCode.Conflict, ChannelErrors.PartnerFixed.Code);
    }

    [Fact]
    public async Task SetPartner_AfterTheChannelHasSold_CannotMoveItsOrders()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "RESELL", ChannelType.Partner);
        await SetPartnerAsync(admin, channel, await CreatePartnerAsync(admin));
        await SetCatalogAsync(admin, channel.Id, ChannelCatalogMode.ListedOnly, [_productId]);
        await ActivateAsync(admin, channel.Id);

        using var seller = CreateSellingClient(channel.Id);
        var cart = await CheckoutHelper.CreateCartAsync(seller, Token);
        await CheckoutHelper.AddItemAsync(seller, cart, _slotId, _ticketTypeId, 1, Token);
        await CheckoutHelper.CheckoutAsync(seller, cart, Token);

        var current = await admin.GetTicketingJsonAsync<ChannelResponse>(
            $"/api/v1/channels/{channel.Id}", Token);

        using var response = await PutPartnerAsync(
            admin, channel.Id, current!.ETag, await CreatePartnerAsync(admin));

        await ShouldBeProblemAsync(response, HttpStatusCode.Conflict, ChannelErrors.PartnerFixed.Code);
    }

    [Fact]
    public async Task SetPartner_WhenThePartnerHasAnotherChannel_IsRefused()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var first = await CreateChannelAsync(admin, "ONE", ChannelType.Partner);
        var second = await CreateChannelAsync(admin, "TWO", ChannelType.Partner);
        var partner = await CreatePartnerAsync(admin);
        await SetPartnerAsync(admin, first, partner);

        using var response = await PutPartnerAsync(admin, second.Id, second.ETag, partner);

        await ShouldBeProblemAsync(
            response, HttpStatusCode.Conflict, ChannelErrors.PartnerHasChannel.Code);
    }

    [Fact]
    public async Task SetPartner_ToAnotherOrganizationsPartner_IsNotFound()
    {
        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(), roles: [Roles.OrgAdmin]));
        var theirs = await CreatePartnerAsync(stranger);

        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "RESELL", ChannelType.Partner);

        using var response = await PutPartnerAsync(admin, channel.Id, channel.ETag, theirs);
        await ShouldBeProblemAsync(response, HttpStatusCode.NotFound, PartnerErrors.NotFound.Code);

        var unchanged = await admin.GetTicketingJsonAsync<ChannelResponse>(
            $"/api/v1/channels/{channel.Id}", Token);
        unchanged!.PartnerId.ShouldBeNull();
    }

    [Fact]
    public async Task SetPartner_OnAWebChannel_Is422()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "WEB");

        using var response = await PutPartnerAsync(
            admin, channel.Id, channel.ETag, await CreatePartnerAsync(admin));

        await ShouldBeProblemAsync(
            response,
            HttpStatusCode.UnprocessableEntity,
            ChannelErrors.PartnerRequiresPartnerType.Code);
    }

    [Fact]
    public async Task SetPartner_NeedsTheCurrentETag()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var channel = await CreateChannelAsync(admin, "RESELL", ChannelType.Partner);
        var partner = await CreatePartnerAsync(admin);

        using var missing = await PutPartnerAsync(admin, channel.Id, ifMatch: null, partner);
        missing.StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        await SetPartnerAsync(admin, channel, partner);

        using var stale = await PutPartnerAsync(admin, channel.Id, channel.ETag, partner);
        stale.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
    }

    [Fact]
    public async Task Channels_RequireOrgAdmin()
    {
        // A ProductManager edits the catalogue; a channel decides what a reseller may sell and
        // on whose payment terms, which is the authority OrgAdmin holds (spec section 5).
        using var manager = CreateClient(Roles.ProductManager);

        using var response = await PostChannelAsync(manager, new CreateChannelRequest(
            "Web store", "WEB", ChannelType.Web));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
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

    /// <summary>A sales client confined to one channel, as a first-party app's token is.</summary>
    private HttpClient CreateSellingClient(Guid channelId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId,
                roles: [Roles.BoxOffice],
                channelId: channelId));

        return client;
    }

    private static async Task<ChannelResponse> CreateChannelAsync(
        HttpClient admin,
        string code,
        ChannelType type = ChannelType.Web,
        int salesWindowOffsetMinutes = 0,
        int? maxTicketsPerOrder = null,
        int? holdMinutesOverride = null)
    {
        using var response = await PostChannelAsync(admin, new CreateChannelRequest(
            $"Channel {code}",
            code,
            type,
            ChannelPaymentMode.Collected,
            CatalogMode: null,
            salesWindowOffsetMinutes,
            maxTicketsPerOrder,
            holdMinutesOverride));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<ChannelResponse>(Token))!;
    }

    private static Task<HttpResponseMessage> PostChannelAsync(
        HttpClient client,
        CreateChannelRequest body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/channels")
        {
            Content = JsonContent.Create(body),
        };

        return client.SendAsync(request, Token);
    }

    private static async Task UpdateAsync(HttpClient client, Guid id, string ifMatch, string name)
    {
        using var response = await PutChannelAsync(client, id, ifMatch, name);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static Task<HttpResponseMessage> PutChannelAsync(
        HttpClient client,
        Guid id,
        string? ifMatch,
        string name)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/channels/{id}")
        {
            Content = JsonContent.Create(
                new UpdateChannelRequest(
                    name,
                    ChannelPaymentMode.Collected,
                    SalesWindowOffsetMinutes: 0,
                    MaxTicketsPerOrder: null,
                    HoldMinutesOverride: null,
                    RateLimitTier: null)),
        };

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return client.SendAsync(request, Token);
    }

    private static async Task SetCatalogAsync(
        HttpClient client,
        Guid id,
        ChannelCatalogMode mode,
        IReadOnlyList<Guid> productIds)
    {
        var current = await client.GetAsync(
            new Uri($"/api/v1/channels/{id}", UriKind.Relative), Token);

        var channel = await current.Content.ReadTicketingJsonAsync<ChannelResponse>(Token);
        current.Dispose();

        using var response = await PutCatalogAsync(client, id, channel!.ETag, mode, productIds);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static Task<HttpResponseMessage> PutCatalogAsync(
        HttpClient client,
        Guid id,
        string ifMatch,
        ChannelCatalogMode mode,
        IReadOnlyList<Guid> productIds)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/channels/{id}/catalog")
        {
            Content = JsonContent.Create(
                new SetChannelCatalogRequest(mode, productIds)),
        };

        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);

        return client.SendAsync(request, Token);
    }

    private static async Task<Guid> CreatePartnerAsync(HttpClient admin)
    {
        using var response = await admin.PostAsJsonAsync(
            "/api/v1/partners",
            new CreatePartnerRequest(
                "Reseller Ltd", "ops@reseller.example", null, ChannelPaymentMode.Collected, 12m),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<PartnerResponse>(Token))!.Id;
    }

    private static async Task<ChannelResponse> SetPartnerAsync(
        HttpClient admin,
        ChannelResponse channel,
        Guid partnerId)
    {
        using var response = await PutPartnerAsync(admin, channel.Id, channel.ETag, partnerId);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content.ReadTicketingJsonAsync<ChannelResponse>(Token))!;
    }

    private static Task<HttpResponseMessage> PutPartnerAsync(
        HttpClient client,
        Guid id,
        string? ifMatch,
        Guid partnerId)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/channels/{id}/partner")
        {
            Content = JsonContent.Create(new SetChannelPartnerRequest(partnerId)),
        };

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return client.SendAsync(request, Token);
    }

    private static async Task ShouldBeProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code)
    {
        response.StatusCode.ShouldBe(status);
        (await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token))!.Code.ShouldBe(code);
    }

    private static async Task ActivateAsync(HttpClient client, Guid id) =>
        await PostStatusAsync(client, id, "activate");

    private static async Task SuspendAsync(HttpClient client, Guid id) =>
        await PostStatusAsync(client, id, "suspend");

    private static async Task PostStatusAsync(HttpClient client, Guid id, string action)
    {
        using var response = await client.PostAsync(
            new Uri($"/api/v1/channels/{id}/{action}", UriKind.Relative),
            content: null,
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static Task<HttpResponseMessage> PostCartAsync(HttpClient client)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/carts")
        {
            Content = JsonContent.Create(new CreateCartRequest()),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return client.SendAsync(request, Token);
    }

    private Task<HttpResponseMessage> PostItemAsync(
        HttpClient client,
        Guid cartId,
        int quantity,
        Guid? slotId = null,
        Guid? ticketTypeId = null)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/carts/{cartId}/items")
        {
            Content = JsonContent.Create(
                new AddCartItemRequest(
                    slotId ?? _slotId,
                    ticketTypeId ?? _ticketTypeId,
                    quantity)),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return client.SendAsync(request, Token);
    }

    /// <summary>
    /// Adds another slot to the seeded product, at a chosen time, with its own pool.
    /// </summary>
    /// <remarks>
    /// For the sales-window case, which needs the slot nearer than the channel's offset. Written
    /// against the shared product so the channel's catalogue still covers it.
    /// </remarks>
    private async Task<(Guid SlotId, Guid TicketTypeId)> SeedSlotAsync(DateTimeOffset startsAt)
    {
        await using var context = _fixture.CreateContext(Tenant());

        // Sales close when the slot starts, so the slot itself is still on sale and the only
        // thing that can refuse the basket is the channel's own offset -- which is the point.
        var slot = Slot.Create(
            _organizationId,
            _productId,
            startsAt,
            startsAt.AddHours(2),
            salesOpenAt: null,
            salesCloseAt: startsAt).Value;

        var pool = InventoryPool.Open(_organizationId, slot.Id, 100).Value;

        context.Slots.Add(slot);
        context.InventoryPools.Add(pool);

        await context.SaveChangesAsync(Token);

        return (slot.Id, _ticketTypeId);
    }

    private sealed record ProblemDocument(string? Code, int? Status);
}
