# SPDX-License-Identifier: MPL-2.0
"""Runner-side owner bootstrap for a freshly seeded control plane (vps-sim only).

Reads the one-time setup token from stdin and completes first operator setup over
HTTPS. It then signs in through the dashboard's password flow and approves a
CLI login session for an API token. HTTPS uses system trust, which `test-ca-trust`
extends with the run's test root. Secrets stay in `--secret-dir` (0600) and are
never printed. stdout carries one JSON object of non-secret identifiers.
"""

import argparse
import http.cookiejar
import json
import os
import secrets
import sys
import urllib.error
import urllib.request


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *_args, **_kwargs):
        return None


class Client:
    def __init__(self, api, console):
        self.api, self.console = api.rstrip("/"), console.rstrip("/")
        self.jar = http.cookiejar.CookieJar()
        self.opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.jar), NoRedirect())
        self.csrf = None

    def call(self, method, path, body=None, *, origin=True, token=None, expect=(200,)):
        headers = {"Accept": "application/json"}
        data = None
        if body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
        if origin:
            headers["Origin"] = self.console
        if token:
            headers["Authorization"] = "Bearer " + token
        elif self.csrf and method != "GET":
            headers["X-Selfrun-CSRF"] = self.csrf
        request = urllib.request.Request(self.api + path, data=data, method=method, headers=headers)
        try:
            with self.opener.open(request, timeout=60) as response:
                status, raw = response.status, response.read(1 << 20)
        except urllib.error.HTTPError as error:
            status, raw = error.code, error.read(1 << 16)
        if status not in expect:
            code = ""
            try:
                code = json.loads(raw).get("code") or json.loads(raw).get("error", {}).get("code", "")
            except (ValueError, AttributeError):
                pass
            raise SystemExit("{} {} returned HTTP {} {}".format(method, path.split("?")[0], status, code).strip())
        return json.loads(raw) if raw.strip() else {}


def secret_file(directory, name, factory):
    path = os.path.join(directory, name)
    if not os.path.exists(path):
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w") as handle:
            handle.write(factory())
    with open(path) as handle:
        return handle.read().strip()


def write_secret(directory, name, value):
    path = os.path.join(directory, name)
    tmp = path + ".tmp"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as handle:
        handle.write(value)
    os.replace(tmp, path)


def login(client, email, password):
    flow = client.call("GET", "/api/account/flows/login/browser?returnTo=%2Fapps", origin=False)["flow"]
    csrf = next(n["value"] for n in flow["ui"]["nodes"] if n.get("name") == "csrf_token")
    result = client.call("POST", "/api/account/flows/login?flow=" + flow["id"],
                         {"csrf_token": csrf, "method": "password", "identifier": email, "password": password})
    if not result.get("session"):
        raise SystemExit("password sign-in did not return a session")
    client.csrf = result["session"]["csrfToken"]


def bootstrap(args):
    os.makedirs(args.secret_dir, mode=0o700, exist_ok=True)
    client = Client(args.api, args.console)
    password = secret_file(args.secret_dir, "owner-password", lambda: secrets.token_urlsafe(24))
    status = client.call("GET", "/api/account/setup", origin=False)
    if status.get("state") != "ready":
        setup_token = sys.stdin.read().strip()
        if not setup_token:
            raise SystemExit("setup token missing on stdin")
        client.call("POST", "/api/account/setup", {
            "setupToken": setup_token, "email": args.email, "password": password, "displayName": "vps-sim owner",
            "organizationName": args.org_name, "organizationSlug": args.org_slug})
    login(client, args.email, password)
    owned = [o for o in client.call("GET", "/api/me").get("organizations", []) if o.get("role") == "owner"]
    if len(owned) != 1:
        raise SystemExit("expected exactly one owned organization")
    organization = owned[0]["id"]
    cli = client.call("POST", "/api/cli-login-sessions", expect=(201,))
    client.call("POST", "/api/cli-login-sessions/{}/approve".format(cli["sessionId"]), {"organizationId": organization})
    exchange = client.call("POST", "/api/cli-login-sessions/{}/exchange".format(cli["sessionId"]))
    write_secret(args.secret_dir, "api-token", exchange["token"])
    me = client.call("GET", "/api/me", origin=False, token=exchange["token"])
    print(json.dumps({"organizationId": organization, "email": me.get("email"),
                      "scopes": exchange.get("scopes"), "setup": status.get("state")}))


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=["bootstrap"])
    parser.add_argument("--api", required=True)
    parser.add_argument("--console", required=True)
    parser.add_argument("--email", required=True)
    parser.add_argument("--org-name", default="vps-sim")
    parser.add_argument("--org-slug", default="vps-sim")
    parser.add_argument("--secret-dir", required=True)
    args = parser.parse_args(argv)
    bootstrap(args)


if __name__ == "__main__":
    main()
