using Ticketing.Application.Sharding.Planning;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>How busy a slice is, and will be.</summary>
/// <param name="OrdersPerSecond">Its new orders in the last minutes.</param>
/// <param name="Openings">Its sales openings, from the last hour on.</param>
public sealed record SliceLoad(double OrdersPerSecond, IReadOnlyList<PlannedOpening> Openings);
