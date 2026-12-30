namespace Ticketing.Infrastructure.Sharding;

/// <summary>A test stopped a move as if the process had been killed, so nothing is tidied up.</summary>
internal sealed class SliceMoveKilledException : Exception
{
    /// <summary>Creates the exception.</summary>
    public SliceMoveKilledException() : base("The process was stopped here.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What happened.</param>
    public SliceMoveKilledException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with its cause.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The cause.</param>
    public SliceMoveKilledException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
