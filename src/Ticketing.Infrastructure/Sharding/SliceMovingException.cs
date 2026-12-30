using Microsoft.Data.SqlClient;
using Ticketing.Domain.Common;
using Ticketing.Domain.Sharding;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>An event is moving to another shard, or has just moved. Trying again soon works.</summary>
/// <remarks>
/// An exception rather than a <see cref="Result"/>: it can happen at any write, and no use case can do
/// anything about it.
/// </remarks>
public sealed class SliceMovingException : Exception
{
    /// <summary>Creates the exception.</summary>
    public SliceMovingException() : base(SliceErrors.Moving.Message)
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What happened.</param>
    public SliceMovingException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with its cause.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The cause.</param>
    public SliceMovingException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>Whether a failure means this, however deeply EF Core has wrapped it.</summary>
    /// <param name="exception">The failure.</param>
    /// <returns><see langword="true"/> when the shard refused because of a move.</returns>
    public static bool IsCauseOf(Exception? exception)
    {
        for (var cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is SliceMovingException or SqlException { Number: SliceGuard.Refused })
            {
                return true;
            }
        }

        return false;
    }
}
