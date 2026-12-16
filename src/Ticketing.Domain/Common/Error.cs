namespace Ticketing.Domain.Common;

/// <summary>
/// An expected business failure. <see cref="Code"/> is the stable, machine-readable value that
/// reaches clients as the <c>code</c> field of an RFC 9457 problem document, so it is part of
/// the public API contract and must not be renamed without a version bump.
/// </summary>
/// <param name="Code">Stable screaming-snake-case identifier, e.g. <c>INVENTORY_INSUFFICIENT</c>.</param>
/// <param name="Message">Human-readable detail. Safe to show to an operator; never contains secrets.</param>
public sealed record Error(string Code, string Message)
{
    /// <summary>The absence of an error. Used by successful results.</summary>
    public static readonly Error None = new(string.Empty, string.Empty);
}
