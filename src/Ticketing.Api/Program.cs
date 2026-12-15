// Composition root. The full middleware pipeline (correlation ID, problem details, HSTS,
// authentication, rate limiting, authorization, versioning) is assembled in M1 step 5,
// in the order given by docs/design/phase1.md section 2.

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

var app = builder.Build();

app.UseHttpsRedirection();
app.UseAuthorization();
app.MapControllers();

await app.RunAsync().ConfigureAwait(false);

/// <summary>
/// Entry point, exposed as a public partial class so the integration tests can drive the real
/// application through <c>WebApplicationFactory&lt;Program&gt;</c> rather than a stubbed host.
/// Public rather than internal because xUnit test classes are public, and a public constructor
/// cannot take a less-accessible parameter type.
/// </summary>
public partial class Program;
