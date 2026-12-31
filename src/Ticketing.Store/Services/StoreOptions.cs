using System.ComponentModel.DataAnnotations;

namespace Ticketing.Store.Services;

/// <summary>
/// What this storefront needs to reach the API on a visitor's behalf (ADR 0029).
/// </summary>
public sealed class StoreOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Store";

    /// <summary>Where the API is.</summary>
    [Required]
    [Url]
    public string ApiBaseAddress { get; init; } = string.Empty;

    /// <summary>The OpenID Connect issuer that issues this storefront's tokens.</summary>
    [Required]
    [Url]
    public string Authority { get; init; } = string.Empty;

    /// <summary>The confidential client this storefront sells as.</summary>
    /// <remarks>
    /// Its <c>channel_id</c> claim is what makes a sale belong to the web channel rather than to a
    /// partner, so this is a selling identity and not merely a reader.
    /// </remarks>
    [Required]
    public string ClientId { get; init; } = string.Empty;

    /// <summary>That client's secret.</summary>
    /// <remarks>
    /// Never in <c>appsettings.json</c>. <c>dotnet user-secrets</c> locally and the environment in
    /// deployment, as CLAUDE.md requires of every secret. A storefront with this value committed
    /// is a storefront anybody can sell through.
    /// </remarks>
    [Required]
    public string ClientSecret { get; init; } = string.Empty;
}
