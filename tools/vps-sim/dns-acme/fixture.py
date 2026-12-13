#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Isolated, pinned test DNS + Pebble ACME fixture for the local VPS simulator (test-only).

Every Docker resource carries this run's unique label and is created on --internal
networks without published ports. Pebble's management API listens only on a
separate management network; its issuing root is fetched over HTTPS verified
against this run's directory CA and is bound to the exact Pebble container start.
"""

import argparse
import hashlib
import importlib.util
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import shlex
import shutil
import subprocess
import sys
import time

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
PEBBLE_IMAGE = "ghcr.io/letsencrypt/pebble@sha256:0c81f05db371f436c97fb894bd6d2ab8fc9c8e2ce40f8bef8a8e15941bcd75ef"
PYTHON_IMAGE = "docker.io/library/python@sha256:1e1f6334529d1fb26a2ef619d7cffb30a7c7d7cc1cc7338ebee283a58d1aeaca"
LABEL = "com.selfrun.vps-sim.dns-acme.run"
RUN_ID = re.compile(r"vpsdnsacme-[0-9a-f]{12}")
HOSTNAME = re.compile(r"(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?")
ACME_PORT, MANAGEMENT_PORT = 14000, 15000
DEFAULT_STATE_ROOT = ROOT / ".local/artifacts/vps-sim/dns-acme"


class FixtureError(RuntimeError):
    pass


def require(condition, message):
    if not condition:
        raise FixtureError(message)


def sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def write_json(path, value):
    pending = path.with_name(path.name + ".pending")
    pending.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n")
    os.replace(pending, path)


def parse_records(values):
    records = {}
    for value in values:
        name, separator, address = value.partition("=")
        name = name.lower().rstrip(".")
        require(separator and HOSTNAME.fullmatch(name) and name not in records,
                f"Invalid or duplicate DNS record name: {value!r}")
        try:
            require(str(ipaddress.IPv4Address(address)) == address, "")
        except (ValueError, FixtureError):
            raise FixtureError(f"Record {name} needs one canonical IPv4 address.") from None
        records[name] = address
    return records


class Run:
    def __init__(self, state):
        self.state = Path(state).resolve()
        self.meta_path = self.state / "run.json"
        self.meta = json.loads(self.meta_path.read_text()) if self.meta_path.exists() else None

    @property
    def run_id(self):
        return self.meta["runId"]

    def save(self, **updates):
        self.meta.update(updates)
        write_json(self.meta_path, self.meta)

    def docker(self, *args, check=True, timeout=60):
        args = [str(item) for item in args]
        with (self.state / "commands.log").open("a") as log:
            log.write(shlex.join(["docker", *args]) + "\n")
        result = subprocess.run(["docker", *args], capture_output=True, timeout=timeout)
        if check and result.returncode:
            raise FixtureError(f"docker {args[0]} failed ({result.returncode}): "
                               + result.stderr.decode(errors="replace")[-400:])
        return result

    def owned(self, kind, name):
        label = "{{index .Labels \"" + LABEL + "\"}}" if kind == "network" else \
            "{{index .Config.Labels \"" + LABEL + "\"}}"
        result = self.docker(kind, "inspect", "--format", label, name, check=False)
        return result.returncode == 0 and result.stdout.decode().strip() == self.run_id

    def name(self, suffix):
        return f"{self.run_id}-{suffix}"

    def container(self, suffix, *args, detach=True):
        name = self.name(suffix)
        self.meta["containers"].append(name)
        self.save()
        return self.docker("run", "--detach" if detach else "--rm", "--name", name, "--label",
                           f"{LABEL}={self.run_id}", "--restart", "no", *args, timeout=120)

    def probe(self, network, *args, extra=()):
        mounts = ["-v", f"{HERE / 'probe.py'}:/fixture/probe.py:ro"]
        suffix = "probe-" + secrets.token_hex(3)
        dns = ["--dns", self.meta["dnsIp"]] if network == self.meta["networks"]["acme"]["name"] else []
        result = self.container(suffix, "--network", network, *dns, *mounts, *extra,
                                PYTHON_IMAGE, "python", "-B", "/fixture/probe.py", *args, detach=False)
        self.meta["containers"].remove(self.name(suffix))
        self.save()
        return result.stdout

    def fetch_root(self):
        pebble = self.meta["pebble"]
        return self.probe(self.meta["networks"]["management"]["name"], "fetch-root",
                          f"https://{pebble['hostname']}:{MANAGEMENT_PORT}/roots/0", "/trust/directory.pem",
                          extra=["--add-host", f"{pebble['hostname']}:{pebble['managementIp']}",
                                 "-v", f"{self.state / 'directory-ca.pem'}:/trust/directory.pem:ro"])

    def pebble_identity(self):
        value = json.loads(self.docker("inspect", self.meta["pebble"]["container"]).stdout)[0]
        return {"id": value["Id"], "startedAt": value["State"]["StartedAt"],
                "restartCount": value["RestartCount"], "running": value["State"]["Running"]}


def directory_ca(run, hostname):
    config = run.state / "directory-ca.cnf"
    config.write_text("[req]\nprompt=no\ndistinguished_name=dn\nx509_extensions=ext\n"
                      f"[dn]\nCN={hostname}\n[ext]\nsubjectAltName=DNS:{hostname}\n"
                      "basicConstraints=critical,CA:TRUE\n"
                      "keyUsage=critical,keyCertSign,digitalSignature\nextendedKeyUsage=serverAuth\n")
    with (run.state / "commands.log").open("a") as log:
        log.write("openssl req -x509 (directory CA for " + hostname + ")\n")
    subprocess.run(["openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1",
                    "-pkeyopt", "ec_param_enc:named_curve",
                    "-nodes", "-days", "2", "-config", str(config), "-keyout", str(run.state / "directory-ca.key"),
                    "-out", str(run.state / "directory-ca.pem")], check=True, capture_output=True, timeout=30)
    (run.state / "directory-ca.key").chmod(0o600)


def up(state_root, records, pebble_hostname="acme.vps-sim.example.com"):
    """records: dict or callable(acme_subnet) -> dict of exact A records."""
    require(HOSTNAME.fullmatch(pebble_hostname), "Invalid Pebble hostname.")
    state_root = Path(state_root).resolve()
    if state_root.is_relative_to(ROOT):
        require(state_root.is_relative_to(ROOT / ".local/artifacts"), "Keep fixture state under .local/artifacts/.")
    state_root.mkdir(mode=0o700, parents=True, exist_ok=True)
    if state_root.is_relative_to(ROOT):
        subprocess.run(["git", "check-ignore", "-q", str(state_root)], cwd=ROOT, check=True)
    run_id = "vpsdnsacme-" + secrets.token_hex(6)
    run = Run(state_root / run_id)
    run.state.mkdir(mode=0o700)
    run.meta = {"schemaVersion": 1, "runId": run_id, "label": f"{LABEL}={run_id}", "phase": "creating",
                "containers": [], "networkNames": [],
                "images": {"pebble": PEBBLE_IMAGE, "python": PYTHON_IMAGE}}
    run.save()
    try:
        networks = {}
        for role in ("acme", "management"):
            name = run.name(role)
            run.meta["networkNames"].append(name)
            run.save()
            run.docker("network", "create", "--internal", "--label", f"{LABEL}={run_id}", name)
            config = json.loads(run.docker("network", "inspect", name).stdout)[0]["IPAM"]["Config"][0]
            networks[role] = {"name": name, "subnet": config["Subnet"]}
        acme = ipaddress.ip_network(networks["acme"]["subnet"])
        management = ipaddress.ip_network(networks["management"]["subnet"])
        dns_ip, pebble_ip = str(acme.network_address + 2), str(acme.network_address + 3)
        management_ip = str(management.network_address + 2)
        chosen = dict(records(acme) if callable(records) else records)
        require(pebble_hostname not in chosen and not {dns_ip, pebble_ip} & set(chosen.values()),
                "Records collide with fixture DNS/Pebble names or addresses.")
        chosen[pebble_hostname] = pebble_ip
        (run.state / "records.json").write_text(json.dumps(chosen, indent=2, sort_keys=True) + "\n")
        run.save(networks=networks, dnsIp=dns_ip, records=chosen)

        directory_ca(run, pebble_hostname)
        (run.state / "pebble.json").write_text(json.dumps({"pebble": {
            "listenAddress": f"0.0.0.0:{ACME_PORT}",
            "managementListenAddress": f"{management_ip}:{MANAGEMENT_PORT}",
            "certificate": "/cert/directory.pem", "privateKey": "/cert/directory.key",
            "httpPort": 80, "tlsPort": 443, "ocspResponderURL": "", "externalAccountBindingRequired": False,
            # The pinned Caddy v2.6.2 rejects Pebble's HTTP-date Retry-After; 0 suppresses it.
            "retryAfter": {"authz": 0, "order": 0},
        }}, indent=2))

        run.container("dns", "--network", networks["acme"]["name"], "--ip", dns_ip, "--read-only",
                      "-v", f"{HERE / 'dns_server.py'}:/fixture/dns_server.py:ro",
                      "-v", f"{run.state / 'records.json'}:/fixture/records.json:ro",
                      PYTHON_IMAGE, "python", "-B", "/fixture/dns_server.py")
        pebble = run.name("pebble")
        run.meta["containers"].append(pebble)
        run.save()
        # Real challenge validation: PEBBLE_VA_ALWAYS_VALID is never set.
        run.docker("create", "--name", pebble, "--label", f"{LABEL}={run_id}", "--restart", "no",
                   "--network", networks["acme"]["name"], "--ip", pebble_ip, "--dns", dns_ip,
                   "-e", "PEBBLE_VA_NOSLEEP=1", "-e", "PEBBLE_WFE_NONCEREJECT=0",
                   "-v", f"{run.state / 'pebble.json'}:/cert/config.json:ro",
                   "-v", f"{run.state / 'directory-ca.pem'}:/cert/directory.pem:ro",
                   "-v", f"{run.state / 'directory-ca.key'}:/cert/directory.key:ro",
                   PEBBLE_IMAGE, "-config", "/cert/config.json", "-dnsserver", f"{dns_ip}:53")
        run.docker("network", "connect", "--ip", management_ip, networks["management"]["name"], pebble)
        run.docker("start", pebble)
        run.save(pebble={"container": pebble, "hostname": pebble_hostname, "acmeIp": pebble_ip,
                         "managementIp": management_ip,
                         "directory": f"https://{pebble_hostname}:{ACME_PORT}/dir"})
        for _ in range(40):
            try:
                root = run.fetch_root()
                break
            except FixtureError:
                time.sleep(0.5)
        else:
            raise FixtureError("Verified Pebble root retrieval failed.")
        (run.state / "issuer-root.pem").write_bytes(root)
        run.save(phase="ready", pebbleStart=run.pebble_identity(),
                 directoryCa={"path": str(run.state / "directory-ca.pem"), "sha256": sha256(run.state / "directory-ca.pem")},
                 issuerRoot={"path": str(run.state / "issuer-root.pem"), "sha256": sha256(run.state / "issuer-root.pem")})
        return run
    except BaseException:
        down(run.state)
        raise


def verify_root(state):
    run = Run(state)
    require(run.meta and run.meta.get("phase") == "ready", "Fixture run is not ready.")
    current = run.pebble_identity()
    require(current == run.meta["pebbleStart"],
            "Pebble restarted or was replaced; its issuing root is bound to the original start. Tear down and start a new run.")
    fetched = run.fetch_root()
    require(hashlib.sha256(fetched).hexdigest() == run.meta["issuerRoot"]["sha256"],
            "Pebble issuing root changed; tear down and start a new run.")
    return run.meta["issuerRoot"]


def down(state):
    run = Run(state)
    if run.meta is None:
        return {"removed": False}
    for name in run.meta["containers"]:
        if run.owned("container", name):
            logs = run.docker("logs", name, check=False)
            (run.state / f"{name[len(run.run_id) + 1:]}.log").write_bytes(logs.stdout + logs.stderr)
            run.docker("rm", "--force", "--volumes", name, check=False)
    labelled = run.docker("ps", "--all", "--quiet", "--filter", f"label={LABEL}={run.run_id}").stdout.split()
    for identifier in labelled:
        run.docker("rm", "--force", "--volumes", identifier.decode(), check=False)
    for name in run.meta["networkNames"]:
        if run.owned("network", name):
            run.docker("network", "rm", name, check=False)
    # Private keys: directory CA, Caddy's ACME account and certificate keys.
    (run.state / "directory-ca.key").unlink(missing_ok=True)
    for private in ("caddy/data", "caddy/config"):
        shutil.rmtree(run.state / private, ignore_errors=True)
    remaining = {
        "containers": run.docker("ps", "--all", "--quiet", "--filter", f"label={LABEL}={run.run_id}").stdout.split(),
        "networks": run.docker("network", "ls", "--quiet", "--filter", f"label={LABEL}={run.run_id}").stdout.split(),
    }
    clean = not remaining["containers"] and not remaining["networks"]
    run.save(phase="removed" if clean else "teardown-incomplete")
    require(clean, f"Run {run.run_id} still owns Docker resources; inspect by label {LABEL}={run.run_id}.")
    return {"removed": True, "runId": run.run_id}


def module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    value = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(value)
    return value


def selftest(state_root):
    """Product control-plane Caddy overlay + pinned Caddy + real ACME validation inside this fixture."""
    local = module("fixture_local_source", ROOT / "scripts/self-hosting/local_source.py")
    release = module("fixture_release", ROOT / "scripts/server-release/release.py")
    caddy_image = json.loads((ROOT / "packaging/server/release.json").read_text())["dependencies"]["caddy"]
    console, app = "console.vps-sim.example.com", "web.apps.vps-sim.example.com"
    api = "api." + console
    results = []

    def check(name, condition, detail=None):
        results.append({"check": name, "passed": bool(condition), "detail": detail})
        print(("PASS " if condition else "FAIL ") + name + ("" if detail is None else f": {detail}"), flush=True)
        require(condition, name)

    run = up(state_root, lambda subnet: {console: str(subnet.network_address + 10), api: str(subnet.network_address + 10),
                                         app: str(subnet.network_address + 11)})
    try:
        acme_network, caddy_ip = run.meta["networks"]["acme"]["name"], run.meta["records"][console]
        print(f"run {run.run_id}: isolated networks {run.meta['networks']}; no published ports", flush=True)
        for name, expected in ((console, [caddy_ip]), (api, [caddy_ip]), (app, [run.meta["records"][app]]),
                               ("missing.vps-sim.example.com", None)):
            value = json.loads(run.probe(acme_network, "resolve", name))
            check(f"DNS {name} exact answer", value["addresses"] == expected, value["addresses"])

        options = argparse.Namespace(test_acme_directory=run.meta["pebble"]["directory"],
                                     test_acme_directory_ca=run.state / "directory-ca.pem",
                                     test_acme_directory_ca_sha256=run.meta["directoryCa"]["sha256"])
        files, value = release.payload_files(ROOT / "packaging/server/bundle"), {}
        local.apply_test_acme(files, value, local.test_acme_input(options), release)
        mount = f"/etc/caddy/{release.TEST_ACME_FILE}"
        check("product overlay mounts directory CA read-only",
              f"./{release.TEST_ACME_FILE}:{mount}:ro".encode() in files["compose.yml"])
        caddy_dir = run.state / "caddy"
        for directory in (caddy_dir, caddy_dir / "data", caddy_dir / "config"):
            directory.mkdir(mode=0o700, exist_ok=True)
        (caddy_dir / "Caddyfile").write_bytes(files["Caddyfile"])
        (caddy_dir / release.TEST_ACME_FILE).write_bytes(files[release.TEST_ACME_FILE])
        caddy_mounts = ["-e", f"API_HOSTNAME={api}", "-e", f"CONSOLE_HOSTNAME={console}",
                        "-v", f"{caddy_dir / 'Caddyfile'}:/etc/caddy/Caddyfile:ro",
                        "-v", f"{caddy_dir / release.TEST_ACME_FILE}:{mount}:ro"]
        adapted = run.container("caddy-adapt", "--network", "none", *caddy_mounts, caddy_image,
                                "caddy", "adapt", "--config", "/etc/caddy/Caddyfile", detach=False)
        run.meta["containers"].remove(run.name("caddy-adapt"))
        policies = json.loads(adapted.stdout)["apps"]["tls"]["automation"]["policies"]
        issuers = [issuer for policy in policies for issuer in policy["issuers"]]
        check("adapted Caddy uses only the test ACME issuer (no public CA fallback)",
              issuers and all(issuer == {"module": "acme", "ca": options.test_acme_directory,
                                         "trusted_roots_pem_files": [mount]} for issuer in issuers)
              and sorted(subject for policy in policies for subject in policy["subjects"]) == [api, console],
              issuers)

        run.container("backend", "--network", acme_network, "--network-alias", "api", "--network-alias", "dashboard",
                      "-v", f"{HERE / 'probe.py'}:/fixture/probe.py:ro", PYTHON_IMAGE,
                      "python", "-B", "/fixture/probe.py", "backend")
        run.container("caddy", "--network", acme_network, "--ip", caddy_ip, "--dns", run.meta["dnsIp"], *caddy_mounts,
                      "-v", f"{caddy_dir / 'data'}:/data", "-v", f"{caddy_dir / 'config'}:/config",
                      caddy_image, "caddy", "run", "--config", "/etc/caddy/Caddyfile")
        trust = ["-v", f"{run.state / 'issuer-root.pem'}:/trust/issuer-root.pem:ro"]
        for url in (f"https://{api}/api/instance", f"https://{console}/"):
            for _ in range(60):
                value = json.loads(run.probe(acme_network, "https", url, "/trust/issuer-root.pem", extra=trust))
                if value.get("status") == 200:
                    break
                time.sleep(1)
            check(f"verified HTTPS with Pebble issuing root {url}", value.get("status") == 200, value)
        value = json.loads(run.probe(acme_network, "https", f"https://{api}/api/instance"))
        check("public roots alone reject the test certificate", value.get("verify") is True, value)
        value = json.loads(run.probe(acme_network, "https", f"https://{api}/api/instance", "/trust/directory.pem",
                                     extra=["-v", f"{run.state / 'directory-ca.pem'}:/trust/directory.pem:ro"]))
        check("directory transport CA is not the issuing root", value.get("verify") is True, value)
        pebble = run.meta["pebble"]
        value = json.loads(run.probe(acme_network, "connect", pebble["acmeIp"], str(MANAGEMENT_PORT)))
        check("Pebble management API unreachable from the ACME/participant network", value["connected"] is False, value)
        value = json.loads(run.probe(acme_network, "connect", pebble["acmeIp"], str(ACME_PORT)))
        check("Pebble ACME directory reachable from the participant network", value["connected"] is True, value)
        check("issuing root still bound to the original Pebble start", verify_root(run.state)["sha256"])
        result = run.docker("logs", run.name("pebble"))
        logs = result.stdout + result.stderr
        valid = len(re.findall(rb"authz \S+ set VALID by completed challenge", logs))
        issued = logs.count(b"Issued certificate")
        check("Pebble validated real challenges and issued both certificates", valid >= 2 and issued == 2,
              f"{valid} completed challenges, {issued} certificates")
        run.docker("restart", "--time", "2", pebble["container"])
        try:
            verify_root(run.state)
            rotated = False
        except FixtureError as error:
            rotated = "start a new run" in str(error)
        check("restarted Pebble invalidates the recorded issuing root", rotated)
    finally:
        removed = down(run.state)
        write_json(run.state / "selftest.json", {"runId": run.run_id, "results": results, "teardown": removed})
    check("teardown removed every resource labelled for this run", removed["removed"])
    return run.state


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    start = commands.add_parser("up", help="start DNS + Pebble and fetch the issuing root")
    start.add_argument("--state-root", type=Path, default=DEFAULT_STATE_ROOT)
    start.add_argument("--record", action="append", required=True, metavar="NAME=IPV4")
    start.add_argument("--pebble-hostname", default="acme.vps-sim.example.com")
    for name in ("root", "down"):
        command = commands.add_parser(name)
        command.add_argument("--state", type=Path, required=True)
    test = commands.add_parser("selftest", help="end-to-end check with the product Caddy overlay")
    test.add_argument("--state-root", type=Path, default=DEFAULT_STATE_ROOT)
    args = parser.parse_args(argv)
    os.umask(0o077)
    try:
        if args.command == "up":
            run = up(args.state_root, parse_records(args.record), args.pebble_hostname)
            print(json.dumps({key: run.meta[key] for key in ("runId", "dnsIp", "pebble", "directoryCa", "issuerRoot")},
                             indent=2, sort_keys=True))
        elif args.command == "root":
            print(json.dumps(verify_root(args.state), sort_keys=True))
        elif args.command == "down":
            require(RUN_ID.fullmatch(args.state.resolve().name), "Select one fixture run directory.")
            print(json.dumps(down(args.state), sort_keys=True))
        else:
            print("evidence:", selftest(args.state_root))
    except (FixtureError, subprocess.CalledProcessError, ValueError) as error:
        print(f"dns-acme fixture failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
