"""Runs on load1: buys one ticket through the API and prints each step."""
import json,ssl,urllib.request,urllib.parse,urllib.error,uuid,datetime,hmac,hashlib,time,sys
env=dict(l.strip().split("=",1) for l in open("/opt/ticketing/load.env"))
ctx=ssl.create_default_context(cafile="/opt/ticketing/ca.crt"); A="https://api.ticketing.internal"
def call(m,p,b=None,t=None,h=None,raw=None):
    d=raw if raw is not None else (json.dumps(b).encode() if b is not None else None)
    r=urllib.request.Request(A+p,data=d,method=m,headers={"Content-Type":"application/json",**({"Authorization":"Bearer "+t} if t else {}),**(h or {})})
    try:
        with urllib.request.urlopen(r,context=ctx,timeout=20) as x: s=x.read(); return x.status,(json.loads(s) if s else None),x.headers
    except urllib.error.HTTPError as e:
        s=e.read().decode(errors="replace"); return e.code,s[:600],e.headers
def token(u,p):
    d=urllib.parse.urlencode({"grant_type":"password","client_id":"ticketing-web","username":u,"password":p}).encode()
    return json.load(urllib.request.urlopen("https://auth.ticketing.internal/realms/ticketing/protocol/openid-connect/token",data=d,context=ctx))["access_token"]
def key(): return {"Idempotency-Key":str(uuid.uuid4())}
def need(n,r,*ok):
    print("%-22s %s"%(n,r[0])); 
    if r[0] not in ok: print("   ",r[1]); sys.exit(1)
    return r[1]
if __name__=="__main__":
    print("no token -> ",call("GET","/api/v1/products")[0])
    t=token("admin@ticketing.local",env["ADMIN_PASSWORD"]); g=token("gate@ticketing.local",env["GATE_PASSWORD"])
    p=need("create product",call("POST","/api/v1/products",{"venueId":"0194a1b2-c3d4-7000-8000-00000000000a","name":"Smoke test","kind":"Event","defaultSlotCapacity":50},t),201)
    tt=need("create ticket type",call("POST","/api/v1/products/%s/ticket-types"%p["id"],{"code":"ADULT","name":"Adult","basePrice":{"amount":"25.00","currency":"USD"},"minPerOrder":1,"maxPerOrder":10},t),201)
    day=datetime.datetime.now(datetime.timezone.utc).date()
    need("create slot",call("POST","/api/v1/products/%s/slots"%p["id"],{"startDate":str(day),"endDate":str(day),"firstStartTime":"23:00:00","lastStartTime":"23:00:00","intervalMinutes":60,"durationMinutes":50,"salesCloseMinutesBeforeStart":0},t),201)
    need("publish",call("POST","/api/v1/products/%s/publish"%p["id"],None,t),200,204)
    sl=need("list slots",call("GET","/api/v1/products/%s/slots"%p["id"],None,t),200)["items"][0]["id"]
    c=need("cart",call("POST","/api/v1/carts",{"slotId":sl},t,key()),201)
    need("hold",call("POST","/api/v1/carts/%s/items"%c["id"],{"slotId":sl,"ticketTypeId":tt["id"],"quantity":1},t,key()),200)
    o=need("checkout",call("POST","/api/v1/carts/%s/checkout"%c["id"],None,t,key()),202)
    print(json.dumps({k:(v if not isinstance(v,(dict,list)) else "...") for k,v in o.items()})[:400]); print(json.dumps(o.get("order",{}).get("payment"))[:300])
    print("availability",call("GET","/api/v1/slots/%s/availability"%sl,None,t)[1])
    json.dump({"order":o,"slot":sl,"tt":tt["id"]},open("/tmp/smoke.json","w"))