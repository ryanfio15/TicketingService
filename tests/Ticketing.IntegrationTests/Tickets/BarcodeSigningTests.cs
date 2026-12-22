using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Tickets;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Tickets;

/// <summary>
/// Barcode signing and verification (ADR 0008, docs/design/phase1.md section 10).
/// </summary>
/// <remarks>
/// Driven against real SQL because the key material lives there, wrapped. Verification is the
/// part that has to be right: it is the only thing standing between a forged QR and an offline
/// gate that cannot consult anything else.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class BarcodeSigningTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    public BarcodeSigningTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory
        {
            TenantOverride = new TestTenantContext(),
        };

        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync()
    {
        _factory.TenantOverride!.OrganizationId = _organizationId;

        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task ARoundTrippedToken_VerifiesAndCarriesThePayload()
    {
        var payload = PayloadFor(version: 1);

        var token = await SignAsync(payload);
        var verified = await VerifyAsync(token);

        verified.IsSuccess.ShouldBeTrue();
        verified.Value.ShouldBe(payload);
    }

    [Fact]
    public async Task SigningTwice_ReusesTheOrganizationsKey()
    {
        // The key is generated on first use, so the second signature must not create a second
        // active key -- two actives would make "which one signs now" ambiguous.
        await SignAsync(PayloadFor(version: 1));
        await SignAsync(PayloadFor(version: 2));

        await using var context = _fixture.CreateContext(Tenant());

        var keys = await context.OrganizationSigningKeys
            .AsNoTracking()
            .Where(k => k.OrganizationId == _organizationId)
            .ToListAsync(Token);

        keys.Count.ShouldBe(1);
        keys[0].IsActive.ShouldBeTrue();
    }

    [Fact]
    public async Task ATamperedPayload_DoesNotVerify()
    {
        // The whole point. If a payload can be edited and still verify, a buyer can extend their
        // own validity window or point a ticket at a different slot.
        var token = await SignAsync(PayloadFor(version: 1));
        var parts = token.Split('.');

        var body = Convert.FromBase64String(Pad(parts[2]));
        body[^1] ^= 0xFF;

        var tampered = string.Join(
            '.', parts[0], parts[1], Unpad(Convert.ToBase64String(body)), parts[3]);

        (await VerifyAsync(tampered)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task ASignatureFromAnotherOrganizationsKey_DoesNotVerify()
    {
        // Per-organization keys are the reason ADR 0008 chose them over one service key: a
        // payload signed by tenant A must not verify as tenant B's, even though the body says so.
        var payload = PayloadFor(version: 1);
        var mine = await SignAsync(payload);

        _factory.TenantOverride!.OrganizationId = Guid.CreateVersion7();
        var theirs = await SignAsync(payload);
        _factory.TenantOverride!.OrganizationId = _organizationId;

        var mineParts = mine.Split('.');
        var theirParts = theirs.Split('.');

        // My key id, their signature.
        var forged = string.Join(
            '.', mineParts[0], mineParts[1], mineParts[2], theirParts[3]);

        (await VerifyAsync(forged)).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-token")]
    [InlineData("T1.key.body")]
    [InlineData("XX.key.body.signature")]
    [InlineData("T1.key.!!!!.!!!!")]
    public async Task Rubbish_IsRejectedWithoutThrowing(string candidate)
    {
        // A gate posts whatever it scanned, including a QR from a car park or a supermarket.
        // Rejection has to be an ordinary answer, never an exception.
        var verified = await VerifyAsync(candidate);

        verified.IsFailure.ShouldBeTrue();
        verified.Error.Code.ShouldBe(TicketErrors.BarcodeInvalid.Code);
    }

    [Fact]
    public async Task AnUnknownKeyId_IsRejected()
    {
        var token = await SignAsync(PayloadFor(version: 1));
        var parts = token.Split('.');

        var unknown = string.Join('.', parts[0], "notarealkeyid", parts[2], parts[3]);

        (await VerifyAsync(unknown)).IsFailure.ShouldBeTrue();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private static string Pad(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');

        return padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
    }

    private static string Unpad(string value) =>
        value.TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static BarcodePayload PayloadFor(int version) => new(
        Guid.CreateVersion7(),
        Guid.CreateVersion7(),
        new DateTimeOffset(2027, 6, 1, 18, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2027, 6, 1, 23, 0, 0, TimeSpan.Zero),
        version);

    private async Task<string> SignAsync(BarcodePayload payload)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var signer = scope.ServiceProvider.GetRequiredService<ITicketSigner>();

        var organizationId = _factory.TenantOverride!.OrganizationId;

        return await signer.SignAsync(organizationId, payload, Token);
    }

    private async Task<Ticketing.Domain.Common.Result<BarcodePayload>> VerifyAsync(string? token)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var signer = scope.ServiceProvider.GetRequiredService<ITicketSigner>();

        return await signer.VerifyAsync(token, Token);
    }
}
