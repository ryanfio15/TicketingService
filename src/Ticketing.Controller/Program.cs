using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Orders;
using Ticketing.Controller;
using Ticketing.Infrastructure;
using Ticketing.Infrastructure.Sharding;

// Adds, fills and empties databases (docs/design/adr/0026-the-controller-decides-from-the-sales-calendar.md).
// A program of its own because it needs administrator rights on the database servers, which the API and the
// worker must not have.
//
//   dotnet run --project src/Ticketing.Controller                                   look after the shards
//   dotnet run --project src/Ticketing.Controller -- list                           show them
//   dotnet run --project src/Ticketing.Controller -- approve-removal pool1 --by Kim  let one be deleted

const string Usage = "Usage: Ticketing.Controller [list | approve-removal <shard> --by <who>]";

string[] words = [.. args.TakeWhile(arg => !arg.Contains('=', StringComparison.Ordinal))];
var builder = Host.CreateApplicationBuilder(args);

if (string.IsNullOrWhiteSpace(
    builder.Configuration[$"{ShardPoolOptions.SectionName}:{nameof(ShardPoolOptions.ConnectionPattern)}"]))
{
    throw new InvalidOperationException(
        "'ShardPool:ConnectionPattern' is not configured, so there is nothing to control. See README, "
        + "\"More than one database\".");
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ITenantContext, ControllerContext>();
builder.Services.AddSingleton<ICurrentActor, ControllerContext>();
builder.Services.AddSingleton<IRefundAuthority, ControllerContext>();
builder.Services.AddInfrastructure(builder.Configuration);

if (words.Length == 0)
{
    builder.Services.AddHostedService<ControllerService>();
    await builder.Build().RunAsync().ConfigureAwait(false);

    return 0;
}

using var host = builder.Build();
await using var scope = host.Services.CreateAsyncScope();
var shards = scope.ServiceProvider.GetRequiredService<ShardLifecycle>();

switch (words)
{
    case ["list"]:
        foreach (var shard in await shards.ListAsync(CancellationToken.None).ConfigureAwait(false))
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{shard.Name,-16} {shard.State,-12} {shard.Slices,6} events  since {shard.ChangedAt:u}  {shard.Note}"));
        }

        return 0;

    case ["approve-removal", var name, "--by", var who] when !string.IsNullOrWhiteSpace(who):
        if (await shards.ApproveRemovalAsync(name, who, CancellationToken.None).ConfigureAwait(false))
        {
            Console.WriteLine($"{name} will be deleted in the next pass. Its backup stays.");

            return 0;
        }

        Console.Error.WriteLine($"{name} is not archived, or already approved. Nothing was changed.");

        return 1;

    default:
        Console.Error.WriteLine(Usage);

        return 2;
}
