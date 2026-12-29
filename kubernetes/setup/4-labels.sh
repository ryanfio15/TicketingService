# Run on lb once all ten servers have joined: says what each server is for.
k() { sudo k3s kubectl "$@"; }
for i in $(seq 30); do [ $(k get nodes --no-headers | grep -c ' Ready') = 10 ] && break; sleep 2; done
k label node --overwrite lb ticketing/role=edge; k label node --overwrite worker ticketing/role=services; k label node --overwrite api1 api2 api3 api4 ticketing/role=api; k label node --overwrite sql1 sql2 sql3 sql4 ticketing/role=sql
k taint node --overwrite sql1 sql2 sql3 sql4 ticketing/role=sql:NoSchedule; k get nodes -L ticketing/role; k get pods -A -o wide
