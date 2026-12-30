"""Writes .local/servers.cfg, so ssh can reach a slice's servers by name through FABRIC's gateway.

Usage: ssh_config.py <slice name>, then: ssh -F fabric/.local/servers.cfg lb
"""
import sys

from common import LOCAL, SERVERS, key_file, manager, settings

if len(sys.argv) != 2:
    sys.exit(__doc__)
values = settings()


def entry(name, address, user, key, *more):
    path = key_file(key).replace("\\", "/")
    known = f"{LOCAL}/known_hosts".replace("\\", "/")
    return "\n  ".join([f"Host {name}", f"HostName {address}", f"User {user}", f'IdentityFile "{path}"',
                        "IdentitiesOnly yes", "StrictHostKeyChecking accept-new",
                        f'UserKnownHostsFile "{known}"', "ServerAliveInterval 30", *more])


nodes = manager().get_slice(name=sys.argv[1]).get_nodes()
# The gateway's name stands for several machines, each with its own host key. With one address, ssh can
# go on checking that the key is the same as last time.
address = values.get("FABRIC_BASTION_ADDRESS", "bastion.fabric-testbed.net")
entries = [entry("bastion", address, values["FABRIC_BASTION_USERNAME"], values["FABRIC_BASTION_KEY"],
                 "HostKeyAlias bastion.fabric-testbed.net")]
entries += [entry(n.get_name(), n.get_management_ip(), n.get_username(), values["FABRIC_SLICE_KEY"],
                  "ProxyJump bastion") for n in nodes]
with open(SERVERS, "w", newline="\n") as file:
    file.write("\n".join(entries) + "\n")
print(len(nodes), "servers in", SERVERS)
