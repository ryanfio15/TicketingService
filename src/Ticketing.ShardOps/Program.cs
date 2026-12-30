using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Orders;
using Ticketing.Infrastructure;
using Ticketing.Infrastructure.Sharding;
using Ticketing.ShardOps;

// Carries out what an operator asks of the databases: adds, fills, empties and deletes them, and moves events
// between them (docs/design/adr/0028-shards-are-controlled-by-a-person.md). It decides none of it.
//
// A program of its own because it needs administrator rights on the database servers and the right to create
// and delete them in Kubernetes, which the API and the worker must not have (ADR 0024, ADR 0027).
//
//   dotnet run --project src/Ticketing.ShardOps                                      carry out what is asked
//   dotnet run --project src/Ticketing.ShardOps -- list                              show the databases
//   dotnet run --project src/Ticketing.ShardOps -- add                               ask for a new one
//   dotnet run --project src/Ticketing.ShardOps -- drain pool1                       stop giving it events
//   dotnet run --project src/Ticketing.ShardOps -- resume pool1                       give it events again
//   dotnet run --project src/Ticketing.ShardOps -- move 7 pool2 --why "sold out"     ask for a move
//   dotnet run --project src/Ticketing.ShardOps -- approve-removal pool1 --by Kim    let one be deleted

const string Usage = """
    Usage: Ticketing.ShardOps [command]

      (none)                              carry out the work that is due, and keep doing so
      list                                show every database, its state and how many events it has
      add                                 ask for a new database; the next pass creates it
      drain <shard>                       stop giving it new events and move away the ones it has
      resume <shard>                      give it events again
      move <slice> <shard> --why <text>   ask for one event to move
      approve-removal <shard> --by <who>  allow an archived database to be deleted
    """;

string[] words = [.. args.TakeWhile(arg => !arg.Contains('=', StringComparison.Ordinal))];
var builder = Host.CreateApplicationBuilder(args);

if (string.IsNullOrWhiteSpace(
    builder.Configuration[$"{ShardPoolOptions.SectionName}:{nameof(ShardPoolOptions.ConnectionPattern)}"]))
{
    throw new InvalidOperationException(
        "'ShardPool:ConnectionPattern' is not configured, so there is nothing to work on. See README, "
        + "\"More than one database\".");
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ITenantContext, ShardOpsContext>();
builder.Services.AddSingleton<ICurrentActor, ShardOpsContext>();
builder.Services.AddSingleton<IRefundAuthority, ShardOpsContext>();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services
    .AddOptions<ShardOpsOptions>()
    .Bind(builder.Configuration.GetSection(ShardOpsOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

if (words.Length == 0)
{
    builder.Services.AddHostedService<ShardOpsService>();
    await builder.Build().RunAsync().ConfigureAwait(false);

    return 0;
}

using var host = builder.Build();
await using var scope = host.Services.CreateAsyncScope();

// Resolved only once a command has matched, so that a typo prints the usage instead of whatever the first
// unreachable dependency has to say about itself.
ShardLifecycle Shards() => scope.ServiceProvider.GetRequiredService<ShardLifecycle>();

switch (words)
{
    case ["list"]:
        foreach (var shard in await Shards().ListAsync(CancellationToken.None).ConfigureAwait(false))
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{shard.Name,-16} {shard.State,-12} {shard.Slices,6} events  since {shard.ChangedAt:u}  {shard.Note}"));
        }

        return 0;

    case ["add"]:
        Console.WriteLine(
            $"{await Shards().AddAsync(CancellationToken.None).ConfigureAwait(false)} will be created in the "
            + "next pass.");

        return 0;

    // Asking is all this does: the events on it move one at a time, over as many passes as it takes.
    case ["drain", var name]:
        if (await Shards().DrainAsync(name, CancellationToken.None).ConfigureAwait(false))
        {
            Console.WriteLine($"{name} gets no new events. Ask for its events to move with \"move\".");

            return 0;
        }

        Console.Error.WriteLine($"{name} is not active. Nothing was changed.");

        return 1;

    case ["resume", var name]:
        if (await Shards().ResumeAsync(name, CancellationToken.None).ConfigureAwait(false))
        {
            Console.WriteLine($"{name} gets events again.");

            return 0;
        }

        Console.Error.WriteLine($"{name} is not being emptied and is not empty. Nothing was changed.");

        return 1;

    case ["move", var slice, var target, "--why", var why] when int.TryParse(
        slice, CultureInfo.InvariantCulture, out var id) && !string.IsNullOrWhiteSpace(why):
        var move = await scope.ServiceProvider.GetRequiredService<SliceMover>()
            .RequestAsync(id, target, why, CancellationToken.None).ConfigureAwait(false);

        if (move is null)
        {
            Console.Error.WriteLine(
                $"Event {id} is on {target} already, is moving, does not exist, or {target} takes no events.");

            return 1;
        }

        Console.WriteLine($"Move {move} was asked for. It begins in the next pass, when no sales are opening.");

        return 0;

    case ["approve-removal", var name, "--by", var who] when !string.IsNullOrWhiteSpace(who):
        if (await Shards().ApproveRemovalAsync(name, who, CancellationToken.None).ConfigureAwait(false))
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
