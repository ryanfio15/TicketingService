using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ticketing.Api.Serialization;

/// <summary>
/// The single definition of this API's JSON shape, so the server and anything that deserialises
/// its responses cannot disagree.
/// </summary>
/// <remarks>
/// Enums travel as names, not numbers (ADR 0006). The default would send
/// <c>"status": 2</c>, which forces every client to keep its own copy of the numbering and
/// silently changes meaning if a member is ever inserted. <see cref="JsonStringEnumConverter"/>
/// still accepts numbers on the way in, so a client written against the old shape keeps working.
/// </remarks>
public static class TicketingJson
{
    /// <summary>Options matching what the API serialises and accepts.</summary>
    public static JsonSerializerOptions Options { get; } = Create();

    /// <summary>Builds a fresh, unfrozen copy, for a host that needs to configure its own.</summary>
    /// <returns>Options equivalent to <see cref="Options"/>.</returns>
    public static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());

        return options;
    }
}
