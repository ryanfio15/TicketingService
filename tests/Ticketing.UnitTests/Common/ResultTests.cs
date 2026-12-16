using Ticketing.Domain.Common;

namespace Ticketing.UnitTests.Common;

[Trait("Category", "Unit")]
public sealed class ResultTests
{
    private static readonly Error SampleError = new("SAMPLE_ERROR", "Something expected went wrong.");

    [Fact]
    public void Success_HasNoError()
    {
        var result = Result.Success();

        result.IsSuccess.ShouldBeTrue();
        result.IsFailure.ShouldBeFalse();
        result.Error.ShouldBe(Error.None);
    }

    [Fact]
    public void Failure_CarriesTheError()
    {
        var result = Result.Failure(SampleError);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("SAMPLE_ERROR");
    }

    [Fact]
    public void GenericSuccess_ExposesValue()
    {
        var result = Result<int>.Success(42);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(42);
    }

    [Fact]
    public void GenericFailure_ReadingValue_Throws()
    {
        // Reading the value of a failed result is a bug, not an expected failure, so it must
        // throw rather than hand back a default that silently propagates.
        var result = Result<int>.Failure(SampleError);

        var exception = Should.Throw<InvalidOperationException>(() => result.Value);
        exception.Message.ShouldContain("SAMPLE_ERROR");
    }

    [Fact]
    public void ImplicitConversion_FromValue_ProducesSuccess()
    {
        Result<string> result = "hello";

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe("hello");
    }

    [Fact]
    public void Equality_TwoSuccessesWithSameValue_AreEqual()
    {
        Result<int>.Success(1).ShouldBe(Result<int>.Success(1));
    }

    [Fact]
    public void Equality_SuccessAndFailure_AreNotEqual()
    {
        Result<int>.Success(1).ShouldNotBe(Result<int>.Failure(SampleError));
    }

    [Fact]
    public void Failure_WithNullError_Throws()
    {
        Should.Throw<ArgumentNullException>(() => Result.Failure(null!));
    }
}
