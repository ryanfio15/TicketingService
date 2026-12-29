"""Runs a local shell script on several servers at once. Usage: run.py <script> <host,host,...> [arguments]"""
import concurrent.futures
import os
import subprocess
import sys

from common import SERVERS

if len(sys.argv) < 3:
    sys.exit(__doc__)
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
script, hosts, arguments = sys.argv[1], sys.argv[2].split(","), sys.argv[3:]
with open(script, "rb") as file:
    content = file.read().replace(b"\r\n", b"\n")
remote = "/tmp/" + os.path.basename(script)


def go(host):
    result = subprocess.run(["ssh", "-F", SERVERS, host, f"cat > {remote} && bash {remote} {' '.join(arguments)}"],
                            input=content, capture_output=True, timeout=1500)
    return host, result


failed = False
with concurrent.futures.ThreadPoolExecutor(12) as pool:
    for host, result in pool.map(go, hosts):
        print(f"== {host} exit={result.returncode}")
        print(result.stdout.decode(errors="replace").rstrip())
        if result.stderr.strip():
            print("  stderr:", result.stderr.decode(errors="replace").strip()[-1500:])
        failed |= result.returncode != 0
sys.exit(int(failed))
