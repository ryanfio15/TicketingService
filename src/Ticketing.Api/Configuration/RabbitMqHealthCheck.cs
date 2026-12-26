using Microsoft.Extensions.Diagnostics.HealthChecks;
using RabbitMQ.Client;

namespace Ticketing.Api.Configuration;

/// <summary>
/// Readiness probe for RabbitMQ.
/// </summary>
/// <remarks>
/// Hand-written rather than using AspNetCore.HealthChecks.Rabbitmq, whose registration wants
/// an <see cref="IConnection"/> resolved from the container. RabbitMQ.Client v7 is
/// async-only, so supplying one would mean blocking on a connection during service
/// registration, which can deadlock startup and makes the app fail to boot when the broker
/// is merely slow. Connecting inside the check keeps the failure where it belongs.
/// </remarks>
internal sealed class RabbitMqHealthCheck(string connectionString) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var factory = new ConnectionFactory
            {
                Uri = new Uri(connectionString),
            };

            await using var connection = await factory
                .CreateConnectionAsync(cancellationToken)
                .ConfigureAwait(false);

            return connection.IsOpen
                ? HealthCheckResult.Healthy()
                : new HealthCheckResult(
                    context.Registration.FailureStatus,
                    "The RabbitMQ connection is not open.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The message is deliberately not included: a broker URI carries credentials.
            return new HealthCheckResult(
                context.Registration.FailureStatus,
                "RabbitMQ is unreachable.");
        }
    }
}
