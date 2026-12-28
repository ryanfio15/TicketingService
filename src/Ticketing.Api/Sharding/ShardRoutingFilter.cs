using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Filters;
using Ticketing.Application.Sharding;

namespace Ticketing.Api.Sharding;

/// <summary>Points the request at the shard its endpoint's <see cref="DataOnAttribute"/> names.</summary>
/// <param name="router">Switches the request's database.</param>
/// <remarks>
/// Runs before the idempotency filter, whose record has to be in the same database as the work it
/// protects, and so before model binding: an id in the body is read from the raw JSON.
/// </remarks>
public sealed class ShardRoutingFilter(IShardRouter router) : IAsyncResourceFilter
{
    /// <summary>Runs ahead of filters registered without an order.</summary>
    public const int Order = -1000;

    /// <inheritdoc />
    public async Task OnResourceExecutionAsync(
        ResourceExecutingContext context,
        ResourceExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        // The last one wins, so an action overrides its controller.
        var data = context.ActionDescriptor.EndpointMetadata.OfType<DataOnAttribute>().LastOrDefault();

        var id = data?.Source switch
        {
            DataSource.RouteId => ParseId(context.RouteData.Values[data.Path!]?.ToString()),
            DataSource.BodyId => await ReadFromBodyAsync(context.HttpContext, data.Path!)
                .ConfigureAwait(false),
            _ => null,
        };

        if (id is { } found)
        {
            await router
                .RouteToAsync(found, context.HttpContext.RequestAborted)
                .ConfigureAwait(false);
        }

        await next().ConfigureAwait(false);
    }

    private static Guid? ParseId(string? value) => Guid.TryParse(value, out var id) ? id : null;

    private static async Task<Guid?> ReadFromBodyAsync(HttpContext httpContext, string path)
    {
        var request = httpContext.Request;
        request.EnableBuffering();

        try
        {
            using var body = await JsonDocument
                .ParseAsync(request.Body, default, httpContext.RequestAborted)
                .ConfigureAwait(false);

            var element = body.RootElement;

            foreach (var name in path.Split('.'))
            {
                if (element.ValueKind == JsonValueKind.Array)
                {
                    element = element.EnumerateArray().FirstOrDefault();
                }

                if (element.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                // Case is ignored because model binding ignores it too.
                element = element.EnumerateObject()
                    .LastOrDefault(property =>
                        string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    .Value;
            }

            return element.ValueKind == JsonValueKind.String ? ParseId(element.GetString()) : null;
        }
        catch (JsonException)
        {
            // Model binding reports it properly in a moment.
            return null;
        }
        finally
        {
            request.Body.Position = 0;
        }
    }
}
