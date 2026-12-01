# SPDX-License-Identifier: MPL-2.0
"""Runner-side owner bootstrap and app deploy client for a seeded control plane (vps-sim only).

`bootstrap` reads the one-time setup token from stdin and completes first operator
setup over HTTPS. It then signs in through the dashboard's password flow and
approves a CLI login session for an API token. `deploy` registers the emulator as a
Hetzner provider with an arm64 plan, creates an app, publishes a BusyBox httpd image
for linux/arm64 through the control plane's registry and starts a deployment. The app
serves the marker at `/` and, at `DATA_PATH`, stores a `PUT` body in the app's SQLite
directory (a bind mount on the server disk) and returns it on `GET`.
`status` reports the deployment and its domain bindings. HTTPS uses system trust, which `test-ca-trust`
extends with the run's test root. Secrets stay in `--secret-dir` (0600) and are
never printed. stdout carries one JSON object of non-secret identifiers.
"""

import argparse
import base64
import gzip
import hashlib
import http.cookiejar
import io
import json
import os
import re
import secrets
import sys
import tarfile
import urllib.error
import urllib.parse
import urllib.request
import uuid

OCI_MANIFEST = "application/vnd.oci.image.manifest.v1+json"
OCI_CONFIG = "application/vnd.oci.image.config.v1+json"
OCI_LAYER = "application/vnd.oci.image.layer.v1.tar+gzip"
MANIFEST_ACCEPT = ", ".join([OCI_MANIFEST, "application/vnd.oci.image.index.v1+json",
                             "application/vnd.docker.distribution.manifest.v2+json",
                             "application/vnd.docker.distribution.manifest.list.v2+json"])
BASE_REGISTRY, BASE_REPOSITORY, BASE_TAG = "registry-1.docker.io", "library/busybox", "1.37"
DATA_PATH = "/cgi-bin/value"
# BusyBox httpd passes PUT to CGI with the body on stdin. /data/sqlite is the app's durable host directory.
VALUE_CGI = """#!/bin/sh
f=/data/sqlite/vps-sim-value
case "$REQUEST_METHOD" in
PUT) head -c "${CONTENT_LENGTH:-0}" >"$f.tmp" && mv "$f.tmp" "$f" && sync && printf 'Status: 204 No Content\\r\\n\\r\\n' ||
     printf 'Status: 500 Internal Server Error\\r\\n\\r\\n' ;;
GET) if [ -f "$f" ]; then printf 'Content-Type: text/plain\\r\\n\\r\\n'; cat "$f"; else printf 'Status: 404 Not Found\\r\\n\\r\\n'; fi ;;
*) printf 'Status: 405 Method Not Allowed\\r\\n\\r\\n' ;;
esac
"""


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


class Registry:
    """Minimal registry v2 client with Docker bearer-token auth (anonymous or basic credentials)."""

    def __init__(self, host, credentials=None, scheme="https"):
        self.base, self.credentials, self.token = "{}://{}".format(scheme, host), credentials, None

    def _authorize(self, challenge, scope):
        kind, _, params = challenge.partition(" ")
        if kind.lower() == "basic":
            self.token = "Basic " + base64.b64encode("{}:{}".format(*self.credentials).encode()).decode()
            return
        fields = dict(re.findall(r'(\w+)="([^"]*)"', params))
        query = {"service": fields.get("service", "")}
        query["scope"] = scope
        request = urllib.request.Request(fields["realm"] + "?" + urllib.parse.urlencode(query))
        if self.credentials:
            request.add_header("Authorization", "Basic " + base64.b64encode(
                "{}:{}".format(*self.credentials).encode()).decode())
        with urllib.request.urlopen(request, timeout=60) as response:
            body = json.loads(response.read())
        self.token = "Bearer " + (body.get("token") or body["access_token"])

    def request(self, method, path, *, scope, data=None, headers=None, expect=(200,)):
        url = path if path.startswith("http") else self.base + path
        for attempt in range(2):
            request = urllib.request.Request(url, data=data, method=method, headers=dict(headers or {}))
            if self.token:
                request.add_header("Authorization", self.token)
            try:
                with urllib.request.urlopen(request, timeout=300) as response:
                    status, body, reply = response.status, response.read(), response.headers
            except urllib.error.HTTPError as error:
                status, body, reply = error.code, error.read(1 << 16), error.headers
            if status == 401 and attempt == 0 and reply.get("WWW-Authenticate"):
                self._authorize(reply["WWW-Authenticate"], scope)
                continue
            if status not in expect:
                raise SystemExit("registry {} {} returned HTTP {}".format(method, urllib.parse.urlsplit(url).path, status))
            return body, reply


