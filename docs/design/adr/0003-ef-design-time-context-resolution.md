# ADR 0003: EF Core resolves the design-time context through the API host

- **Status:** Accepted
- **Date:** 2026-12-18
- **Milestone:** M1, step 4 follow-up (tooling correctness)

## Context

CLAUDE.md documents the migration commands with `Ticketing.Api` as the startup project:

```bash
dotnet ef migrations add <Name> -p src/Ticketing.Infrastructure -s src/Ticketing.Api
```

As shipped in M1, that command could not run at all, and the command it implies —
`dotnet ef database update` with the same arguments — silently targeted the wrong server.
Two separate defects combined.

**1. The tooling package was unreachable from the startup project.**
`Microsoft.EntityFrameworkCore.Design` was referenced only by `Ticketing.Infrastructure`, with
`<PrivateAssets>all</PrivateAssets>`. That is correct packaging — Design is a design-time tool
and must not ship in the API's output — but `PrivateAssets=all` stops the reference flowing
transitively, so `Ticketing.Api` never saw it. EF Core requires Design to be resolvable from
the **startup** project, and failed with:

> Your startup project 'Ticketing.Api' doesn't reference Microsoft.EntityFrameworkCore.Design.

The migration that exists (`20261215215827_InitialCreate`) was therefore scaffolded with
`Ticketing.Infrastructure` as both `-p` and `-s`, which requires an
`IDesignTimeDbContextFactory<T>`. `TicketingDbContextFactory` was added for that purpose.

**2. The factory then shadowed application configuration.**
EF Core gives an `IDesignTimeDbContextFactory<T>` implementation **precedence over the
application host**. Once the factory exists, `dotnet ef` never builds `Program.cs`'s service
provider and never reads `appsettings.json`, user-secrets or environment variables. The factory
hardcoded a placeholder, correctly for scaffolding but not for anything that connects:

```csharp
.UseSqlServer("Server=design-time;Database=Ticketing;Trusted_Connection=True;")
```

So `dotnet ef database update` tried to resolve a host literally named `design-time` and
failed with a network error that does not name the offending host:

> A network-related or instance-specific error occurred while establishing a connection to
> SQL Server. The server was not found or was not accessible.

The error is easily misread as "the container is down". Confirmed with `dbcontext info`:

```
$ dotnet ef dbcontext info -p src/Ticketing.Infrastructure -s src/Ticketing.Api
Data source: design-time
```

Fixing defect 1 alone does not fix defect 2: the factory keeps winning regardless of which
project is the startup project.

## Decision

1. Reference `Microsoft.EntityFrameworkCore.Design` from `Ticketing.Api` as well, with
   `PrivateAssets=all` so it stays design-time-only and out of the published output. The
   version is already pinned in `Directory.Packages.props`, so no version attribute is needed.
2. **Delete `TicketingDbContextFactory`.** With the Design package in place, the factory's
   reason for existing — making `Ticketing.Infrastructure` usable as its own startup project —
   is gone. EF now falls back to the API host and resolves the context from the real DI
   container, picking up the configured connection string.
3. Do not reintroduce an `IDesignTimeDbContextFactory` in this solution. A comment in
   `Ticketing.Api.csproj` records why.

Deleting the factory is safe for tenancy. Design-time resolution supplies
`HttpContextTenantContext`, whose `IHttpContextAccessor` has no `HttpContext` outside a
request; it null-guards and yields `Guid.Empty` — exactly what the factory's
`DesignTimeTenantContext` returned. Query filters are compiled into the model, but no query is
ever executed at design time.

EF builds the host and then aborts it before `RunAsync`, raising `HostAbortedException`.
`Program.cs`'s catch-all logged that as `FTL Ticketing API terminated unexpectedly during
startup`, which is alarming and wrong, so `HostAbortedException` is now caught and rethrown
without logging.

## Consequences

Both documented commands work verbatim, with no `--connection` argument:

```
$ dotnet ef dbcontext info -p src/Ticketing.Infrastructure -s src/Ticketing.Api
Data source: localhost,1433

$ dotnet ef database update -p src/Ticketing.Infrastructure -s src/Ticketing.Api
No migrations were applied. The database is already up to date.
Done.
```

- Migrations now honour `appsettings.json`, user-secrets and environment variables, so a
  developer pointing at a non-default server gets the server they configured.
- `dotnet ef` builds the full API host. Verified that `migrations add` still works with the
  SQL Server container **stopped** — scaffolding needs only the model, so the property the
  factory was protecting is preserved.
- `migrations remove` *does* require a reachable database: it checks whether the migration has
  been applied. This is EF behaviour, unchanged by this decision, and worth knowing because a
  failed `remove` leaves the scaffolded files behind.
- Anything that breaks API startup now also breaks the migration commands. Acceptable: a host
  that cannot start is a defect worth surfacing, and `--connection` remains available as an
  override.
- EF rewrites `TicketingDbContextModelSnapshot.cs` with CRLF line endings. `.gitattributes`
  normalises to LF on commit, so the content is unchanged, but `git status` may show the file
  as modified with no diff after a `migrations add`/`remove` cycle.

## Alternatives considered

**Keep the factory and have it read configuration.** It would need
`Microsoft.Extensions.Configuration.Json`, `.UserSecrets` and `.EnvironmentVariables` added to
`Ticketing.Infrastructure`, which currently has no configuration packages, and would duplicate
the configuration pipeline `Program.cs` already builds. Three packages and a second source of
truth to fix a problem that deleting one file solves.

**Keep the placeholder and document `--connection` as mandatory for `database update`.**
Leaves the footgun in place: forgetting the flag produces an unreachable-host error that names
no host, and `appsettings.json` silently does not apply. Rejected as the option most likely to
cost someone else the same debugging session.
