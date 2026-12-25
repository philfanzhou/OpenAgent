"""Run the real LoadDriver against a loopback HTTP stub without the load-test stack."""
import base64
import json
import os
import subprocess
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import lt


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        self.rfile.read(int(self.headers.get("Content-Length", 0)))
        self.server.calls.append((self.path, self.headers.get("Authorization"), self.headers.get("X-Conversation-Id")))
        self.send_response(200)
        self.end_headers()
        self.wfile.write(b"event: content\ndata: {}\n\nevent: done\ndata: {}\n\n")

    do_POST = do_GET

    def log_message(self, *args):
        pass


class LoadDriverTests(unittest.TestCase):
    project = lt.REPO / "tools/loadtest/src/LoadDriver"

    @classmethod
    def setUpClass(cls):
        subprocess.run(["dotnet", "build", cls.project, "-c", "Release"], check=True)

    def setUp(self):
        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.target = f"http://127.0.0.1:{server.server_port}"
        self.calls = server.calls = []
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)

    def drive(self, expected=0, **options):
        with tempfile.TemporaryDirectory() as out:
            env = dict(PATH=os.environ["PATH"], HOME=os.environ["HOME"], TARGET=self.target, OUT_DIR=out,
                       USERS="alice,bob", PASSWORD="test-only", MODEL="burst", BURST_SIZE="2")
            env.update(options)
            result = subprocess.run(["dotnet", self.project / "bin/Release/net10.0/LoadDriver.dll"],
                                    env=env, capture_output=True, text=True, timeout=20)
            self.assertEqual(expected, result.returncode, result.stderr)
            output = result.stdout + result.stderr + "".join(p.read_text() for p in Path(out).iterdir())
            for secret in ["test-only", options.get("AUTH")] + [auth for _, auth, _ in self.calls]:
                if secret:
                    self.assertNotIn(secret, output)
            if not expected:
                return json.loads((Path(out) / "summary-run.json").read_text())["options"]["AccountCount"]

    def test_invalid_options_stop_before_network(self):
        for options in (dict(OP="CHAT", CONV_MODE="shared"), dict(OP="unknown"), dict(AUTH=":bad-header"),
                        dict(OP="get", GET_PATH="/history/{conv}", CONV_IDS="first,second"),
                        dict(OP="get", GET_PATH="/history/{conv}", CONV_MODE="SHARED")):
            with self.subTest(options=options):
                self.drive(expected=2, **options)
                self.assertEqual([], self.calls)

    def test_chat_and_cancel_use_worker_account(self):
        self.assertEqual(2, self.drive(OP=" CHAT ", CONV_MODE="worker", ABORT_AFTER_CONTENT="1", CANCEL_API="1"))
        accounts = ["Basic " + base64.b64encode(f"{user}:test-only".encode()).decode() for user in ("alice", "bob")]
        self.assertCountEqual(accounts, [auth for path, auth, _ in self.calls if path.endswith("/agents")])
        chats = [(auth, conv) for path, auth, conv in self.calls if path.endswith("/chat/stream")]
        self.assertCountEqual(accounts, [auth for auth, _ in chats])
        self.assertEqual(2, len({conv for _, conv in chats}))
        self.assertCountEqual(chats, [(auth, path.split("/")[-2]) for path, auth, _ in self.calls if path.endswith("/cancel")])

    def test_auth_overrides_users_for_single_account_get(self):
        self.assertEqual(1, self.drive(OP="GET", AUTH="Bearer test-token", GET_PATH="/history/{conv}", CONV_IDS="first"))
        self.assertEqual([("/history/first", "Bearer test-token", None)] * 2, self.calls[1:])

    def test_generator_omits_credentials_from_arguments_and_manifest(self):
        private = dict(USER="one", USERS="two,three", PASSWORD="test-only", AUTH="Bearer test-token")
        args, env, public = lt.generator_args(dict(private, MODEL="burst"))
        self.assertEqual({"MODEL": "burst"}, public)
        for key, value in private.items():
            self.assertEqual(value, env[key])
            self.assertIn(key, args)
            self.assertNotIn(value, " ".join(args))


if __name__ == "__main__":
    unittest.main()
