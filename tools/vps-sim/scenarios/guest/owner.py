# SPDX-License-Identifier: MPL-2.0
"""Runner-side owner bootstrap and app deploy client for a seeded control plane (vps-sim only).

`bootstrap` reads the one-time setup token from stdin and completes first operator
setup over HTTPS. It then signs in through the dashboard's password flow and
approves a CLI login session for an API token. `prepare` registers the emulator as a
Hetzner provider with a plan for the guest architecture and creates an app with SQLite storage; the CLI
then deploys it. `identity` resolves the test app's organization and environment;
`dispatch` redispatches a numbered deployment. `plan-create`, `plan-delete` and `plan-list` manage
named marker plans (`vps-sim-*`) for the backup/restore scenario; `plan-fenced-probe` asserts a governed
write is refused while maintenance fences the API. `status` reports a deployment (default: the environment's latest),
its latest events (bounded and redacted) and its domain bindings. HTTPS uses system trust, which `test-ca-trust`
extends with the run's test root. Secrets stay in `--secret-dir` (0600) and are
never printed. stdout carries one JSON object of non-secret identifiers.
"""

import argparse
import http.cookiejar
import json
import os
import re
import secrets
import sys
import urllib.error
import urllib.parse
import urllib.request

ENVIRONMENT = "production"
EVENT_LIMIT, EVENT_CHARS = 5, 300
_REDACT = [(re.compile(r"(?i)\b(bearer|basic)\s+\S+"), r"\1 <redacted>"),
           # Bare, quoted and JSON-escaped keys (`"password":"a b"`, `\\"token\\": \\"x\\"`, `secret=x`).
           (re.compile(r"(?i)(\\?[\"']?\b[A-Za-z0-9_.-]*(?:password|passwd|secret|token|api[_-]?key|private[_-]?key|"
                       r"user[_-]?data|credential|authorization)s?\\?[\"']?\s*[:=]\s*)"
                       r"(\\\"(?:[^\\]|\\[^\"])*?\\\"|\"(?:[^\"\\]|\\.)*\"|'[^']*'|\S+)"), r"\1<redacted>"),
           (re.compile(r"[\w.+-]+@[\w-]+(\.[\w-]+)+"), "<email>"),
           (re.compile(r"-----BEGIN [^-]+-----.*?(-----END [^-]+-----|$)", re.S), "<pem>"),
           (re.compile(r"\b[A-Za-z0-9_\-+/=]{40,}\b"), "<opaque>")]


def redact(text):
    """Bound an API string for progress output and strip credential-, key- and email-shaped values."""
    text = str(text or "")
    for pattern, replacement in _REDACT:
        text = pattern.sub(replacement, text)
    text = " ".join(text.split())
    return text if len(text) <= EVENT_CHARS else text[:EVENT_CHARS - 1] + "\u2026"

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


def owned_organization(client):
    owned = [o for o in client.call("GET", "/api/me").get("organizations", []) if o.get("role") == "owner"]
    if len(owned) != 1:
        raise SystemExit("expected exactly one owned organization")
    return owned[0]["id"]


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
    organization = owned_organization(client)
    cli = client.call("POST", "/api/cli-login-sessions", expect=(201,))
    client.call("POST", "/api/cli-login-sessions/{}/approve".format(cli["sessionId"]), {"organizationId": organization})
    exchange = client.call("POST", "/api/cli-login-sessions/{}/exchange".format(cli["sessionId"]))
    write_secret(args.secret_dir, "api-token", exchange["token"])
    me = client.call("GET", "/api/me", origin=False, token=exchange["token"])
    print(json.dumps({"organizationId": organization, "email": me.get("email"),
                      "scopes": exchange.get("scopes"), "setup": status.get("state")}))


def first(items, predicate):
    return next((item for item in items if predicate(item)), None)


