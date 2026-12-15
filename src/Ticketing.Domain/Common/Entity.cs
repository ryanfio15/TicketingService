namespace Ticketing.Domain.Common;

/// <summary>
/// Base class for anything with its own identity and lifecycle. Identity is the
/// <see cref="Id"/> alone, so two instances loaded separately compare equal.
/// </summary>
public abstract class Entity : IEquatable<Entity>
{
    /// <param name="id">The entity's identity. Must not be empty.</param>
    protected Entity(Guid id)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Entity id must not be empty.", nameof(id));
        }

        Id = id;
    }

    /// <summary>Required by EF Core for materialisation. Not for application code.</summary>
    protected Entity()
    {
    }

    /// <summary>
    /// Identity. A UUID version 7, so ids are time-ordered and inserts do not fragment the
    /// clustered index, while still not being guessable like a sequence (CLAUDE.md).
    /// </summary>
    public Guid Id { get; protected set; }

    /// <summary>Creates a new time-ordered identifier.</summary>
    /// <returns>A UUID version 7.</returns>
    public static Guid NewId() => Guid.CreateVersion7();

    /// <inheritdoc />
    public bool Equals(Entity? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        // Compare the runtime type so a Venue and an Organization with the same id are not
        // equal, but tolerate EF Core proxies by allowing either side to be a subclass.
        if (!GetType().IsInstanceOfType(other) && !other.GetType().IsInstanceOfType(this))
        {
            return false;
        }

        return Id != Guid.Empty && Id == other.Id;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Entity entity && Equals(entity);

    /// <inheritdoc />
    public override int GetHashCode() => Id.GetHashCode();

    /// <summary>Equality operator.</summary>
    public static bool operator ==(Entity? left, Entity? right) =>
        left is null ? right is null : left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(Entity? left, Entity? right) => !(left == right);
}

/// <summary>
/// An entity that is the entry point to a consistency boundary. Repositories are defined per
/// aggregate root, and a transaction changes one root at a time wherever practical.
/// </summary>
public abstract class AggregateRoot : Entity
{
    /// <param name="id">The aggregate's identity.</param>
    protected AggregateRoot(Guid id) : base(id)
    {
    }

    /// <summary>Required by EF Core for materialisation.</summary>
    protected AggregateRoot()
    {
    }

    /// <summary>
    /// Optimistic concurrency token, mapped to SQL Server's <c>rowversion</c>. Surfaced to
    /// clients as an <c>ETag</c> and required back in <c>If-Match</c> on admin edits
    /// (docs/design/phase1.md section 4).
    /// </summary>
    public byte[]? RowVersion { get; protected set; }
}
