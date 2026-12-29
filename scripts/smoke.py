"""Verify signed chat delivery in a separately authorized two-region demo."""

import argparse
import json
from uuid import uuid4

from websockets.exceptions import InvalidStatus
from websockets.sync.client import ClientConnection, connect

from client import endpoint_region, signed_connect


def verify_unsigned_denied(url: str) -> None:
    try:
        with connect(url):
            raise RuntimeError("Unsigned handshake unexpectedly succeeded")
    except InvalidStatus as error:
        if error.response.status_code != 403:
            raise


def verify_delivery(
    message: str, sender: ClientConnection, *receivers: ClientConnection
) -> None:
    sender.send(message)
    for receiver in receivers:
        if json.loads(receiver.recv(timeout=15)) != {"data": message}:
            raise RuntimeError("Unexpected callback; use a room isolated from other traffic")
    try:
        sender.recv(timeout=2)
    except TimeoutError:
        return
    raise RuntimeError("Sender received a callback; expected no echo")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("north_url")
    parser.add_argument("central_url")
    args = parser.parse_args()
    if (
        endpoint_region(args.north_url) != "eu-north-1"
        or endpoint_region(args.central_url) != "eu-central-1"
    ):
        parser.error("Pass the Stockholm endpoint first and Frankfurt endpoint second")

    for url in (args.north_url, args.central_url):
        verify_unsigned_denied(url)
    print("Both regions rejected unsigned handshakes")

    marker = uuid4().hex
    with (
        signed_connect(args.north_url) as north,
        signed_connect(args.north_url) as north_peer,
        signed_connect(args.central_url) as central,
        signed_connect(args.central_url) as central_peer,
    ):
        verify_delivery(f"chat-smoke-north-{marker}", north, north_peer, central, central_peer)
        verify_delivery(f"chat-smoke-central-{marker}", central, central_peer, north, north_peer)
    print("Both regions delivered locally and to peers; no sender received an echo within 2 seconds")


if __name__ == "__main__":
    main()
