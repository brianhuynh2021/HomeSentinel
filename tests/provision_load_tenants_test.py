#!/usr/bin/env python3
"""Offline contract test for the multi-tenant k6 token-pool provisioner."""
import json
import pathlib
import sys
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "scripts"))
from provision_load_tenants import HomesentinelClient, provision


class State:
    logins = []
    tenants = []
    members = []
    throttled = False


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0"))))
        if self.path == "/api/auth/login":
            if not State.throttled:
                State.throttled = True
                self.send_response(429)
                self.send_header("Retry-After", "0")
                self.end_headers()
                return
            State.logins.append(body)
            self.reply(200, {"accessToken": f"token-{len(State.logins)}"})
        elif self.path == "/api/auth/tenants":
            tenant_id = f"tenant-{len(State.tenants) + 1}"
            State.tenants.append((body, self.headers.get("Authorization")))
            self.reply(201, {"tenantId": tenant_id})
        elif self.path == "/api/auth/users":
            State.members.append((body, self.headers.get("Authorization")))
            self.reply(201, {"username": body["username"]})
        else:
            self.reply(404, {})

    def reply(self, status, body):
        payload = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)


State.logins = []
State.tenants = []
State.members = []
State.throttled = False
server = HTTPServer(("127.0.0.1", 0), Handler)
thread = threading.Thread(target=server.serve_forever, daemon=True)
thread.start()
try:
    with tempfile.TemporaryDirectory() as directory:
        output = pathlib.Path(directory) / "token-pool.json"
        result = provision(HomesentinelClient(f"http://127.0.0.1:{server.server_port}"), 2, "owner", "password", output)
        tokens = json.loads(result.read_text())
        assert len(tokens) == 2 and len(set(tokens)) == 2, tokens
        assert result.stat().st_mode & 0o777 == 0o600
        assert len(State.tenants) == 2 and len(State.members) == 2
        assert [login["username"] for login in State.logins].count("owner") == 3
        assert all(member[0]["role"] == "member" for member in State.members)
        tenant_count, member_count = len(State.tenants), len(State.members)
        try:
            provision(HomesentinelClient(f"http://127.0.0.1:{server.server_port}"), 1, "owner", "password", output)
        except FileExistsError:
            pass
        else:
            raise AssertionError("provisioner overwrote a token pool without --overwrite")
        assert len(State.tenants) == tenant_count and len(State.members) == member_count
        try:
            provision(HomesentinelClient(f"http://127.0.0.1:{server.server_port}"), 101, "owner", "password", output)
        except ValueError:
            pass
        else:
            raise AssertionError("provisioner accepted a token pool too large for the 15-minute session lifetime")
        assert len(State.tenants) == tenant_count and len(State.members) == member_count
finally:
    server.shutdown()
    thread.join(timeout=2)
    server.server_close()

print("PASS: multi-tenant token provisioning, login throttling retry, private file permissions, and overwrite protection")
