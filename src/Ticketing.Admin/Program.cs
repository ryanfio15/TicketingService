using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Ticketing.Admin;
using Ticketing.Admin.Services;
using Ticketing.Contracts;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

var api = builder.Configuration["Api:BaseAddress"]
          ?? throw new InvalidOperationException(
              "Api:BaseAddress is not configured in wwwroot/appsettings.json, so this "
              + "application has no API to talk to.");

// Authorization code flow with PKCE against Keycloak. Nothing here is a secret: the client id
// and authority are public by design, and a public client holds no secret at all, which is why
// PKCE exists. The realm declares ticketing-web with pkce.code.challenge.method S256.
builder.Services.AddOidcAuthentication(options =>
{
    builder.Configuration.Bind("Oidc", options.ProviderOptions);

    // Keycloak puts realm roles in a "roles" claim through the realm-roles-as-roles-claim
    // mapper, and the API's authorization policies read that same claim name. Telling the
    // client the same thing means an <AuthorizeView Roles="OrgAdmin"> here agrees with what the
    // API will decide, rather than showing a screen whose every call then returns 403.
    options.UserOptions.RoleClaim = "roles";
});

// The token-attaching client, built by hand rather than through AddHttpClient. In a browser
// there is no connection pool to share and no socket exhaustion to avoid, so IHttpClientFactory
// would buy nothing here and cost a package; what matters is that the handler chain is assembled
// exactly once and that nothing else can send a request without it.
builder.Services.AddScoped(sp =>
{
    // Constructed rather than resolved. AuthorizationMessageHandler is registered as a service,
    // but a DelegatingHandler may have its InnerHandler set once only, so resolving a shared one
    // and assigning to it throws the moment a second scope does the same.
    //
    // ConfigureHandler's allowed-URL list is what stops the access token being attached to a
    // request to anywhere else. Without it the handler would send an organization's bearer token
    // to whatever host a URL happened to name; with it, it refuses instead.
    var authorization = new AuthorizationMessageHandler(
            sp.GetRequiredService<IAccessTokenProvider>(),
            sp.GetRequiredService<NavigationManager>())
        .ConfigureHandler(authorizedUrls: [api]);

    // The factory would normally supply this. HttpClientHandler in WebAssembly is the browser's
    // own fetch; without an inner handler the first request throws.
    authorization.InnerHandler = new HttpClientHandler();

    var client = new HttpClient(authorization) { BaseAddress = new Uri(api) };
    client.DefaultRequestHeaders.Add("Accept", "application/json");

    // ADR 0006: enums travel as names. Shared with the server rather than redeclared, so a new
    // enum member cannot mean one thing here and another there.
    return new TicketingApi(client, TicketingJson.Options);
});

await builder.Build().RunAsync().ConfigureAwait(false);
