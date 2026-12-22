using Microsoft.EntityFrameworkCore;
using Ticketing.Domain.Channels;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Channels;

/// <summary>
/// That a channel's catalogue survives a round trip to SQL Server.
/// </summary>
/// <remarks>
/// Separate from the flow tests because the owned collection is the part most likely to be
/// mapped wrongly, and a flow test reports that as a refused basket several layers away from
/// the cause.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ChannelPersistenceTests
{
    private readonly DatabaseFixture _fixture;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    public ChannelPersistenceTests(DatabaseFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task SetCatalog_PersistsTheListedProducts()
    {
        var productId = Guid.CreateVersion7();
        var channelId = await InsertChannelAsync();

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var channel = await context.Channels.SingleAsync(c => c.Id == channelId, Token);

            channel.SetCatalog(ChannelCatalogMode.ListedOnly, [productId]).IsSuccess.ShouldBeTrue();

            await context.SaveChangesAsync(Token);
        }

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var rows = await context.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM ChannelCatalogEntries WHERE ChannelId = {channelId}")
                .SingleAsync(Token);

            rows.ShouldBe(1, "the row reached the table");

            var reloaded = await context.Channels.AsNoTracking()
                .SingleAsync(c => c.Id == channelId, Token);

            reloaded.CatalogMode.ShouldBe(ChannelCatalogMode.ListedOnly);
            reloaded.Catalog.Select(e => e.ProductId).ShouldContain(productId);
            reloaded.MaySell(productId).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task SetCatalog_ReplacingTheSet_RemovesWhatIsNoLongerListed()
    {
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        var channelId = await InsertChannelAsync();

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var channel = await context.Channels.SingleAsync(c => c.Id == channelId, Token);
            channel.SetCatalog(ChannelCatalogMode.ListedOnly, [first, second]);
            await context.SaveChangesAsync(Token);
        }

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var channel = await context.Channels.SingleAsync(c => c.Id == channelId, Token);
            channel.SetCatalog(ChannelCatalogMode.ListedOnly, [second]);
            await context.SaveChangesAsync(Token);
        }

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var reloaded = await context.Channels.AsNoTracking()
                .SingleAsync(c => c.Id == channelId, Token);

            // Withdrawing a product has to actually delete the row, or the channel keeps selling
            // something an operator believes they revoked.
            reloaded.Catalog.Count.ShouldBe(1);
            reloaded.MaySell(first).ShouldBeFalse();
            reloaded.MaySell(second).ShouldBeTrue();
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private async Task<Guid> InsertChannelAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        var channel = Channel.Create(
            _organizationId,
            "Partner channel",
            $"P{Guid.NewGuid():N}"[..16],
            ChannelType.Partner,
            ChannelPaymentMode.Collected,
            ChannelCatalogMode.ListedOnly).Value;

        context.Channels.Add(channel);
        await context.SaveChangesAsync(Token);

        return channel.Id;
    }
}
