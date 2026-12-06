#!/usr/bin/env python3
"""Create local synthetic households and a private k6 bearer-token pool."""
import argparse
import json
import os
import pathlib
import secrets
import string
import tempfile
import time
import urllib.error
import urllib.request
import uuid


def local_settings(repo_root):
    values = {}
    env_file = repo_root / ".env"
    if env_file.exists():
        for line in env_file.read_text().splitlines():
            if line.strip() and not line.lstrip().startswith("#") and "=" in line:
                key, value = line.split("=", 1)
                values[key.strip()] = value.strip().strip('"').strip("'")
    return values


class HomesentinelClient:
    def __init__(self, base_url):
        self.base = base_url.rstrip("/")

    def request(self, path, method="POST", body=None, token=None):
        headers = {}
        payload = None
        if body is not None:
            headers["Content-Type"] = "application/json"
            payload = json.dumps(body).encode()
        if token:
            headers["Authorization"] = f"Bearer {token}"
        req = urllib.request.Request(self.base + path, payload, headers, method=method)
        while True:
            try:
                with urllib.request.urlopen(req, timeout=20) as response:
                    raw = response.read()
                    return response.status, json.loads(raw) if raw else None
            except urllib.error.HTTPError as error:
                raw = error.read()
                try:
                    result = json.loads(raw) if raw else None
                except ValueError:
                    result = None
                if error.code == 429:
                    delay = max(0, min(int(error.headers.get("Retry-After", "1")), 120))
                    print(f"Login/request throttled; retrying after {delay} seconds.", flush=True)
                    time.sleep(delay)
                    continue
                return error.code, result

    def login(self, username, password, tenant_id=None):
        code, result = self.request(
            "/api/auth/login",
            body={"username": username, "password": password, "tenantId": tenant_id},
        )
        if code != 200:
            raise RuntimeError(f"Login failed with HTTP {code}; check owner credentials and API readiness.")
        return result["accessToken"]


def write_private_pool(output, tokens, overwrite=False):
    output = pathlib.Path(output).expanduser()
    output.parent.mkdir(parents=True, exist_ok=True)
    if output.exists() and not overwrite:
        raise FileExistsError(f"{output} already exists; choose another path or pass --overwrite.")
    handle, temporary = tempfile.mkstemp(prefix=f".{output.name}.", dir=output.parent)
    try:
        os.fchmod(handle, 0o600)
        with os.fdopen(handle, "w") as stream:
            json.dump(tokens, stream)
            stream.write("\n")
        if overwrite:
            os.replace(temporary, output)
        else:
            os.link(temporary, output)
            os.unlink(temporary)
    except BaseException:
        try:
            os.unlink(temporary)
        except FileNotFoundError:
            pass
        raise
    return output


def provision(client, count, username, password, output, overwrite=False):
    if not 1 <= count <= 100:
        raise ValueError("count must be between 1 and 100 so issued 15-minute tokens remain usable")
    if pathlib.Path(output).expanduser().exists() and not overwrite:
        raise FileExistsError(f"{output} already exists; choose another path or pass --overwrite.")
    batch = uuid.uuid4().hex[:8]
    owner_token = client.login(username, password)
    members = []
    tokens = []
    for index in range(count):
        name = f"Scale load {batch}-{index:04d}"
        code, tenant = client.request("/api/auth/tenants", body={"name": name}, token=owner_token)
        if code == 401:
            owner_token = client.login(username, password)
            code, tenant = client.request("/api/auth/tenants", body={"name": name}, token=owner_token)
        if code != 201:
            raise RuntimeError(f"Household {index + 1}/{count} creation failed with HTTP {code}.")

        tenant_id = tenant["tenantId"]
        tenant_owner = client.login(username, password, tenant_id)
        member_name = f"load_{batch}_{index:04d}"
        alphabet = string.ascii_letters + string.digits + "-_"
        member_password = "Ls!" + "".join(secrets.choice(alphabet) for _ in range(29))
        code, _ = client.request(
            "/api/auth/users",
            body={"username": member_name, "password": member_password, "role": "member"},
            token=tenant_owner,
        )
        if code != 201:
            raise RuntimeError(f"Member creation for household {index + 1}/{count} failed with HTTP {code}.")
        members.append((member_name, member_password, tenant_id))
        if (index + 1) % 10 == 0 or index + 1 == count:
            print(f"Provisioned {index + 1}/{count} synthetic households.", flush=True)
    for index, (member_name, member_password, tenant_id) in enumerate(members, start=1):
        tokens.append(client.login(member_name, member_password, tenant_id))
        if index % 10 == 0 or index == count:
            print(f"Issued {index}/{count} short-lived load tokens.", flush=True)
    return write_private_pool(output, tokens, overwrite)


def main():
    root = pathlib.Path(__file__).resolve().parent.parent
    settings = local_settings(root)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", default=os.environ.get("HOMESENTINEL_URL", "http://localhost:8080"))
    parser.add_argument("--count", type=int, default=20, help="synthetic households to create (1-100)")
    parser.add_argument("--output", default=".local/scale-token-pool.json", help="private token-pool JSON path")
    parser.add_argument("--overwrite", action="store_true", help="replace an existing output file")
    args = parser.parse_args()
    username = os.environ.get("HOMESENTINEL_USER", settings.get("HOMESENTINEL_USER", "demo"))
    password = os.environ.get("HOMESENTINEL_PASSWORD", settings.get("HOMESENTINEL_PASSWORD", "local-demo-change-me"))
    try:
        output = provision(HomesentinelClient(args.url), args.count, username, password, args.output, args.overwrite)
    except (OSError, RuntimeError, ValueError, KeyError) as error:
        parser.error(str(error))
    print(f"Token pool written to {output} with mode 0600. It contains bearer credentials; keep it private.")
    print("Households and user accounts remain in the database after this file is removed.")


if __name__ == "__main__":
    main()
