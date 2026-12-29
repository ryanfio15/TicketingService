# pods.sh min max: how many API pods the autoscaler may use.
sudo k3s kubectl -n ticketing patch hpa api --type merge -p "{\"spec\":{\"minReplicas\":$1,\"maxReplicas\":$2}}"
ok=1; for i in $(seq 40); do r=$(sudo k3s kubectl -n ticketing get deploy api -o jsonpath='{.status.readyReplicas}/{.status.replicas}'); case $r in */*) n=${r#*/}; [ "${r%/*}" = "$n" ] && [ "$n" -ge $1 ] && [ "$n" -le $2 ] && ok=0 && break;; esac; sleep 3; done; echo "api pods $r"; exit $ok
