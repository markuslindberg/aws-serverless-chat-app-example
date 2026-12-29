"""One signed send or receive against a deployed demo endpoint."""

import argparse
import re

from botocore.auth import SigV4Auth
from botocore.awsrequest import AWSRequest
from botocore.session import get_session
from websockets.sync.client import connect

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("url")
parser.add_argument("message", nargs="?")
args = parser.parse_args()
endpoint = re.fullmatch(
    r"wss://[a-z0-9]+\.execute-api\.(eu-north-1|eu-central-1)\.amazonaws\.com/chat",
    args.url,
)
if not endpoint:
    parser.error("Use the exported regional WebSocket URL")
credentials = get_session().get_credentials()
if not credentials:
    parser.error("Select a temporary AWS profile")
request = AWSRequest(method="GET", url=args.url.replace("wss:", "https:"))
SigV4Auth(credentials.get_frozen_credentials(), "execute-api", endpoint[1]).add_auth(request)
with connect(args.url, additional_headers=dict(request.headers)) as socket:
    if args.message is None:
        print(socket.recv(timeout=120))
    else:
        socket.send(args.message)
