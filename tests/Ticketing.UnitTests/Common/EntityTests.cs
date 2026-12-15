using Ticketing.Domain.Common;

namespace Ticketing.UnitTests.Common;

[Trait("Category", "Unit")]
public sealed class EntityTests
{
    private sealed class SampleEntity(Guid id) : Entity(id);

    private sealed class OtherEntity(Guid id) : Entity(id);

    [Fact]
    public void NewId_ProducesVersion7Guid()
    {
        var id = Entity.NewId();

        // Version is the high nibble of byte 7 in the RFC 9562 layout.
        id.ToString()[14].ShouldBe('7');
    }

    [Fact]
    public void NewId_GeneratedInSequence_HasNonDecreasingTimestamp()
    {
        // The reason for v7 over v4: the first 48 bits are a big-endian Unix millisecond
        // timestamp, so ids generated later never sort before earlier ones.
        //
        // Note what this does NOT assert. Guid.CompareTo does not compare bytes in RFC order,
        // and SQL Server's uniqueidentifier ordering is different again, so neither
        // `ids.OrderBy(id => id)` nor a clustered index on this column reflects creation
        // order. See docs/progress.md for how that is handled in the schema.
        var ids = Enumerable.Range(0, 200).Select(_ => Entity.NewId()).ToArray();

        var timestamps = ids
            .Select(id => id.ToByteArray(bigEndian: true).AsSpan(0, 6).ToArray())
            .Select(bytes => ((long)bytes[0] << 40) | ((long)bytes[1] << 32) | ((long)bytes[2] << 24)
                             | ((long)bytes[3] << 16) | ((long)bytes[4] << 8) | bytes[5])
            .ToArray();

        timestamps.ShouldBe(timestamps.Order().ToArray());
    }

    [Fact]
    public void NewId_SetsVersionAndVariantBits()
    {
        var bytes = Entity.NewId().ToByteArray(bigEndian: true);

        (bytes[6] >> 4).ShouldBe(7);           // version 7
        (bytes[8] >> 6).ShouldBe(0b10);        // RFC 9562 variant
    }

    [Fact]
    public void Equality_SameIdSameType_AreEqual()
    {
        var id = Entity.NewId();

        new SampleEntity(id).ShouldBe(new SampleEntity(id));
    }

    [Fact]
    public void Equality_SameIdDifferentType_AreNotEqual()
    {
        var id = Entity.NewId();

        new SampleEntity(id).Equals(new OtherEntity(id)).ShouldBeFalse();
    }

    [Fact]
    public void Equality_DifferentIds_AreNotEqual()
    {
        new SampleEntity(Entity.NewId()).ShouldNotBe(new SampleEntity(Entity.NewId()));
    }

    [Fact]
    public void Equality_NullComparison_IsFalse()
    {
        var entity = new SampleEntity(Entity.NewId());

        (entity == null).ShouldBeFalse();
        entity.Equals(null).ShouldBeFalse();
    }

    [Fact]
    public void Construction_WithEmptyId_Throws()
    {
        Should.Throw<ArgumentException>(() => new SampleEntity(Guid.Empty));
    }

    [Fact]
    public void GetHashCode_MatchesForEqualEntities()
    {
        var id = Entity.NewId();

        new SampleEntity(id).GetHashCode().ShouldBe(new SampleEntity(id).GetHashCode());
    }
}