def prepare(args):
    client = Client(args.api, args.console)
    login(client, args.email, secret_file(args.secret_dir, "owner-password", lambda: ""))
    organization = owned_organization(client)
    providers = client.call("GET", "/api/providers?organizationId=" + organization)
    provider = first(providers, lambda p: p.get("providerType") == "hetzner")
    if provider is None:
        with open(args.credential_file) as handle:
            credential = handle.read().strip()
        provider = client.call("POST", "/api/providers", {"organizationId": organization, "name": "vps-sim",
                                                         "providerType": "hetzner", "credential": credential},
                               expect=(201,))
    plans = client.call("GET", "/api/plans?organizationId=" + organization)
    plan = first(plans, lambda p: p.get("providerAccountId") == provider["id"] and p.get("sku") == args.sku)
    if plan is None:
        plan = client.call("POST", "/api/plans", {
            "organizationId": organization, "providerAccountId": provider["id"], "region": args.region,
            "sku": args.sku, "name": "vps-sim-" + args.build_platform.split("/")[-1], "image": args.image,
            "buildPlatform": args.build_platform},
            expect=(201,))
    apps = client.call("GET", "/api/apps?organizationId=" + organization)
    application = first(apps, lambda a: a.get("slug") == args.app)
    if application is None:
        # The API resolves plans by name, not ID.
        application = client.call("POST", "/api/apps", {
            "organizationId": organization, "name": args.app, "slug": args.app,
            "initialEnvironment": {"name": ENVIRONMENT, "plan": plan["name"], "database": "sqlite"}},
            expect=(200, 201))
    environment = application.get("defaultEnvironmentId") or application["environments"][0]["id"]
    print(json.dumps({"organizationId": organization, "providerId": provider["id"], "planId": plan["id"],
                      "planName": plan["name"], "applicationId": application["id"],
                      "applicationSlug": application.get("slug") or args.app, "environmentId": environment,
                      "environmentName": ENVIRONMENT}))



def status(args):
    with open(os.path.join(args.secret_dir, "api-token")) as handle:
        token = handle.read().strip()
    client = Client(args.api, args.console)
    me = client.call("GET", "/api/me", origin=False, token=token)
    organization = args.organization or me["organizations"][0]["id"]
    number = args.deployment
    if not number:
        listed = client.call("GET", "/api/deployments?organizationId={}&appId={}".format(
            urllib.parse.quote(organization), urllib.parse.quote(args.environment)), origin=False, token=token)
        if not listed:
            print(json.dumps({"status": None, "domains": []}))
            return
        number = max(listed, key=lambda d: d.get("createdAt") or "")["number"]
    deployment = client.call("GET", "/api/deployments/{}?organizationId={}".format(
        number, urllib.parse.quote(organization)), origin=False, token=token)
    domains = client.call("GET", "/api/domains?appId=" + urllib.parse.quote(args.environment), origin=False,
                          token=token)
    events = client.call("GET", "/api/deployments/{}/events?organizationId={}".format(
        urllib.parse.quote(str(number)), urllib.parse.quote(organization)), origin=False, token=token) or []
    print(json.dumps({"number": deployment.get("number"), "status": deployment.get("status"), "websiteUrl": deployment.get("websiteUrl"),
                      "failureCode": deployment.get("failureCode"),
                      "failureMessage": redact(deployment.get("failureMessage")) or None,
                      "eventCount": len(events),
                      "events": [{"createdAt": e.get("createdAt"), "level": e.get("level"), "message": redact(e.get("message"))}
                                 for e in events[-EVENT_LIMIT:]],
                      "domains": [{k: d.get(k) for k in ("hostname", "targetIp", "dnsStatus", "sslStatus", "status")}
                                  for d in domains]}))


def identity(args):
    with open(os.path.join(args.secret_dir, "api-token")) as handle:
        token = handle.read().strip()
    client = Client(args.api, args.console)
    me = client.call("GET", "/api/me", origin=False, token=token)
    organizations = me.get("organizations") or []
    if len(organizations) != 1:
        raise SystemExit("expected exactly one organization")
    organization = organizations[0]["id"]
    apps = client.call("GET", "/api/apps?organizationId=" + urllib.parse.quote(organization),
                       origin=False, token=token)
    matches = [app for app in apps if app.get("slug") == args.app]
    if len(matches) != 1 or not matches[0].get("defaultEnvironmentId"):
        raise SystemExit("expected one app with a default environment")
    print(json.dumps({"organizationId": organization, "environmentId": matches[0]["defaultEnvironmentId"]}))


