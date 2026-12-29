# A second ingress on the worker server, so one 4-core machine doesn't limit the larger tests.
k() { sudo k3s kubectl "$@"; }
k label node --overwrite lb worker ticketing/ingress=true
k -n kube-system patch helmchartconfig traefik --type merge -p '{"spec":{"valuesContent":"nodeSelector: { ticketing/ingress: \"true\" }\ndeployment: { replicas: 2 }\nservice: { type: ClusterIP }\nupdateStrategy: { type: RollingUpdate, rollingUpdate: { maxUnavailable: 1, maxSurge: 0 } }\nports:\n  web: { hostPort: 80 }\n  websecure: { hostPort: 443 }\n"}}'
sleep 15; k -n kube-system rollout status deploy traefik --timeout=90s; k -n kube-system get pods -l app.kubernetes.io/name=traefik -o wide --no-headers | awk '{print $1,$3,$7}'
