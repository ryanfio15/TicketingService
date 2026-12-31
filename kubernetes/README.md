# Kubernetes on FABRIC

How the testbed runs the system (step 2 of [`phase2-scale-out.md`](../docs/design/phase2-scale-out.md)).
It is k3s, a small Kubernetes. It is for measuring, not for production: Redis, RabbitMQ and Keycloak have no
second copy, and neither do the databases.

| Server | Label `ticketing/role` | Runs |
| --- | --- | --- |
| `lb` | `edge` | Kubernetes control plane, Traefik (TLS) |
| `api1` to `api4` | `api` | API pods, 2 to 12 |
| `worker` | `services` | Worker, Redis, RabbitMQ, Keycloak, one-time jobs |
| `sql1` to `sql4` | `sql` | One SQL Server each. Tainted, so nothing else runs there |

## Setting it up

The servers come from [`fabric`](../fabric/README.md). The scripts in `setup` run on those Linux servers, not on
your computer; `fabric\run.py` copies and runs them. They expect the server names above, the private addresses in
`1-prepare-server.sh` and a second network card called `enp7s0`.

```powershell
$py = "fabric\.local\venv\Scripts\python.exe"
$cluster = "api1,api2,api3,api4,worker,sql1,sql2,sql3,sql4"
& $py fabric\run.py kubernetes\setup\1-prepare-server.sh "lb,$cluster,load1,load2"  # network, firewall
& $py fabric\run.py kubernetes\setup\2-control-plane.sh lb                          # Kubernetes itself
& $py fabric\join_token.py
& $py fabric\run.py kubernetes\setup\3-join.sh $cluster
& $py fabric\run.py kubernetes\setup\4-labels.sh lb
& $py fabric\apply_secrets.py 4                                                     # passwords, certificate

# Images are not in a registry. Use one tag for all of them, in place of TAG.
docker build -f src/Ticketing.Api/Dockerfile -t ticketing-api:TAG .
docker build -f src/Ticketing.Worker/Dockerfile -t ticketing-worker:TAG .
docker build -f kubernetes/migrate.Dockerfile -t ticketing-migrate:TAG .
docker save -o images.tar ticketing-api:TAG ticketing-worker:TAG ticketing-migrate:TAG
tar -czf images.tgz images.tar
scp -F fabric\.local\servers.cfg images.tgz worker:/tmp/images.tgz
& $py fabric\run.py kubernetes\setup\5-share-images.sh worker
& $py fabric\run.py kubernetes\setup\6-pull-images.sh api1,api2,api3,api4 TAG

ssh -F fabric\.local\servers.cfg lb "mkdir -p /opt/ticketing/k8s"
scp -F fabric\.local\servers.cfg kubernetes\*.yaml lb:/opt/ticketing/k8s/
ssh -F fabric\.local\servers.cfg lb "cd /opt/ticketing/k8s && sudo k3s kubectl apply -f ingress.yaml -f sql.yaml -f services.yaml"
& $py fabric\run.py kubernetes\setup\7-deploy.sh lb TAG 4                           # 4 databases
```

`7-deploy.sh` runs `migrate.yaml` for each database and the reporting database, then `config.yaml`,
`seed.yaml` and `app.yaml`. It replaces
`TAG` and `SHARD` in them. Run it again to deploy a new version.

For load tests: apply `load-test-limits.yaml` before `7-deploy.sh`. `second-ingress.sh` runs Traefik on `worker`
too, and `api-pods.sh 4 4` fixes the number of API pods.

## Adding a shard

**On request:** use `pool` instead of the number of databases, for `apply_secrets.py` and for `7-deploy.sh`. Copy the
folder too: `scp -r -F fabric\.local\servers.cfg kubernetes\shard lb:/opt/ticketing/k8s/`. A SQL Server is then started
on a free `sql` machine when somebody asks for a database, and deleted when somebody approves it
([ADR 0027](../docs/design/adr/0027-one-sql-server-per-shard-on-kubernetes.md)). Change from one way
to the other only with empty databases.

Nothing decides this by itself; a person does
([ADR 0028](../docs/design/adr/0028-shards-are-controlled-by-a-person.md)). The `shardops` deployment carries out
what was asked and nothing more. It is a deployment of its own because it holds the administrator's login and may
delete databases, which the API and the worker must not
([ADR 0024](../docs/design/adr/0024-moving-an-event-between-databases.md)).

```powershell
$ops = "sudo k3s kubectl -n ticketing exec deploy/shardops -- dotnet Ticketing.ShardOps.dll"
ssh -F fabric\.local\servers.cfg lb "$ops list"
ssh -F fabric\.local\servers.cfg lb "$ops add"
ssh -F fabric\.local\servers.cfg lb "$ops move 7 pool2 --why 'sold out, needs room'"
ssh -F fabric\.local\servers.cfg lb "$ops drain pool1"
ssh -F fabric\.local\servers.cfg lb "$ops approve-removal pool1 --by '<your name>'"
```

**By hand, without asking the API:** raise `replicas` of the `sql` StatefulSet, run `migrate.yaml` for the new number, add its connection string
to the `ticketing-shards` secret as `Shards__shard2` and so on, and restart the API and the worker. That secret
also needs `ConnectionStrings__Reporting`, for the reporting database that several shards share
([ADR 0021](../docs/design/adr/0021-lists-and-reports-read-a-copy-of-every-shard.md)). New
events then go to it. Never remove or rename one that has events.
