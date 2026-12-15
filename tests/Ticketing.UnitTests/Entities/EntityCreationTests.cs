using Microsoft.Extensions.Time.Testing;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Common;
using Ticketing.Domain.Idempotency;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Organizations;
using Ticketing.Domain.Venues;

namespace Ticketing.UnitTests.Entities;

[Trait("Category", "Unit")]
public sealed class OrganizationTests
{
    [Fact]
    public void Create_ValidName_ProducesActiveOrganization()
    {
        var result = Organization.Create("Gateway Gardens");

        result.IsSuccess.ShouldBeTrue();
        result.Value.Name.ShouldBe("Gateway Gardens");
        result.Value.Status.ShouldBe(OrganizationStatus.Active);
        result.Value.Id.ShouldNotBe(Guid.Empty);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_BlankName_Fails(string? name)
    {
        Organization.Create(name).Error.ShouldBe(OrganizationErrors.NameRequired);
    }

    [Fact]
    public void Create_NameOverTwoHundredCharacters_Fails()
    {
        Organization.Create(new string('a', 201)).Error.ShouldBe(OrganizationErrors.NameRequired);
    }

    [Fact]
    public void Suspend_ThenActivate_RoundTripsStatus()
    {
        var org = Organization.Create("Gateway Gardens").Value;

        org.Suspend();
        org.Status.ShouldBe(OrganizationStatus.Suspended);

        org.Activate();
        org.Status.ShouldBe(OrganizationStatus.Active);
    }
}

[Trait("Category", "Unit")]
public sealed class VenueTests
{
    private static readonly Guid OrgId = Entity.NewId();

    [Fact]
    public void Create_ValidInput_Succeeds()
    {
        var result = Venue.Create(OrgId, "Main Hall", "America/New_York", 500);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Name.ShouldBe("Main Hall");
        result.Value.TimeZoneId.ShouldBe("America/New_York");
        result.Value.MaxCapacity.ShouldBe(500);
        result.Value.OrganizationId.ShouldBe(OrgId);
    }

    [Fact]
    public void Create_EmptyOrganization_Fails()
    {
        Venue.Create(Guid.Empty, "Main Hall", "America/New_York", 500)
            .Error.ShouldBe(VenueErrors.OrganizationRequired);
    }

    [Fact]
    public void Create_UnknownTimeZone_Fails()
    {
        Venue.Create(OrgId, "Main Hall", "Mars/Olympus_Mons", 500)
            .Error.ShouldBe(VenueErrors.TimeZoneInvalid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Create_NonPositiveCapacity_Fails(int capacity)
    {
        Venue.Create(OrgId, "Main Hall", "America/New_York", capacity)
            .Error.ShouldBe(VenueErrors.CapacityInvalid);
    }

    [Fact]
    public void ChangeMaxCapacity_ToZero_IsRejectedAndLeavesVenueUnchanged()
    {
        var venue = Venue.Create(OrgId, "Main Hall", "America/New_York", 500).Value;

        venue.ChangeMaxCapacity(0).IsFailure.ShouldBeTrue();
        venue.MaxCapacity.ShouldBe(500);
    }

    [Fact]
    public void Rename_BlankName_IsRejectedAndLeavesVenueUnchanged()
    {
        var venue = Venue.Create(OrgId, "Main Hall", "America/New_York", 500).Value;

        venue.Rename("  ").IsFailure.ShouldBeTrue();
        venue.Name.ShouldBe("Main Hall");
    }
}

[Trait("Category", "Unit")]
public sealed class AuditEntryTests
{
    private static readonly Guid OrgId = Entity.NewId();

    [Fact]
    public void Record_ValidInput_StoresUtcTimestamp()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.FromHours(-5)));

        var result = AuditEntry.Record(OrgId, "user-1", "Venue", "abc", "CapacityChanged", clock.GetUtcNow());

        result.IsSuccess.ShouldBeTrue();
        result.Value.At.Offset.ShouldBe(TimeSpan.Zero);
        result.Value.Action.ShouldBe("CapacityChanged");
    }

    [Theory]
    [InlineData(null, "Venue", "abc", "Created")]
    [InlineData("user-1", null, "abc", "Created")]
    [InlineData("user-1", "Venue", null, "Created")]
    [InlineData("user-1", "Venue", "abc", null)]
    public void Record_MissingField_Fails(string? actor, string? entity, string? entityId, string? action)
    {
        AuditEntry.Record(OrgId, actor, entity, entityId, action, DateTimeOffset.UnixEpoch)
            .Error.ShouldBe(AuditErrors.Incomplete);
    }
}

