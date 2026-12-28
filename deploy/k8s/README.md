# Kubernetes on FABRIC

How the testbed runs the system (step 2 of [`phase2-scale-out.md`](../../docs/design/phase2-scale-out.md)).
It is k3s, a small Kubernetes. It is for measuring, not for production: Redis, RabbitMQ and Keycloak have no
second copy, and neither do the databases.

| Server | Label `ticketing/role` | Runs |
| --- | --- | --- |
| `lb` | `edge` | Kubernetes control plane, Traefik (TLS) |
| `api1` to `api4` | `api` | API pods, 2 to 12 |
| `worker` | `services` | Worker, Redis, RabbitMQ, Keycloak, one-time jobs |
| `sql1` to `sql4` | `sql` | One SQL Server each. Tainted, so nothing else runs there |

## Order

1. Install k3s with `--disable servicelb`, label the servers, and taint the `sql` ones with
   `ticketing/role=sql:NoSchedule`.
2. Create the namespace and the secrets named in `app.yaml`, `sql.yaml` and `services.yaml`. They are not in
   the repository.
3. Import the images on the servers. They are not in a registry.
4. Apply `ingress.yaml`, `sql.yaml` and `services.yaml`.
5. Run `migrate.yaml` once for each database.
6. Apply `config.yaml`, run `seed.yaml` (first time only), then apply `app.yaml`.

`TAG` and `SHARD` in the files are replaced before applying.

## Adding a shard

Raise `replicas` of the `sql` StatefulSet, run `migrate.yaml` for the new number, add its connection string
to the `ticketing-shards` secret as `Shards__shard2` and so on, and restart the API and the worker. New
events then go to it. Never remove or rename one that has events.
