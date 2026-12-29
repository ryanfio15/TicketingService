"""Reserves servers for 72 hours. Usage: create.py <plan> [--submit]

Without --submit it only checks the request with FABlib and reserves nothing.
"""
import sys

from common import manager, show

# name, cores, disk in GB, machine at the site (None = FABRIC chooses). All have 8 GB of RAM: the
# project may not reserve more.
PHASE1 = [("lb", 4, 50, None), ("api1", 8, 50, None), ("api2", 8, 50, None), ("worker", 8, 50, None),
          ("sql", 16, 100, None), ("load", 8, 50, None)]

# Each database has a machine, and so a disk, to itself. Sharing one made all four databases slow.
CERN = ([("lb", 4, 50, "w1")]
        + [(f"api{i}", 8, 50, "w1") for i in (1, 2, 3, 4)]
        + [("worker", 8, 50, "w5")]
        + [("sql1", 16, 100, "w2"), ("sql2", 16, 100, "w3"), ("sql3", 16, 100, "w4"), ("sql4", 16, 100, "w6")]
        + [(f"load{i}", 8, 50, "w1") for i in (1, 2)])

# plan: slice name, site, servers
PLANS = {
    "phase1": ("ticketing-m6", "MICH", PHASE1),
    "cern": ("ticketing-cern", "CERN", CERN),
}

if len(sys.argv) < 2 or sys.argv[1] not in PLANS:
    sys.exit(f"{__doc__}\nPlans: {', '.join(PLANS)}")
name, site, servers = PLANS[sys.argv[1]]
submit = "--submit" in sys.argv
print(name, "at", site, "-", len(servers), "servers,", sum(s[1] for s in servers), "cores")

fablib = manager()
if submit and any(s.get_name() == name for s in fablib.get_slices()):
    sys.exit("This slice already exists. Not creating another.")

slice_ = fablib.new_slice(name=name)
ports = []
for server, cores, disk, machine in servers:
    place = {"host": f"{site.lower()}-{machine}.fabric-testbed.net"} if machine else {}
    node = slice_.add_node(name=server, site=site, cores=cores, ram=8, disk=disk, image="docker_ubuntu_22", **place)
    ports.append(node.add_component(model="NIC_Basic", name="nic").get_interfaces()[0])
slice_.add_l2network(name="private", interfaces=ports, type="L2Bridge")

valid, errors = slice_.validate(raise_exception=False)
print("valid:", valid, errors or "")
if not valid:
    sys.exit(1)
if not submit:
    sys.exit("Nothing reserved. Add --submit to reserve these servers.")

try:
    slice_.submit(wait=True, wait_timeout=1500, progress=False, lease_in_hours=72)
except Exception as error:
    print("submit:", type(error).__name__, str(error)[:600])
show(fablib.get_slice(name=name))
