using Ticketing.Contracts;
using Ticketing.Store.Components;
using Ticketing.Store.Services;

var builder = WebApplication.CreateBuilder(args);

// Static server rendering only. Nothing on these pages needs a circuit or a download: a visitor
// reads what is on, picks a date, and the server renders each page. Interactivity is added when
// the basket arrives, and only to the components that need it.
builder.Services.AddRazorComponents();

builder.Services.AddSingleton(TimeProvider.System);

// ADR 0006: enums travel as names. The same options the server serialises with.
builder.Services.AddSingleton(TicketingJson.Options);

builder.Services
    .AddOptions<StoreOptions>()
    .BindConfiguration(StoreOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();

var store = builder.Configuration.GetSection(StoreOptions.SectionName).Get<StoreOptions>()
            ?? throw new InvalidOperationException(
                "The 'Store' configuration section is missing, so this storefront has no API to "
                + "read and no identity to read it with. See README.");

// Its own client, pointed at the identity provider rather than at the API, so the token request
// cannot end up carrying the token handler and calling itself.
builder.Services.AddHttpClient<ChannelTokenHandler>(client =>
    client.BaseAddress = new Uri(store.Authority.TrimEnd('/') + '/'));

builder.Services
    .AddHttpClient<StoreCatalog>(client => client.BaseAddress = new Uri(store.ApiBaseAddress))
    .AddHttpMessageHandler<ChannelTokenHandler>();

// The selling half (ADR 0032). The same channel credentials as the catalog: a basket's holds and
// its order belong to the web channel, which is what the token says.
builder.Services
    .AddHttpClient<StoreBasket>(client => client.BaseAddress = new Uri(store.ApiBaseAddress))
    .AddHttpMessageHandler<ChannelTokenHandler>();

// So a page can read and write the cart cookie. The only state this storefront keeps about a
// visitor is which cart is theirs.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<BasketCookie>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>();

await app.RunAsync().ConfigureAwait(false);