[Trait("Category", "Unit")]
public sealed class OutboxMessageTests
{
    private static readonly Guid OrgId = Entity.NewId();

    private static OutboxMessage NewMessage() =>
        OutboxMessage.Queue(OrgId, "order.confirmed", "{}", DateTimeOffset.UnixEpoch).Value;

    [Fact]
    public void Queue_ValidInput_StartsUndispatched()
    {
        var message = NewMessage();

        message.DispatchedAt.ShouldBeNull();
        message.AttemptCount.ShouldBe(0);
    }

    [Fact]
    public void MarkDispatched_FirstTime_Succeeds()
    {
        var message = NewMessage();

        message.MarkDispatched(DateTimeOffset.UnixEpoch.AddMinutes(1)).IsSuccess.ShouldBeTrue();
        message.DispatchedAt.ShouldNotBeNull();
        message.AttemptCount.ShouldBe(1);
    }

    [Fact]
    public void MarkDispatched_Twice_Fails()
    {
        // Double dispatch means the worker's leasing is broken; surface it rather than
        // silently publishing the same event again.
        var message = NewMessage();
        message.MarkDispatched(DateTimeOffset.UnixEpoch).IsSuccess.ShouldBeTrue();

        message.MarkDispatched(DateTimeOffset.UnixEpoch)
            .Error.ShouldBe(OutboxErrors.AlreadyDispatched);
    }

    [Fact]
    public void MarkFailed_RecordsAttemptAndKeepsMessagePending()
    {
        var message = NewMessage();

        message.MarkFailed("broker unreachable").IsSuccess.ShouldBeTrue();
        message.AttemptCount.ShouldBe(1);
        message.DispatchedAt.ShouldBeNull();
        message.LastError.ShouldBe("broker unreachable");
    }

    [Fact]
    public void MarkDispatched_AfterFailure_ClearsLastError()
    {
        var message = NewMessage();
        message.MarkFailed("broker unreachable");

        message.MarkDispatched(DateTimeOffset.UnixEpoch).IsSuccess.ShouldBeTrue();
        message.LastError.ShouldBeNull();
        message.AttemptCount.ShouldBe(2);
    }
}

[Trait("Category", "Unit")]
public sealed class IdempotencyRecordTests
{
    private static readonly Guid OrgId = Entity.NewId();

    private static IdempotencyRecord NewRecord(string hash = "hash-a") =>
        IdempotencyRecord.Start(OrgId, "client-1", "key-1", hash, DateTimeOffset.UnixEpoch).Value;

    [Fact]
    public void Start_BeginsInProgress()
    {
        NewRecord().Status.ShouldBe(IdempotencyStatus.InProgress);
    }

    [Fact]
    public void ValidateReplay_WhileInProgress_ReportsInProgress()
    {
        // The API turns this into 409, telling the client to retry shortly.
        NewRecord().ValidateReplay("hash-a").Error.ShouldBe(IdempotencyErrors.InProgress);
    }

    [Fact]
    public void ValidateReplay_SameKeyDifferentBody_IsRejected()
    {
        // The API turns this into 422. Replaying a stored response for a different request
        // would be worse than refusing it.
        NewRecord().ValidateReplay("hash-b").Error.ShouldBe(IdempotencyErrors.KeyReusedWithDifferentBody);
    }

    [Fact]
    public void ValidateReplay_AfterCompletion_AllowsReplay()
    {
        var record = NewRecord();
        record.Complete(201, "{\"orderId\":\"abc\"}");

        record.ValidateReplay("hash-a").IsSuccess.ShouldBeTrue();
        record.ResponseCode.ShouldBe(201);
    }

    [Fact]
    public void Complete_Twice_Fails()
    {
        var record = NewRecord();
        record.Complete(201, "{}");

        record.Complete(201, "{}").Error.ShouldBe(IdempotencyErrors.AlreadyCompleted);
    }

    [Fact]
    public void ValidateReplay_DifferentBodyTakesPrecedenceOverInProgress()
    {
        // Both conditions hold; the mismatched body is the more specific failure and the one
        // the client must fix.
        NewRecord().ValidateReplay("other").Error.ShouldBe(IdempotencyErrors.KeyReusedWithDifferentBody);
    }
}
