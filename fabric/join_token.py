"""Copies the cluster join token from lb to the other servers without printing it."""
import subprocess,concurrent.futures as c
from common import SERVERS as C
t=subprocess.run(["ssh","-F",C,"lb","cat /opt/ticketing/k3s.token"],capture_output=True,check=True).stdout
def go(h): return h,subprocess.run(["ssh","-F",C,h,"umask 077; cat > /opt/ticketing/k3s.token"],input=t,capture_output=True).returncode
with c.ThreadPoolExecutor(9) as x: print(list(x.map(go,["api1","api2","api3","api4","worker","sql1","sql2","sql3","sql4"])))
