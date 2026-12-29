# deploy.sh tag shards: migrate each shard, seed, roll out. Reads the manifests in /opt/ticketing/k8s.
set -e; cd /opt/ticketing/k8s; T=$1; N=$2; k() { sudo k3s kubectl -n ticketing "$@"; }
k scale sts sql --replicas=$N; sleep 2; k rollout status sts sql --timeout=180s | tail -1
for i in $(seq 0 $((N-1))); do k delete job migrate-$i --ignore-not-found >/dev/null; sed "s/SHARD/$i/g;s/TAG/$T/g" migrate.yaml | k apply -f - >/dev/null; done
for i in $(seq 0 $((N-1))); do k wait --for=condition=complete job/migrate-$i --timeout=180s || { k logs job/migrate-$i --all-containers | tail -20; exit 1; }; done
k apply -f config.yaml >/dev/null; k delete job seed --ignore-not-found >/dev/null; sed "s/TAG/$T/g" seed.yaml | k apply -f - >/dev/null; k wait --for=condition=complete job/seed --timeout=90s || { k logs job/seed | tail -5 | cut -c1-400; exit 1; }
sed "s/TAG/$T/g" app.yaml | k apply -f - ; k rollout restart deploy api worker >/dev/null; k rollout status deploy api --timeout=180s | tail -1; k rollout status deploy worker --timeout=90s | tail -1
k get pods -o wide; k get hpa
curl -s -o /dev/null -w 'ready %{http_code}\n' --cacert /opt/ticketing/tls/ca.crt https://api.ticketing.internal/health/ready
