# Local development stack

```bash
docker compose up -d --wait     # ~30s from cold, all four services healthy
docker compose down             # stop, keep data
docker compose down -v          # stop and wipe volumes (forces a Keycloak realm re-import)
```

| Service | Host port | Notes |
| --- | --- | --- |
| SQL Server 2022 | 1433 | `sa` / `Your_strong_Passw0rd` |
| Redis 7.4 | 6379 | append-only enabled |
| RabbitMQ 4 | 5672, 15672 (UI) | `ticketing` / `ticketing` |
| Keycloak 26.4 | 8180 | admin console `admin` / `admin` |

Keycloak is on **8180**, not the usual 8080 — both 8080 and 8088 are commonly taken by
other local stacks. Override with `KEYCLOAK_PORT` in `.env`.

All credentials here are development-only and deliberately committed. Real secrets come from
`dotnet user-secrets` locally and environment variables in CI and production.

## Realm

`keycloak/ticketing-realm.json` is imported on container start (`--import-realm`), so a cold
clone already has the clients, roles and claim mappers the API validates. Note that Keycloak
rejects unknown JSON fields, so the file cannot carry `_comment` keys.

Realm roles mirror `docs/design/phase1.md` section 5: OrgAdmin, ProductManager, BoxOffice,
Support, Finance, GateStaff.

| Client | Flow | Carries |
| --- | --- | --- |
| `ticketing-api` | bearer-only | The resource server. Tokens are minted with `aud=ticketing-api`. |
| `ticketing-web` | authorization code + PKCE, and direct access grant | `org_id`, `roles` |
| `ticketing-partner` | client credentials (`partner-dev-secret`) | `org_id`, `channel_id` |
| `ticketing-admin` | client credentials (`admin-dev-secret`) | Nothing the API reads. Lets the API create partner clients when `Keycloak:Enabled` is `true`. |

Direct access grants are enabled on `ticketing-web` for local convenience only — it makes
getting a token a one-liner. Do not enable it outside development.

Users: `admin@ticketing.local` / `admin` (OrgAdmin), `gate@ticketing.local` / `gate` (GateStaff).

## Getting a token

Windows PowerShell, per CLAUDE.md "Shell: PowerShell only".

```powershell
$tokenUrl = 'http://localhost:8180/realms/ticketing/protocol/openid-connect/token'

# Staff token: a person, carries sub, org_id and realm roles.
$staff = (Invoke-RestMethod -Method Post -Uri $tokenUrl -Body @{
    client_id  = 'ticketing-web'
    grant_type = 'password'
    username   = 'admin@ticketing.local'
    password   = 'admin'
}).access_token

# Partner machine token: a service account, carries client_id, org_id and channel_id.
$partner = (Invoke-RestMethod -Method Post -Uri $tokenUrl -Body @{
    client_id     = 'ticketing-partner'
    client_secret = 'partner-dev-secret'
    grant_type    = 'client_credentials'
}).access_token
```

Call an authenticated endpoint with one:

```powershell
Invoke-RestMethod -Uri 'http://localhost:5070/api/v1/whoami' `
  -Headers @{ Authorization = "Bearer $staff" } | ConvertTo-Json
```

The API's JWT authority is `http://localhost:8180/realms/ticketing` and the expected
audience is `ticketing-api`.

## Gotchas

- The SQL Server 2022 image ships `mssql-tools18`, whose `sqlcmd` needs `-C` to accept the
  server's self-signed certificate:

  ```powershell
  docker compose exec -T sql /opt/mssql-tools18/bin/sqlcmd `
    -S localhost -U sa -P "Your_strong_Passw0rd" -C -d Ticketing -Q "SELECT * FROM Organizations;"
  ```

- `Invoke-RestMethod` throws on a non-2xx and discards the body, so use `curl.exe -s -i` to
  inspect an error response. Note `curl.exe` with the extension: bare `curl` is an alias for
  `Invoke-WebRequest` in PowerShell 5.1 and rejects `-s`, `-X` and `-d`.
- Keycloak is reachable from a WSL distro (Docker Desktop forwards published ports into
  integrated distros), but the API started with `dotnet run` is **not**: Kestrel binds
  `127.0.0.1` and `::1` only, which a NAT-mode WSL distro cannot route to. Run the demo from
  PowerShell on the host.
