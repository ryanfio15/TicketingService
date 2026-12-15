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

Direct access grants are enabled on `ticketing-web` for local convenience only — it makes
getting a token a one-liner. Do not enable it outside development.

Users: `admin@ticketing.local` / `admin` (OrgAdmin), `gate@ticketing.local` / `gate` (GateStaff).

## Getting a token

Staff token:

```bash
curl -s -X POST http://localhost:8180/realms/ticketing/protocol/openid-connect/token \
  -d client_id=ticketing-web -d grant_type=password \
  -d username=admin@ticketing.local -d password=admin
```

Partner machine token:

```bash
curl -s -X POST http://localhost:8180/realms/ticketing/protocol/openid-connect/token \
  -d client_id=ticketing-partner -d client_secret=partner-dev-secret \
  -d grant_type=client_credentials
```

The API's JWT authority is `http://localhost:8180/realms/ticketing` and the expected
audience is `ticketing-api`.

## Gotchas

- On Windows, Git Bash rewrites container paths. Prefix `docker compose exec` commands that
  take an absolute path with `MSYS_NO_PATHCONV=1`.
- The SQL Server 2022 image ships `mssql-tools18`, whose `sqlcmd` needs `-C` to accept the
  server's self-signed certificate.
