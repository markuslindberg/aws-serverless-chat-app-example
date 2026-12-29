"""One signed send or receive against a deployed demo endpoint."""

import argparse
import re

from botocore.auth import SigV4Auth
from botocore.awsrequest import AWSRequest
from botocore.session import get_session
from websockets.sync.client import ClientConnection, connect

ENDPOINT = re.compile(
    r"wss://[a-z0-9]+\.execute-api\.(eu-north-1|eu-central-1)\.amazonaws\.com/chat",
)


def endpoint_region(url: str) -> str:
    endpoint = ENDPOINT.fullmatch(url)
    if not endpoint:
        raise ValueError("Use the exported regional WebSocket URL")
    return endpoint[1]


def signed_connect(url: str) -> ClientConnection:
    region = endpoint_region(url)
    credentials = get_session().get_credentials()
    if not credentials:
        raise RuntimeError("Select a temporary AWS profile")
    request = AWSRequest(method="GET", url=url.replace("wss:", "https:", 1))
    SigV4Auth(credentials.get_frozen_credentials(), "execute-api", region).add_auth(request)
    return connect(url, additional_headers=dict(request.headers))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("url")
    parser.add_argument("message", nargs="?")
    args = parser.parse_args()
    try:
        connection = signed_connect(args.url)
    except (ValueError, RuntimeError) as error:
        parser.error(str(error))
    with connection as socket:
        if args.message is None:
            print(socket.recv(timeout=120))
        else:
            socket.send(args.message)


if __name__ == "__main__":
    main()