def base_image(platform):
    """Pull the BusyBox image for `platform` (linux/arm64) from Docker Hub: config bytes and layer blobs."""
    hub = Registry(BASE_REGISTRY)
    scope = "repository:{}:pull".format(BASE_REPOSITORY)
    body, reply = hub.request("GET", "/v2/{}/manifests/{}".format(BASE_REPOSITORY, BASE_TAG), scope=scope,
                              headers={"Accept": MANIFEST_ACCEPT})
    manifest = json.loads(body)
    if "manifests" in manifest:
        os_name, arch = platform.split("/")[:2]
        chosen = [m for m in manifest["manifests"] if (m.get("platform") or {}).get("os") == os_name
                  and m["platform"].get("architecture") == arch and m["platform"].get("variant") in (None, "v8")]
        if not chosen:
            raise SystemExit("base image has no " + platform + " manifest")
        body, _ = hub.request("GET", "/v2/{}/manifests/{}".format(BASE_REPOSITORY, chosen[0]["digest"]),
                              scope=scope, headers={"Accept": MANIFEST_ACCEPT})
        manifest = json.loads(body)
    blob = lambda digest: hub.request("GET", "/v2/{}/blobs/{}".format(BASE_REPOSITORY, digest), scope=scope)[0]
    config = blob(manifest["config"]["digest"])
    layers = [blob(layer["digest"]) for layer in manifest["layers"]]
    for layer, raw in zip(manifest["layers"], layers):
        if "sha256:" + hashlib.sha256(raw).hexdigest() != layer["digest"]:
            raise SystemExit("base layer digest mismatch")
    return json.loads(config), layers


def site_layer(marker):
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w", format=tarfile.PAX_FORMAT) as tar:
        for name in ("www", "www/cgi-bin"):
            directory = tarfile.TarInfo(name)
            directory.type, directory.mode = tarfile.DIRTYPE, 0o755
            tar.addfile(directory)
        for name, data, mode in (("www/index.html", (marker + "\n").encode(), 0o644),
                                 ("www" + DATA_PATH, VALUE_CGI.encode(), 0o755)):
            info = tarfile.TarInfo(name)
            info.size, info.mode = len(data), mode
            tar.addfile(info, io.BytesIO(data))
    raw = buffer.getvalue()
    return raw, gzip.compress(raw, mtime=0)


def build_image(platform, marker):
    config, layers = base_image(platform)
    raw, layer = site_layer(marker)
    layers.append(layer)
    config["rootfs"]["diff_ids"].append("sha256:" + hashlib.sha256(raw).hexdigest())
    config.setdefault("config", {}).update({"Cmd": ["httpd", "-f", "-p", "8080", "-h", "/www"],
                                            "ExposedPorts": {"8080/tcp": {}}, "WorkingDir": "/www"})
    config.setdefault("history", []).append({"created_by": "vps-sim site layer"})
    config_bytes = json.dumps(config, separators=(",", ":")).encode()
    descriptor = lambda media, data: {"mediaType": media, "size": len(data),
                                      "digest": "sha256:" + hashlib.sha256(data).hexdigest()}
    manifest = {"schemaVersion": 2, "mediaType": OCI_MANIFEST, "config": descriptor(OCI_CONFIG, config_bytes),
                "layers": [descriptor(OCI_LAYER, data) for data in layers]}
    return json.dumps(manifest, separators=(",", ":")).encode(), [config_bytes] + layers


def push_image(credentials, manifest, blobs):
    registry = Registry(credentials["registry"], (credentials["username"], credentials["password"]))
    repository = credentials["repository"]
    scope = "repository:{}:pull,push".format(repository)
    for data in blobs:
        digest = "sha256:" + hashlib.sha256(data).hexdigest()
        _, reply = registry.request("POST", "/v2/{}/blobs/uploads/".format(repository), scope=scope, data=b"",
                                    expect=(202,))
        location = urllib.parse.urljoin(registry.base + "/", reply["Location"])
        location += ("&" if "?" in location else "?") + urllib.parse.urlencode({"digest": digest})
        registry.request("PUT", location, scope=scope, data=data,
                         headers={"Content-Type": "application/octet-stream"}, expect=(201,))
    _, reply = registry.request("PUT", "/v2/{}/manifests/{}".format(repository, credentials["candidateTag"]),
                                scope=scope, data=manifest, headers={"Content-Type": OCI_MANIFEST}, expect=(201,))
    digest = "sha256:" + hashlib.sha256(manifest).hexdigest()
    if reply.get("Docker-Content-Digest") not in (None, digest):
        raise SystemExit("registry stored a different manifest digest")
    return digest


