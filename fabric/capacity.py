"""Shows free cores and disk on every machine of a site. Changes nothing. Usage: capacity.py CERN"""
import json
import sys

from common import manager

if len(sys.argv) != 2:
    sys.exit(__doc__)
site = sys.argv[1].lower()
for host in sorted(json.loads(manager().list_hosts(output="json", quiet=True) or "[]"), key=lambda h: h["name"]):
    if host["name"].lower().startswith(site + "-"):
        print(host["name"], host.get("state"), "| free cores", host["cores_available"], "| free RAM",
              host["ram_available"], "GB | free disk", host["disk_available"], "of", host.get("disk_capacity"), "GB")
