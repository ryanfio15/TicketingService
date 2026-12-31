using System.Diagnostics.Metrics;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Abstractions;
using Ticketing.Contracts;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Observability;

/// <summary>
/// That the section 13 business metrics are actually recorded.
/// </summary>
/// <remarks>
/// Worth testing rather than assuming, because a metric that is never emitted fails completely
/// silently: the dashboard shows a flat line, which is indistinguishable from nothing happening.
/// The sold-out rate in particular is a ratio of two counters, and if only one of them is wired
/// the figure is not merely missing but wrong.
///
/// Collected with a real <see cref="MeterListener"/> against the host's own meter, so what is
/// asserted is what an exporter would see.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class MetricsTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _slotId;
    private Guid _ticketTypeId;

    public MetricsTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        var seeded = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token, capacity: 2);

        _slotId = seeded.SlotId;
        _ticketTypeId = seeded.TicketTypeId;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task PlacingAHold_RecordsItAgainstHoldsPlaced()
    {
        using var collected = new CollectedMetrics("ticketing.holds.placed");

        using var buyer = CreateClient(Roles.BoxOffice);
        var cart = await CheckoutHelper.CreateCartAsync(buyer, Token);
        await CheckoutHelper.AddItemAsync(buyer, cart, _slotId, _ticketTypeId, 2, Token);

        collected.Total().ShouldBe(2, "the counter records units, not calls");
    }

    [Fact]
    public async Task ASoldOutSlot_RecordsARefusalTaggedInsufficient()
    {
        // The slot holds two units and the first cart takes both.
        using var first = CreateClient(Roles.BoxOffice);
        var firstCart = await CheckoutHelper.CreateCartAsync(first, Token);
        await CheckoutHelper.AddItemAsync(first, firstCart, _slotId, _ticketTypeId, 2, Token);

        using var collected = new CollectedMetrics("ticketing.holds.refused");

        using var second = CreateClient(Roles.BoxOffice);
        var secondCart = await CheckoutHelper.CreateCartAsync(second, Token);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/carts/{secondCart}/items")
        {
            Content = System.Net.Http.Json.JsonContent.Create(
                new AddCartItemRequest(_slotId, _ticketTypeId, 1)),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        using var response = await second.SendAsync(request, Token);

        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.Conflict);

        // The tag is what makes the spec section 13 sold-out rate answerable: a single refused
        // counter could not tell a sold-out slot from a misconfigured ticket type.
        collected.Total("insufficient").ShouldBe(1);
    }

    [Fact]
    public void EveryBusinessInstrument_IsCreatedByTheHost()
    {
        // Guards against an instrument being renamed or dropped and nobody noticing until a
        // dashboard quietly stops drawing. Creating the type is enough: the instruments are built
        // in its constructor.
        using var scope = _factory.Services.CreateScope();

        var instruments = new List<string>();

        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == TicketingMetrics.MeterName)
                {
                    instruments.Add(instrument.Name);
                }
            },
        };

        listener.Start();

        _ = scope.ServiceProvider.GetRequiredService<TicketingMetrics>();

        instruments.ShouldBe(
            [
                "ticketing.holds.placed",
                "ticketing.holds.refused",
                "ticketing.orders.confirmed",
                "ticketing.payments.failed",
                "ticketing.refunds",
                "ticketing.redemptions",
                "ticketing.webhooks.deliveries",
            ],
            ignoreOrder: true);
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

    /// <summary>Collects one instrument's measurements while it is alive.</summary>
    private sealed class CollectedMetrics : IDisposable
    {
        private readonly MeterListener _listener;
        private readonly List<(long Value, string? Tag)> _measurements = [];
        private readonly Lock _gate = new();

        public CollectedMetrics(string instrumentName)
        {
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == TicketingMetrics.MeterName
                        && instrument.Name == instrumentName)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                },
            };

            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
            {
                string? tag = null;

                foreach (var pair in tags)
                {
                    tag = pair.Value?.ToString();
                }

                lock (_gate)
                {
                    _measurements.Add((value, tag));
                }
            });

            _listener.Start();
        }

        /// <summary>The summed value, optionally for one tag only.</summary>
        public long Total(string? tag = null)
        {
            lock (_gate)
            {
                return _measurements
                    .Where(m => tag is null || m.Tag == tag)
                    .Sum(m => m.Value);
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
