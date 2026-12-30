# deploy.sh tag shards: migrate each shard, seed, roll out. Reads the manifests in /opt/ticketing/k8s.
# With "pool" for shards there is one, and the others are added on request through the admin API (ADR 0028).
set -e; cd /opt/ticketing/k8s; T=$1; N=$2; P=; [ "$N" = pool ] && { P=1; N=1; }; k() { sudo k3s kubectl -n ticketing "$@"; }
k scale sts sql --replicas=$N; sleep 2; k rollout status sts sql --timeout=180s | tail -1
# migrate name pod database
migrate() { k delete job migrate-$1 --ignore-not-found >/dev/null; sed "s/JOBNAME/$1/g;s/SHARDS/${P:+1}$N/g;s/SHARD/$2/g;s/DBNAME/$3/g;s/TAG/$T/g" migrate.yaml | k apply -f - >/dev/null; }
J=$(seq 0 $((N-1))); for i in $J; do migrate $i $i Ticketing; done
# Lists and reports have their own database, next to the control database. One shard does not need it.
if [ $N -gt 1 ] || [ $P ]; then migrate reporting 0 TicketingReporting; J="$J reporting"; fi
for i in $J; do k wait --for=condition=complete job/migrate-$i --timeout=180s || { k logs job/migrate-$i --all-containers | tail -20; exit 1; }; done
k apply -f config.yaml >/dev/null; k delete job seed --ignore-not-found >/dev/null; sed "s/TAG/$T/g" seed.yaml | k apply -f - >/dev/null; k wait --for=condition=complete job/seed --timeout=90s || { k logs job/seed | tail -5 | cut -c1-400; exit 1; }
sed "s/TAG/$T/g" app.yaml | k apply -f - ; k rollout restart deploy api worker >/dev/null; k rollout status deploy api --timeout=180s | tail -1; k rollout status deploy worker --timeout=90s | tail -1
# shardops starts and deletes these SQL Servers when somebody asks it to (ADR 0027, ADR 0028).
if [ $P ]; then
  k create configmap ticketing-shard-manifests --from-file=shard --dry-run=client -o yaml | k apply -f - >/dev/null
  sed "s/TAG/$T/g" shardops.yaml | k apply -f - >/dev/null; k rollout restart deploy shardops >/dev/null; k rollout status deploy shardops --timeout=90s | tail -1
fi
k get pods -o wide; k get hpa
curl -s -o /dev/null -w 'ready %{http_code}\n' --cacert /opt/ticketing/tls/ca.crt https://api.ticketing.internal/health/ready
