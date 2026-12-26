using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Ticketing.Application.Messaging;
using Ticketing.Domain.Messaging;

namespace Ticketing.Infrastructure.Messaging;

/// <summary>
/// Publishes outbox events to RabbitMQ (docs/design/phase1.md sections 2 and 9).
/// </summary>
/// <param name="configuration">Application configuration, for the connection string.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// Only the worker's dispatcher calls this. Nothing publishes from a request (invariant 5): a
/// broker that is down must not fail a sale, and an event must not go out for a transaction that
/// later rolled back.
/// </para>
/// <para>
/// The connection is opened lazily and kept. RabbitMQ connections are expensive and are designed
/// to be long-lived; opening one per message would cost more than publishing it.
/// </para>
/// <para>
/// Every publish waits for the broker's confirmation. Without it a publish succeeds as soon as the
/// bytes reach the local socket, so an event could be marked dispatched that the broker never saw.
/// </para>
/// <para>
/// Failures are returned rather than thrown, and say whose fault they are. Only a refusal of one
/// message counts against that message; everything else means the broker cannot be used, and the
/// event waits for as long as that takes (ADR 0013).
/// </para>
/// </remarks>
internal sealed partial class RabbitMqEventPublisher(
    IConfiguration configuration,
    ILogger<RabbitMqEventPublisher> logger) : IEventPublisher, IAsyncDisposable
{
    /// <summary>The exchange events are published to.</summary>
    /// <remarks>
    /// A topic exchange, so a partner can subscribe to <c>order.*</c> or to one event type without
    /// the publisher knowing who is listening.
    /// </remarks>
    public const string ExchangeName = "ticketing.events";

    /// <summary>Longest a publish may take, including connecting and the confirmation.</summary>
    /// <remarks>
    /// Needed because a broker can accept a connection and then say nothing: it stops reading when
    /// it runs low on memory or disk. Without a limit the dispatcher would wait for ever.
    /// </remarks>
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Longest to wait for a polite close before dropping the connection.</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _gate = new(1, 1);

    private IConnection? _connection;
    private IChannel? _channel;

    /// <inheritdoc />
    public async Task<PublishResult> PublishAsync(
        OutboxMessage message,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(PublishTimeout);

        IChannel channel;

        try
        {
            channel = await EnsureChannelAsync(timeout.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Any failure to connect is an outage, whatever its type.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return await UnavailableAsync(message, ex).ConfigureAwait(false);
        }

        try
        {
            var properties = new BasicProperties
            {
                // Survives a broker restart. An event that vanished because RabbitMQ was bounced
                // would be indistinguishable from one that was never queued.
                Persistent = true,
                ContentType = "application/json",
                Type = message.Type,

                // The same on every retry, so a consumer can discard a second copy.
                MessageId = message.Id.ToString(),
            };

            // Completes when the broker confirms, because the channel tracks confirmations.
            await channel.BasicPublishAsync(
                exchange: ExchangeName,
                routingKey: message.Type,
                mandatory: false,
                basicProperties: properties,
                body: Encoding.UTF8.GetBytes(message.Payload),
                timeout.Token).ConfigureAwait(false);

            return PublishResult.Accepted;
        }
        catch (OperationInterruptedException ex) when (IsRefusal(ex.ShutdownReason))
        {
            PublishRejected(logger, message.Type, message.Id, ex);

            // The broker closes the channel to refuse a message, so the next one needs a new one.
            await ResetAsync().ConfigureAwait(false);

            return PublishResult.Rejected(Describe(ex));
        }
#pragma warning disable CA1031 // The dispatcher retries; it must not die on one bad publish.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return await UnavailableAsync(message, ex).ConfigureAwait(false);
        }
    }
    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await ResetAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task<IChannel> EnsureChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true } open)
        {
            return open;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_channel is { IsOpen: true } existing)
            {
                return existing;
            }

            // A channel can close while its connection stays open. Both are replaced together, so
            // neither is left behind.
            await ResetAsync().ConfigureAwait(false);

            var connectionString = configuration.GetConnectionString("RabbitMq")
                ?? throw new InvalidOperationException(
                    "Connection string 'RabbitMq' is not configured.");

            var factory = new ConnectionFactory
            {
                Uri = new Uri(connectionString),
                // The dispatcher owns retry scheduling, so the client should not also be
                // reconnecting underneath it with its own timing.
                AutomaticRecoveryEnabled = false,
            };

            _connection = await factory.CreateConnectionAsync(cancellationToken)
                .ConfigureAwait(false);

            _channel = await _connection.CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: true,
                    publisherConfirmationTrackingEnabled: true),
                cancellationToken).ConfigureAwait(false);

            // Declared on every connect, which is idempotent in RabbitMQ and means a fresh broker
            // needs no manual setup before the first event can go out.
            await _channel.ExchangeDeclareAsync(
                exchange: ExchangeName,
                type: ExchangeType.Topic,
                durable: true,
                autoDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return _channel;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether the broker closed the channel over the message it was just sent.</summary>
    /// <remarks>
    /// These two codes are about content: 406 is what RabbitMQ answers for a message over its size
    /// limit, and 311 is AMQP's own code for the same. Anything else, including a missing exchange
    /// or a permission problem, would refuse every event alike.
    /// </remarks>
    private static bool IsRefusal(ShutdownEventArgs? reason) =>
        reason is
        {
            Initiator: ShutdownInitiator.Peer,
            ReplyCode: Constants.PreconditionFailed or Constants.ContentTooLarge,
        };

    private static string Describe(Exception exception) =>
        exception is OperationCanceledException
            ? $"The broker did not answer within {PublishTimeout.TotalSeconds:0} seconds."
            : exception.InnerException is { } inner
                ? $"{exception.Message} {inner.Message}"
                : exception.Message;

    private async Task<PublishResult> UnavailableAsync(OutboxMessage message, Exception exception)
    {
        BrokerUnavailable(logger, message.Type, exception);

        // Drop the channel so the next attempt reconnects rather than reusing a broken one.
        await ResetAsync().ConfigureAwait(false);

        return PublishResult.Unavailable(Describe(exception));
    }

    private async Task ResetAsync()
    {
        var channel = _channel;
        var connection = _connection;

        _channel = null;
        _connection = null;

        try
        {
            if (connection is not null)
            {
                // Closes its channels too. Aborted with a limit, because closing politely waits
                // for a reply that a broken broker never sends.
                await connection.AbortAsync(CloseTimeout).ConfigureAwait(false);
            }

            if (channel is not null)
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }

            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Already discarding it. There is nothing left to do about a failure.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            CloseFailed(logger, ex);
        }
    }

    // Debug, because it repeats for the whole outage. The dispatch job logs its start and end.
    [LoggerMessage(
        EventId = 2200,
        Level = LogLevel.Debug,
        Message = "Could not publish {EventType}: the broker is unavailable. It stays in the outbox.")]
    private static partial void BrokerUnavailable(
        ILogger logger,
        string eventType,
        Exception exception);

    [LoggerMessage(
        EventId = 2201,
        Level = LogLevel.Warning,
        Message = "The broker refused {EventType} event {EventId}. It is retried a limited number of times.")]
    private static partial void PublishRejected(
        ILogger logger,
        string eventType,
        Guid eventId,
        Exception exception);

    [LoggerMessage(
        EventId = 2202,
        Level = LogLevel.Debug,
        Message = "A broken broker connection did not close cleanly.")]
    private static partial void CloseFailed(ILogger logger, Exception exception);
}
