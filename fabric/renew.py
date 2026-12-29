"""Renews the FABRIC login token when it has less than 45 minutes left. Never prints the token."""
import base64
import datetime
import json

from fabrictestbed.external_api.credmgr_client import CredmgrClient

from common import settings, token_file


def read(name):
    with open(token_file()) as file:
        return json.load(file)[name]


def expiry():
    payload = read("id_token").split(".")[1]
    payload += "=" * (-len(payload) % 4)
    seconds = json.loads(base64.urlsafe_b64decode(payload))["exp"]
    return datetime.datetime.fromtimestamp(seconds, datetime.timezone.utc)


now = datetime.datetime.now(datetime.timezone.utc)
if expiry() - now < datetime.timedelta(minutes=45):
    try:
        CredmgrClient("cm.fabric-testbed.net", retries=0).refresh(
            refresh_token=read("refresh_token"), project_id=settings()["FABRIC_PROJECT_ID"],
            scope="all", file_path=token_file())
        print("renewed")
    except Exception as error:
        print("could not renew:", type(error).__name__, str(error)[:300])
print("token expires", expiry().isoformat(), "valid" if expiry() > now else "EXPIRED")
