"""Creates the Kubernetes secrets and puts the load test logins on load1 and load2.

Usage: apply_secrets.py [number of databases | pool]. With "pool" the shard controller adds the databases after the
first one by itself. Passwords are generated once and kept only in
.local/secrets.json and in the cluster.
"""
import json,secrets,os,subprocess,sys
from common import HERE,LOCAL,SERVERS as C
REPO=os.path.dirname(HERE); F=os.path.join(LOCAL,"secrets.json")
if not os.path.exists(F):
    p=lambda:"Aa1"+secrets.token_hex(16)
    d={k:p() for k in("sa","app","redis","rabbit","kcadmin","admin","gate","cadmin","cpartner")}; d["master"]=p()+p(); json.dump(d,open(F,"w"))
s=json.load(open(F))
def ssh(h,cmd,data=None):
    r=subprocess.run(["ssh","-F",C,h,cmd],input=data,capture_output=True)
    if r.returncode: sys.exit(h+": "+r.stderr.decode()[-400:])
    return r.stdout
ssh("lb","""set -e; umask 077; mkdir -p /opt/ticketing/tls; cd /opt/ticketing/tls; [ -f ca.crt ] && exit 0
openssl req -x509 -newkey rsa:3072 -nodes -days 30 -keyout ca.key -out ca.crt -subj "/CN=Ticketing test CA" 2>/dev/null
openssl req -newkey rsa:2048 -nodes -keyout server.key -out s.csr -subj "/CN=api.ticketing.internal" 2>/dev/null
printf 'subjectAltName=DNS:api.ticketing.internal,DNS:auth.ticketing.internal\nbasicConstraints=CA:FALSE\n' > ext
openssl x509 -req -in s.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 20 -extfile ext -out server.crt 2>/dev/null""")
ca=ssh("lb","cat /opt/ticketing/tls/ca.crt").decode()
realm=json.load(open(REPO+"/docker/keycloak/ticketing-realm.json",encoding="utf-8-sig"))
for u in realm["users"]:
    if u.get("credentials"): u["credentials"]=[{"type":"password","value":s["admin" if u["username"].startswith("admin") else "gate"],"temporary":False}]
for c in realm["clients"]:
    if c.get("secret"): c["secret"]=s["cadmin" if c["clientId"]=="ticketing-admin" else "cpartner"]
realm["sslRequired"]="external"
def at(server,name="Ticketing",admin=False): return f"Server={server},1433;Database={name};User Id={'sa' if admin else 'ticketing_app'};Password={s['sa' if admin else 'app']};Encrypt=True;TrustServerCertificate=True"
db=lambda i,name="Ticketing",admin=False:at(f"sql-{i}.sql",name,admin)
N="ticketing"
def sec(n,d): return {"apiVersion":"v1","kind":"Secret","metadata":{"name":n,"namespace":N},"stringData":d}
items=[{"apiVersion":"v1","kind":"Namespace","metadata":{"name":N}},
 {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"ticketing-ca","namespace":N},"data":{"ca.crt":ca}},
 sec("sql-admin",{"password":s["sa"]}),sec("sql-app",{"password":s["app"]}),
 sec("redis-config",{"redis.conf":f"appendonly yes\nrequirepass {s['redis']}\nprotected-mode no\n"}),
 sec("rabbitmq",{"RABBITMQ_DEFAULT_USER":"ticketing","RABBITMQ_DEFAULT_PASS":s["rabbit"]}),
 sec("keycloak",{"KC_BOOTSTRAP_ADMIN_USERNAME":"admin","KC_BOOTSTRAP_ADMIN_PASSWORD":s["kcadmin"],"KC_HTTP_ENABLED":"true","KC_PROXY_HEADERS":"xforwarded","KC_HOSTNAME":"https://auth.ticketing.internal","KC_DB":"dev-file"}),
 sec("keycloak-realm",{"ticketing-realm.json":json.dumps(realm)}),
 sec("ticketing",{"ConnectionStrings__Ticketing":db(0),"ConnectionStrings__Redis":f"redis:6379,password={s['redis']}","ConnectionStrings__RabbitMq":f"amqp://ticketing:{s['rabbit']}@rabbitmq:5672","Signing__MasterKey":s["master"]}),
 sec("ticketing-api",{"Keycloak__AdminClientSecret":s["cadmin"]})]
pool=sys.argv[1:]==["pool"]
shards=int(sys.argv[1]) if len(sys.argv)>1 and not pool else 1
more={f"Shards__shard{i+1}":db(i) for i in range(1,shards)}
if pool:
    # The controller fills in the name. Only it gets the administrator's login.
    more["ShardPool__ConnectionPattern"]=at("sql-{name}")
    items.append(sec("ticketing-controller",{"ConnectionStrings__Ticketing":db(0,admin=True),"ConnectionStrings__Reporting":db(0,"TicketingReporting",True),"ShardPool__ConnectionPattern":at("sql-{name}",admin=True),"ShardPool__SellerPattern":at("sql-{name}")}))
if more: more["ConnectionStrings__Reporting"]=db(0,"TicketingReporting")
items.append(sec("ticketing-shards",more))
# Applying adds and changes entries but leaves old ones, and the API would try to sell on a database that is gone.
ssh("lb","sudo k3s kubectl -n ticketing delete secret ticketing-shards --ignore-not-found")
print(ssh("lb","sudo k3s kubectl apply --server-side --force-conflicts -f -",json.dumps({"apiVersion":"v1","kind":"List","items":items}).encode()).decode())
print(ssh("lb","cd /opt/ticketing/tls; sudo k3s kubectl -n ticketing create secret tls ticketing-tls --cert=server.crt --key=server.key --dry-run=client -o yaml | sudo k3s kubectl apply -f -").decode())
for h in("load1","load2"):
    ssh(h,"umask 077; cat > /opt/ticketing/load.env",f"ADMIN_PASSWORD={s['admin']}\nGATE_PASSWORD={s['gate']}\n".encode()); ssh(h,"cat > /opt/ticketing/ca.crt",ca.encode())
