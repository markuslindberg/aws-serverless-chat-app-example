import io
import unittest
from contextlib import redirect_stdout
from unittest.mock import patch

from botocore.credentials import Credentials

import client
import smoke


class ClientTests(unittest.TestCase):
    def setUp(self):
        session = self.enterContext(patch("client.get_session"))
        session.return_value.get_credentials.return_value = Credentials(
            "example-key", "example-secret", "example-session-token"
        )
        self.connect = self.enterContext(patch("client.connect"))
        self.socket = self.connect.return_value.__enter__.return_value
        self.url = "wss://example.execute-api.eu-central-1.amazonaws.com/chat"

    def test_one_shot_send_uses_regional_auth_headers(self):
        with patch("sys.argv", ["client.py", self.url, "hello Bob"]):
            client.main()
        args, kwargs = self.connect.call_args
        self.assertEqual((self.url,), args)
        headers = kwargs["additional_headers"]
        self.assertIn("/eu-central-1/execute-api/", headers["Authorization"])
        self.assertEqual("example-session-token", headers["X-Amz-Security-Token"])
        self.socket.send.assert_called_once_with("hello Bob")
        self.socket.recv.assert_not_called()

    def test_receive_prints_the_frame(self):
        self.socket.recv.return_value = '{"data":"hello Bob"}'
        output = io.StringIO()
        with patch("sys.argv", ["client.py", self.url]), redirect_stdout(output):
            client.main()
        self.assertEqual('{"data":"hello Bob"}\n', output.getvalue())
        self.socket.recv.assert_called_once_with(timeout=120)
        self.socket.send.assert_not_called()

    def test_invalid_endpoint_never_opens_a_socket(self):
        with self.assertRaisesRegex(ValueError, "exported regional WebSocket URL"):
            client.signed_connect("wss://example.com/chat")
        self.connect.assert_not_called()

    def test_smoke_fails_on_sender_echo(self):
        receiver = self.connect.return_value
        receiver.recv.return_value = '{"data":"demo"}'
        self.socket.recv.return_value = '{"data":"demo"}'
        with self.assertRaisesRegex(RuntimeError, "expected no echo"):
            smoke.verify_delivery("demo", self.socket, receiver)
        receiver.recv.assert_called_once_with(timeout=15)
        self.socket.recv.assert_called_once_with(timeout=2)

    def test_smoke_accepts_delivery_to_each_recipient_without_echo(self):
        first = self.connect.return_value
        second = self.connect
        first.recv.return_value = second.recv.return_value = '{"data":"demo"}'
        self.socket.recv.side_effect = TimeoutError
        smoke.verify_delivery("demo", self.socket, first, second)
        self.socket.send.assert_called_once_with("demo")
        for receiver in (first, second):
            receiver.recv.assert_called_once_with(timeout=15)
