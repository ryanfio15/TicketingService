"""Runs on load1. events.py <count>: makes that many events of 100,000 tickets and writes events.env."""
from smoke import *
from zoneinfo import ZoneInfo
n=int(sys.argv[1]); t=token("admin@ticketing.local",env["ADMIN_PASSWORD"])
def quiet(r,*ok):
    if r[0] not in ok: print(r[:2]); sys.exit(1)
    return r[1]
v=[x for x in quiet(call("GET","/api/v1/venues?limit=50",None,t),200)["items"] if x["name"]=="Load test arena"]
v=v[0]["id"] if v else quiet(call("POST","/api/v1/venues",{"name":"Load test arena","timeZoneId":"America/New_York","maxCapacity":100000},t),201)["id"]
d=str((datetime.datetime.now(ZoneInfo("America/New_York"))+datetime.timedelta(days=2)).date()); S=[];T=[]
for i in range(n):
    p=quiet(call("POST","/api/v1/products",{"venueId":v,"name":"Load event %d"%i,"kind":"Event","defaultSlotCapacity":100000},t),201)["id"]
    T.append(quiet(call("POST","/api/v1/products/%s/ticket-types"%p,{"code":"ADULT","name":"Adult","basePrice":{"amount":"25.00","currency":"USD"},"minPerOrder":1,"maxPerOrder":10},t),201)["id"])
    quiet(call("POST","/api/v1/products/%s/slots"%p,{"startDate":d,"endDate":d,"firstStartTime":"19:00:00","lastStartTime":"19:00:00","intervalMinutes":60,"durationMinutes":50,"salesCloseMinutesBeforeStart":0},t),201)
    quiet(call("POST","/api/v1/products/%s/publish"%p,None,t),200,204)
    S.append(quiet(call("GET","/api/v1/products/%s/slots"%p,None,t),200)["items"][0]["id"])
open("events.env","w").write("SLOTS=%s\nTYPES=%s\n"%(",".join(S),",".join(T))); print(n,"events")
