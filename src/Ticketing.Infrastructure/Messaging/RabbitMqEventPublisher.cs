using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Ticketing.Application.Messaging;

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
/// Publishing returns false rather than throwing when the broker is unreachable. The dispatcher's
/// job is to record the failure and try the message again, not to crash: an undispatched row is a
/// recoverable state, and a dead worker is not.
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

    private readonly SemaphoreSlim _gate = new(1, 1);

    private IConnection? _connection;
    private IChannel? _channel;

    /// <inheritdoc />
    public async Task<bool> PublishAsync(
        string type,
        string payload,
        CancellationToken cancellationToken)
    {
        try
        {
            var channel = await EnsureChannelAsync(cancellationToken).ConfigureAwait(false);

            var properties = new BasicProperties
            {
                // Survives a broker restart. An event that vanished because RabbitMQ was bounced
                // would be indistinguishable from one that was never queued.
                Persistent = true,
                ContentType = "application/json",
                Type = type,
            };

            await channel.BasicPublishAsync(
                exchange: ExchangeName,
                routingKey: type,
                mandatory: false,
                basicProperties: properties,
                body: Encoding.UTF8.GetBytes(payload),
                cancellationToken).ConfigureAwait(false);

            return true;
        }
#pragma warning disable CA1031 // The dispatcher retries; it must not die on one bad publish.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            PublishFailed(logger, type, ex);

            // Drop the channel so the next attempt reconnects rather than reusing a broken one.
            await ResetAsync().ConfigureAwait(false);

            return false;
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
                cancellationToken: cancellationToken).ConfigureAwait(false);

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

    private async Task ResetAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync().ConfigureAwait(false);
            _channel = null;
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }
    }

    [LoggerMessage(
        EventId = 2200,
        Level = LogLevel.Warning,
        Message = "Could not publish {EventType}. It stays in the outbox and is retried.")]
    private static partial void PublishFailed(ILogger logger, string eventType, Exception exception);
}
