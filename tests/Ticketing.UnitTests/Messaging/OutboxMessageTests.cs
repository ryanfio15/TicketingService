using Ticketing.Domain.Messaging;
using Ticketing.Domain.Webhooks;

namespace Ticketing.UnitTests.Messaging;

/// <summary>Which events wait to be sent to webhook subscribers.</summary>
[Trait("Category", "Unit")]
public sealed class OutboxMessageTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Queue_EventSubscribersReceive_WaitsForFanOut()
    {
        foreach (var type in WebhookEventTypes.All)
        {
            Queue(type).WebhooksFannedOutAt.ShouldBeNull(type);
        }
    }

    [Theory]
    [InlineData("order.created")]
    [InlineData("payment.intent.created")]
    public void Queue_EventSubscribersNeverReceive_DoesNotWaitForFanOut(string type)
    {
        var message = Queue(type);

        message.WebhooksFannedOutAt.ShouldBe(Now);
        message.DispatchedAt.ShouldBeNull("the broker still receives every event");
    }

    private static OutboxMessage Queue(string type) =>
        OutboxMessage.Queue(Guid.CreateVersion7(), type, "{}", Now).Value;
}