def dispatch(args):
    if not args.organization or not args.deployment:
        raise SystemExit("dispatch requires organization and deployment number")
    with open(os.path.join(args.secret_dir, "api-token")) as handle:
        token = handle.read().strip()
    client = Client(args.api, args.console)
    path = "/api/deployments/{}/dispatch?organizationId={}".format(
        urllib.parse.quote(args.deployment, safe=""), urllib.parse.quote(args.organization, safe=""))
    result = client.call("POST", path, origin=False, token=token)
    print(json.dumps({"number": result.get("number"), "status": result.get("status")}))


PLAN_MARKER = re.compile(r"vps-sim-[a-z0-9]([a-z0-9-]{0,38}[a-z0-9])?")


def _owner_session(args):
    client = Client(args.api, args.console)
    login(client, args.email, secret_file(args.secret_dir, "owner-password", lambda: ""))
    return client, owned_organization(client)


def _hetzner_provider(client, organization):
    provider = first(client.call("GET", "/api/providers?organizationId=" + urllib.parse.quote(organization, safe="")),
                     lambda p: p.get("providerType") == "hetzner")
    if provider is None:
        raise SystemExit("no Hetzner provider; run prepare first")
    return provider


def _marker_body(args, organization, provider):
    return {"organizationId": organization, "providerAccountId": provider["id"], "region": args.region,
            "sku": args.sku, "name": args.name, "image": args.image, "buildPlatform": args.build_platform}


def plan_marker(args):
    """Named marker plans, the scenario's observable control-plane state. Prints names, never secrets."""
    if args.command != "plan-list" and not (args.name and PLAN_MARKER.fullmatch(args.name)):
        raise SystemExit("{} requires --name vps-sim-<lowercase>".format(args.command))
    client, organization = _owner_session(args)
    plans = client.call("GET", "/api/plans?organizationId=" + urllib.parse.quote(organization, safe=""))
    named = [p for p in plans if p.get("name") == args.name]
    if args.command == "plan-list":
        print(json.dumps({"names": sorted(p.get("name") for p in plans if isinstance(p.get("name"), str))}))
    elif args.command == "plan-create":
        if named:
            raise SystemExit("marker plan already exists")
        created = client.call("POST", "/api/plans", _marker_body(args, organization, _hetzner_provider(client, organization)),
                              expect=(201,))
        print(json.dumps({"created": created.get("name"), "planId": created.get("id")}))
    elif args.command == "plan-delete":
        if len(named) != 1:
            raise SystemExit("expected exactly one marker plan to delete")
        client.call("DELETE", "/api/plans/" + urllib.parse.quote(named[0]["id"], safe=""), expect=(204,))
        print(json.dumps({"deleted": args.name, "planId": named[0]["id"]}))
    else:
        if named:
            raise SystemExit("fenced probe marker already exists")
        refused = client.call("POST", "/api/plans", _marker_body(args, organization, _hetzner_provider(client, organization)),
                              expect=(503,))
        error = refused.get("error") if isinstance(refused.get("error"), dict) else {}
        print(json.dumps({"http": 503, "code": error.get("code") or refused.get("code")}))


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=["bootstrap", "prepare", "status", "identity", "dispatch",
                                                "plan-create", "plan-delete", "plan-list", "plan-fenced-probe"])
    parser.add_argument("--api", required=True)
    parser.add_argument("--console", required=True)
    parser.add_argument("--email", required=True)
    parser.add_argument("--org-name", default="vps-sim")
    parser.add_argument("--org-slug", default="vps-sim")
    parser.add_argument("--secret-dir", required=True)
    parser.add_argument("--credential-file")
    parser.add_argument("--region", default="fsn1")
    parser.add_argument("--sku", default="cax11")
    parser.add_argument("--build-platform", default="linux/arm64", choices=["linux/arm64", "linux/amd64"])
    parser.add_argument("--image", default="ubuntu-24.04")
    parser.add_argument("--app", default="hello")
    parser.add_argument("--deployment")
    parser.add_argument("--environment")
    parser.add_argument("--organization")
    parser.add_argument("--name")
    args = parser.parse_args(argv)
    {"bootstrap": bootstrap, "prepare": prepare, "status": status,
     "identity": identity, "dispatch": dispatch}.get(args.command, plan_marker)(args)


if __name__ == "__main__":
    main()
