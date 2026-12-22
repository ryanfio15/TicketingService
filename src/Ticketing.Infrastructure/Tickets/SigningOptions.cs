using System.ComponentModel.DataAnnotations;

namespace Ticketing.Infrastructure.Tickets;

/// <summary>Barcode signing configuration (ADR 0008).</summary>
public sealed class SigningOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "Signing";

    /// <summary>
    /// The secret every organization's private signing key is wrapped under.
    /// </summary>
    /// <remarks>
    /// <para>
    /// From <c>dotnet user-secrets</c> locally and the environment in production, exactly like
    /// the Stripe keys. Never in <c>appsettings*.json</c> and never committed: it is the one
    /// secret that, together with a database copy, exposes every tenant's ability to mint
    /// admissions.
    /// </para>
    /// <para>
    /// Validated on start rather than at first use. A deployment with no master key can still
    /// sell tickets and only discovers the problem when somebody tries to display a barcode,
    /// which is both the worst moment and the hardest place to see why.
    /// </para>
    /// </remarks>
    [Required(AllowEmptyStrings = false)]
    [MinLength(32, ErrorMessage =
        "Signing:MasterKey must be at least 32 characters. Generate one with " +
        "[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).")]
    public string MasterKey { get; set; } = string.Empty;
}
