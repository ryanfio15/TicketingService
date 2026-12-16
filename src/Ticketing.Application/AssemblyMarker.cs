namespace Ticketing.Application;

/// <summary>
/// Stable type for locating this assembly from tests and DI registration, so neither has to
/// hard-code an assembly name string. FluentValidation validator scanning uses it too.
/// </summary>
public sealed class AssemblyMarker;
