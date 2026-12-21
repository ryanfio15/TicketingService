using Shouldly;
using Ticketing.Domain.Tickets;

namespace Ticketing.UnitTests.Tickets;

/// <summary>The admission code's shape and unguessability (docs/design/phase1.md section 10).</summary>
[Trait("Category", "Unit")]
public sealed class TicketCodeTests
{
    [Fact]
    public void Create_ProducesTwentySixBase32Characters()
    {
        // 128 bits in Base32 is 25.6 characters, so 26 with the last carrying the remainder.
        // Fixed width matters: the barcode payload and the unique index both assume it.
        var code = TicketCode.Create();

        code.Value.Length.ShouldBe(TicketCode.Length);
        code.Value.ShouldMatch("^[A-Z2-7]{26}$");
    }

    [Fact]
    public void Create_DoesNotRepeat()
    {
        // Not a statistical test of the generator -- that is RandomNumberGenerator's job. This
        // catches the mistake of seeding once, or of deriving the code from a sequence or an id,
        // which spec section 10 forbids outright.
        var codes = Enumerable.Range(0, 1_000).Select(_ => TicketCode.Create().Value).ToList();

        codes.Distinct(StringComparer.Ordinal).Count().ShouldBe(codes.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("TOOSHORT")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAA1")]
    public void From_WithSomethingThatIsNotACode_Fails(string candidate)
    {
        // The scanner posts whatever it read. A malformed code is a normal rejection, not an
        // exception, so parsing has to answer with a Result and never throw. "1" is excluded
        // deliberately: Base32's alphabet omits it to avoid confusion with I.
        var result = TicketCode.From(candidate);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(TicketErrors.CodeMalformed.Code);
    }

    [Fact]
    public void From_IsCaseInsensitiveAndNormalisesToUpper()
    {
        // A gate device may uppercase or not, and a human reading a code off a printout will
        // type whatever. The stored form is upper, so comparison stays ordinal.
        var code = TicketCode.Create();

        var parsed = TicketCode.From(code.Value.ToLowerInvariant());

        parsed.IsSuccess.ShouldBeTrue();
        parsed.Value.Value.ShouldBe(code.Value);
    }

    [Fact]
    public void From_ARoundTrippedCode_Succeeds()
    {
        var code = TicketCode.Create();

        TicketCode.From(code.Value).Value.ShouldBe(code);
    }
}
