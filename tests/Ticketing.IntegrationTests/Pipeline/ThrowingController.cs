using Microsoft.AspNetCore.Mvc;

namespace Ticketing.IntegrationTests.Pipeline;

/// <summary>
/// A controller that exists only in the test assembly, registered as an application part by
/// the tests that need it. Keeping it here rather than behind an environment check in the Api
/// project means there is no way for it to reach a deployed build.
/// </summary>
[ApiController]
[Route("test-only")]
public sealed class ThrowingController : ControllerBase
{
    /// <summary>Throws, to exercise the global exception handler.</summary>
    /// <returns>Never returns.</returns>
    [HttpGet("throw")]
#pragma warning disable CA1822 // An action method must be an instance member to be routable.
    public IActionResult Throw() =>
        throw new InvalidOperationException(
            "Boom. SuperSecretConnectionString=Server=db;Password=hunter2");
#pragma warning restore CA1822
}
