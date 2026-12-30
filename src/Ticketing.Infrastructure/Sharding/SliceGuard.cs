using Ticketing.Domain.Common;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>
/// The check that a shard owns what is being written (docs/design/phase2-scale-out.md section 4).
/// </summary>
/// <remarks>
/// The check reads the slice's row in <c>SliceOwnership</c> and keeps a shared lock on it until the
/// transaction ends. Moving a slice changes that row, so it waits for the writes that are running, and the
/// ones that come later see the change. EF Core's writes go through <see cref="SliceGuardInterceptor"/>.
/// Hand-written SQL has to contain one of these.
/// </remarks>
internal static class SliceGuard
{
    /// <summary>The SQL error number of a refusal.</summary>
    public const int Refused = 51_001;

    /// <summary>Checks the slice in <c>@Slice</c>. Goes right after <c>BEGIN TRANSACTION</c>.</summary>
    public const string Require = """
        IF @Slice > 1 AND NOT EXISTS (
            SELECT 1 FROM dbo.SliceOwnership WITH (HOLDLOCK)
            WHERE SliceId = @Slice AND State IN (N'Owned', N'Closing'))
            THROW 51001, N'The slice is moving to another shard.', 1;
        """;

    /// <summary>
    /// Ends a sweep over all slices with the result 0 while one of them is frozen. A sweep does not know
    /// beforehand which slices it will change, and a freeze lasts seconds.
    /// </summary>
    public const string SkipWhileFrozen = """
        IF EXISTS (SELECT 1 FROM dbo.SliceOwnership WITH (TABLOCK, HOLDLOCK) WHERE State = N'Frozen')
        BEGIN
            ROLLBACK TRANSACTION;
            SELECT 0;
            RETURN;
        END
        """;

    /// <summary>The value for <c>@Slice</c>.</summary>
    /// <param name="id">An id of the row being changed, or of one beside it.</param>
    /// <returns>The slice number.</returns>
    public static int SliceOf(Guid id) => RoutedId.SliceOf(id);
}
