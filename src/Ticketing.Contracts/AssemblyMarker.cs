namespace Ticketing.Contracts;

/// <summary>
/// Stable type for locating this assembly from tests, so none of them has to hard-code an
/// assembly name string.
/// </summary>
/// <remarks>
/// Added because <c>ErrorCatalogTests</c> has to scan this assembly: a contract type may declare
/// an <c>Error</c> about its own wire format — <see cref="MoneyFormatErrors.AmountInvalid"/> is
/// raised when an amount is not a plain decimal — and such an error reaches an HTTP response just
/// as a domain rule does, so it needs a deliberate status code too.
/// </remarks>
public sealed class AssemblyMarker;