def first(items, predicate):
    return next((item for item in items if predicate(item)), None)


def deploy(args):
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
            "sku": args.sku, "name": "vps-sim-arm64", "image": args.image, "buildPlatform": "linux/arm64"},
            expect=(201,))
    apps = client.call("GET", "/api/apps?organizationId=" + organization)
    application = first(apps, lambda a: a.get("slug") == args.app)
    if application is None:
        application = client.call("POST", "/api/apps", {
            "organizationId": organization, "name": args.app, "slug": args.app,
            "initialEnvironment": {"name": "production", "plan": plan["name"], "database": "sqlite"}},
            expect=(200, 201))
    environment = application.get("defaultEnvironmentId") or application["environments"][0]["id"]
    with open(os.path.join(args.secret_dir, "api-token")) as handle:
        token = handle.read().strip()
    api = lambda method, path, body=None, expect=(200,): client.call(method, path, body, origin=False, token=token,
                                                                     expect=expect)
    target = api("GET", "/api/environments/{}/image-build-target".format(environment))
    if target.get("platform") != "linux/arm64":
        raise SystemExit("image build target is not linux/arm64")
    manifest, blobs = build_image(target["platform"], args.marker)
    publication = api("POST", "/api/environments/{}/image-publications".format(environment), {
        "serviceName": "web", "inputSha256": hashlib.sha256(manifest).hexdigest(), "target": target,
        "idempotencyKey": str(uuid.uuid4())}, expect=(200, 201))
    credentials = api("POST", "/api/environments/{}/image-publications/{}/credentials".format(
        environment, publication["id"]))
    digest = push_image(credentials, manifest, blobs)
    api("POST", "/api/environments/{}/image-publications/{}/complete".format(environment, publication["id"]),
        {"manifestDigest": digest})
    deployment = api("POST", "/api/deployments", {
        "appId": environment, "database": "sqlite", "services": [{
            "name": "web", "port": 8080, "public": True, "path": "/", "healthPath": "/",
            "imagePublicationId": publication["id"]}]}, expect=(200, 201, 202))
    print(json.dumps({"organizationId": organization, "providerId": provider["id"], "planId": plan["id"],
                      "applicationId": application["id"], "applicationSlug": application.get("slug") or args.app,
                      "environmentId": environment, "environmentName": "production", "dataPath": DATA_PATH,
                      "imagePublicationId": publication["id"], "manifestDigest": digest,
                      "imageBytes": sum(len(b) for b in blobs), "deploymentId": deployment["id"],
                      "deploymentNumber": deployment["number"], "status": deployment.get("status")}))


def status(args):
    with open(os.path.join(args.secret_dir, "api-token")) as handle:
        token = handle.read().strip()
    client = Client(args.api, args.console)
    me = client.call("GET", "/api/me", origin=False, token=token)
    organization = args.organization or me["organizations"][0]["id"]
    deployment = client.call("GET", "/api/deployments/{}?organizationId={}".format(
        args.deployment, urllib.parse.quote(organization)), origin=False, token=token)
    domains = client.call("GET", "/api/domains?appId=" + urllib.parse.quote(args.environment), origin=False,
                          token=token)
    print(json.dumps({"status": deployment.get("status"), "websiteUrl": deployment.get("websiteUrl"),
                      "failureCode": deployment.get("failureCode"), "failureMessage": deployment.get("failureMessage"),
                      "domains": [{k: d.get(k) for k in ("hostname", "targetIp", "dnsStatus", "sslStatus", "status")}
                                  for d in domains]}))


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=["bootstrap", "deploy", "status"])
    parser.add_argument("--api", required=True)
    parser.add_argument("--console", required=True)
    parser.add_argument("--email", required=True)
    parser.add_argument("--org-name", default="vps-sim")
    parser.add_argument("--org-slug", default="vps-sim")
    parser.add_argument("--secret-dir", required=True)
    parser.add_argument("--credential-file")
    parser.add_argument("--region", default="fsn1")
    parser.add_argument("--sku", default="cax11")
    parser.add_argument("--image", default="ubuntu-24.04")
    parser.add_argument("--app", default="hello")
    parser.add_argument("--marker", default="vps-sim app")
    parser.add_argument("--deployment")
    parser.add_argument("--environment")
    parser.add_argument("--organization")
    args = parser.parse_args(argv)
    {"bootstrap": bootstrap, "deploy": deploy, "status": status}[args.command](args)


if __name__ == "__main__":
    main()
