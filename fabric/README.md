# FABRIC scripts

Python scripts that reserve and manage the test servers on [FABRIC](https://portal.fabric-testbed.net). They use
FABRIC's own library, FABlib. The Kubernetes files that then run on those servers are in [`kubernetes`](../kubernetes/README.md).

## Setup

You need Python 3.11, a FABRIC project, and a folder with your token (`.fabric\id_token.json`) and SSH keys
(`.ssh`), both from the FABRIC portal.

```powershell
py -3.11 -m venv fabric\.local\venv
fabric\.local\venv\Scripts\pip install fabrictestbed-extensions==2.1.0
```

Create `fabric\.env`. Git ignores it, and `.local`, where the scripts keep logs, passwords and SSH settings.

```
FABRIC_FOLDER=C:\path\to\your\fabric\folder
FABRIC_PROJECT_ID=<project id from the portal>
FABRIC_BASTION_USERNAME=<bastion login from the portal>
FABRIC_BASTION_KEY=<file name of the bastion key in .ssh>
FABRIC_BASTION_ADDRESS=<optional: one address of bastion.fabric-testbed.net, if ssh says its host key changed>
FABRIC_SLICE_KEY=<file name of the server key in .ssh>
```

## Use

```powershell
$py = "fabric\.local\venv\Scripts\python.exe"
& $py fabric\renew.py                        # renew the login token
& $py fabric\status.py                       # slices, servers and when each lease ends
& $py fabric\capacity.py CERN                # free cores and disk per machine
& $py fabric\create.py cern                  # check the request; reserves nothing
& $py fabric\create.py cern --submit         # reserve 12 servers for 72 hours
& $py fabric\ssh_config.py ticketing-cern    # lets ssh reach the servers by name
ssh -F fabric\.local\servers.cfg lb
& $py fabric\run.py some-script.sh api1,api2 # run a shell script on several servers
& $py fabric\delete.py ticketing-cern        # delete the servers; asks for the name first
```

After Kubernetes is installed on `lb`:

| Script | What it does |
| --- | --- |
| `join_token.py` | Copies the cluster's join token from `lb` to the other servers |
| `apply_secrets.py 4` | Creates the Kubernetes secrets for four databases |
| `smoke.py` | Copy to `load1`. Buys one ticket through the API |
| `events.py 20` | Copy to `load1` with `smoke.py`. Makes 20 events for the load tests |

The shell scripts that install Kubernetes on the servers are in `kubernetes\setup`.
