"""Shared setup: reads your settings from fabric/.env and logs in to FABRIC."""
import os
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
LOCAL = os.path.join(HERE, ".local")  # generated files; ignored by git
SERVERS = os.path.join(LOCAL, "servers.cfg").replace("\\", "/")
os.makedirs(LOCAL, exist_ok=True)

_original = tempfile.NamedTemporaryFile


class _TemporaryFile:
    """Windows cannot open a NamedTemporaryFile twice, which FABlib does. This one is kept when it
    is closed, and deleted when the with-block ends."""

    def __init__(self, *args, **kwargs):
        kwargs.pop("delete", None)
        self.file = _original(*args, delete=False, **kwargs)
        self.name = self.file.name

    def __enter__(self):
        return self

    def __getattr__(self, name):
        return getattr(self.file, name)

    def __exit__(self, *_):
        self.file.close()
        try:
            os.unlink(self.name)
        except OSError:
            pass


def settings():
    """The values in fabric/.env. See README.md for the list."""
    path = os.path.join(HERE, ".env")
    if not os.path.exists(path):
        raise SystemExit("fabric/.env is missing. README.md says what to put in it.")
    with open(path, encoding="utf-8-sig") as file:
        pairs = [line.strip().split("=", 1) for line in file if "=" in line and not line.startswith("#")]
    return {name.strip(): value.strip() for name, value in pairs}


def token_file():
    return os.path.join(settings()["FABRIC_FOLDER"], ".fabric", "id_token.json")


def key_file(name):
    return os.path.join(settings()["FABRIC_FOLDER"], ".ssh", name)


def manager():
    """A FABlib connection. Run renew.py first if the token has expired."""
    values = settings()
    tempfile.NamedTemporaryFile = _TemporaryFile
    os.environ["FABRIC_SLICE_PRIVATE_KEY_FILE"] = key_file(values["FABRIC_SLICE_KEY"])
    os.environ["FABRIC_SLICE_PUBLIC_KEY_FILE"] = key_file(values["FABRIC_SLICE_KEY"] + ".pub")
    os.environ["FABRIC_BASTION_SSH_CONFIG_FILE"] = os.path.join(LOCAL, "ssh_config")
    os.environ.setdefault("HOME", LOCAL)

    from fabrictestbed_extensions.fablib.fablib import FablibManager

    return FablibManager(
        fabric_rc=os.path.join(LOCAL, "none_rc"),
        credmgr_host="cm.fabric-testbed.net",
        orchestrator_host="orchestrator.fabric-testbed.net",
        core_api_host="uis.fabric-testbed.net",
        am_host="artifacts.fabric-testbed.net",
        token_location=token_file(),
        project_id=values["FABRIC_PROJECT_ID"],
        bastion_username=values["FABRIC_BASTION_USERNAME"],
        bastion_key_location=key_file(values["FABRIC_BASTION_KEY"]),
        log_file=os.path.join(LOCAL, "fablib.log"),
        data_dir=LOCAL,
        auto_token_refresh=False)


def show(slice_):
    """Prints a slice, its lease end and its servers."""
    print(slice_.get_name(), slice_.get_state(), "lease ends", slice_.get_lease_end())
    for node in slice_.get_nodes():
        print("  ", node.get_name(), node.get_host(), node.get_cores(), "cores", node.get_ram(), "GB RAM",
              node.get_disk(), "GB disk", node.get_reservation_state(), (node.get_error_message() or "")[:300])
