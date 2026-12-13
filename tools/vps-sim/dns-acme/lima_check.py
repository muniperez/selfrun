#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Opt-in live check of the Lima DNS/ACME seam (creates two disposable VMs).

Runs through the #472 harness: a manifest-owned run, the #487 driver, then
`start_for_run` on the runner VM `r`. Until #487's runner lands on this branch,
a stand-in `r` with the same narrow interface (`ipv4`, `root(...)`) is created
through the driver. A participant VM created afterwards must resolve test names
through its own systemd-resolved, reach DNS (53/udp+tcp) and the ACME
directory (14000), not reach Pebble's management API, and obtain a certificate
through real HTTP-01 validation of its port 80; the service guest (Pebble's
vantage) then verifies HTTPS on the participant's port 443 with the issuing
root (the runner is Pebble's vantage). Teardown uses the manifest. Prints only sanitized JSON.
"""

import argparse
import json
import os
from pathlib import Path
import shlex
import sys
import time

TOOLS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TOOLS))

from harness import components  # noqa: E402
from harness.checkout import resolve_checkout  # noqa: E402
from harness.cli import _context  # noqa: E402
from harness.runs import RunStore  # noqa: E402
from harness.system import Host  # noqa: E402
import importlib.util  # noqa: E402

_spec = importlib.util.spec_from_file_location("dns_acme_fixture", Path(__file__).resolve().parent / "fixture.py")
fixture = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(fixture)

PROBE = Path(__file__).resolve().parent / "guest_check.py"
GUEST_PROBE = "/opt/selfrun-vps-dnsacme-check/guest_check.py"


class CheckFailure(RuntimeError):
    pass


class StandInRunner:
    """The #487 Runner interface used by the seam, over the driver's pinned root SSH."""

    def __init__(self, run, instance, ipv4, key):
        self.run, self.instance, self.ipv4, self.key = run, instance, ipv4, key

    def root(self, command, *, input_bytes=None, timeout=180, allowed=(0,)):
        return self.run._ssh(self.instance, [command], user="root", identity=self.key,
                             input_bytes=input_bytes, timeout=timeout, allowed=allowed)


def _root_key(run, path):
    run.runner.run(["/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", str(path)],
                   env=run._env(), cwd=str(run.home), timeout=30)
    return Path(str(path) + ".pub").read_text().strip()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--checkout", required=True, help="Absolute path of the main owning checkout")
    parser.add_argument("--run", action="store_true", help="Explicitly authorize two disposable VMs (r + participant)")
    parser.add_argument("--keep", action="store_true", help="Keep the run for inspection")
    args = parser.parse_args()
    if not args.run:
        parser.error("--run is required")
    host = Host()
    store = RunStore(host, resolve_checkout(host, args.checkout))
    import shutil
    manifest = store.create({"python": sys.executable, "limactl": shutil.which("limactl")})
    home = manifest["lima_home"]["path"]
    os.environ.update({"HOME": home, "TMPDIR": home, "XDG_CACHE_HOME": home, "SSH": "/usr/bin/ssh"})
    os.environ.pop("SSH_AUTH_SOCK", None)
    log_lines = []
    context = _context(store, manifest, log_lines.append)
    report = {"harness_run_id": manifest["run_id"], "lima_home": home, "network": manifest["network"], "checks": {}}
    started = time.monotonic()
    service = None
    failure = None

    def check(name, value, ok):
        report["checks"][name] = {"passed": bool(ok), "result": value}
        if not ok:
            raise CheckFailure(name)

    try:
        report["stage"] = "driver"
        components.create_driver(context, tools_dir=str(TOOLS))
        run = context.driver.run
        if getattr(context, "runner", None) is None:
            report["stage"] = "runner"
            keys = Path(context.run_dir) / "check-keys"
            keys.mkdir(mode=0o700)
            key = keys / "runner-root"
            info = run.create("r", ssh_public_keys=[_root_key(run, key)])
            context.runner = StandInRunner(run, info["id"], info["ipv4"], key)
        report["stage"] = "start_for_run"
        service = components.start_dns_acme(context, tools_dir=str(TOOLS))
        report.update({"service_instance": service.instance, "service_ipv4": service.address,
                       "directory": service.directory_url, "directory_ca_sha256": service.directory_ca["sha256"],
                       "issuer_root_sha256": service.issuer_root["sha256"], "pebble_start": service.pebble_start})
        report["stage"] = "participant"
        key = Path(context.run_dir) / "check-keys" / "participant-root"
        key.parent.mkdir(mode=0o700, exist_ok=True)
        info = run.create("peer", ssh_public_keys=[_root_key(run, key)])
        peer, peer_ip = info["id"], info["ipv4"]
        report.update({"participant_instance": peer, "participant_ipv4": peer_ip})
        name = "web." + service.zone
        service.set_records({name: peer_ip})

        def on_peer(command, timeout=120, input_bytes=None, allowed=(0,)):
            return run._ssh(peer, [command], user="root", identity=key, timeout=timeout, input_bytes=input_bytes,
                            allowed=allowed)

        probe = PROBE.read_bytes()
        install = "install -d -m 700 {d} && cat > {p}".format(d=shlex.quote(os.path.dirname(GUEST_PROBE)),
                                                              p=GUEST_PROBE)
        on_peer(install, input_bytes=probe)
        service.root_shell(install, input_bytes=probe)
        for path in ("directory-ca.pem", "issuer-root.pem"):
            data = (Path(context.run_dir) / "dns-acme" / path).read_bytes()
            on_peer("cat > /opt/selfrun-vps-dnsacme-check/" + path, input_bytes=data)

        def peer_probe(*argv, timeout=120):
            return json.loads(on_peer(" ".join(["python3", "-B", GUEST_PROBE] + [shlex.quote(a) for a in argv]),
                                      timeout=timeout))

        def service_probe(*argv):
            return json.loads(service.root_shell(" ".join(["python3", "-B", GUEST_PROBE] +
                                                          [shlex.quote(a) for a in argv])))

        report["stage"] = "checks"
        resolved = on_peer("cat /etc/systemd/resolved.conf.d/50-selfrun-vps-sim.conf; resolvectl dns; "
                           "resolvectl domain").decode(errors="replace")
        check("participant systemd-resolved routes the test zone to the test DNS",
              resolved.splitlines()[:3], "DNS={}".format(service.address) in resolved
              and "~" + service.zone in resolved)
        value = peer_probe("resolve", name)
        check("participant getaddrinfo test name -> participant", value, value["addresses"] == [peer_ip])
        value = peer_probe("resolve", service.acme_hostname)
        check("participant getaddrinfo ACME name -> service", value, value["addresses"] == [service.address])
        value = peer_probe("resolve", "missing." + service.zone)
        check("participant unknown test name is not resolved", value, value["addresses"] is None)
        value = peer_probe("resolve", "cloud-images.ubuntu.com")
        report["checks"]["participant public name still resolves (informational)"] = {
            "passed": bool(value["addresses"]), "result": bool(value["addresses"])}
        for transport in ("udp", "tcp"):
            value = peer_probe("dns", service.address, name, transport)
            check("guest->guest DNS 53/" + transport, value,
                  value == {"rcode": 0, "authoritative": True, "addresses": [peer_ip]})
        value = peer_probe("directory", service.directory_url, "/opt/selfrun-vps-dnsacme-check/directory-ca.pem")
        check("guest->guest ACME 14000 with directory CA", value,
              value.get("status") == 200 and "newOrder" in value.get("keys", []))
        value = peer_probe("directory", service.directory_url, "/opt/selfrun-vps-dnsacme-check/issuer-root.pem")
        check("directory transport CA is not the issuing root", value, value.get("verify") is True)
        value = peer_probe("connect", service.address, "15000")
        check("Pebble management API unreachable from participant", value, value["connected"] is False)
        report["stage"] = "containers"

        def step(command, timeout):
            text = on_peer("{{ {} ; }} 2>/opt/selfrun-vps-dnsacme-check/stderr; rc=$?; echo; echo __RC=$rc; "
                           "tail -c 1500 /opt/selfrun-vps-dnsacme-check/stderr".format(command),
                           timeout=timeout).decode(errors="replace")
            out, _, tail = text.rpartition("\n__RC=")
            rc, _, err = tail.partition("\n")
            if rc.strip() != "0":
                raise CheckFailure("{} -> rc {}: {}".format(command.split()[0], rc.strip(), err.strip()[-600:]))
            return out

        step("DEBIAN_FRONTEND=noninteractive apt-get -qq update >/dev/null && DEBIAN_FRONTEND=noninteractive "
                "apt-get -qq install -y --no-install-recommends docker.io >/dev/null", timeout=900)
        daemon = json.loads(on_peer("cat /etc/docker/daemon.json"))
        check("guest Docker uses the zone-scoped resolved stub", daemon, daemon.get("dns") == ["169.254.53.53"])
        report["container_dns_diagnostics"] = on_peer(
            "ip -br addr show selfrun-dns0; networkctl list --no-pager; ss -lnup 'sport = :53'; "
            "ss -lntp 'sport = :53'; ip route get 169.254.53.53 from 172.17.0.2 iif docker0 2>&1; "
            "cat /etc/systemd/resolved.conf.d/50-selfrun-vps-sim.conf; "
            "journalctl -b -u systemd-resolved -u systemd-networkd --no-pager -n 25 -o cat; "
            "iptables -S INPUT 2>&1 | head -5; nft list ruleset 2>/dev/null | grep -c drop",
            allowed=(0, 1)).decode(errors="replace")[-4000:].splitlines()
        try:
            value = peer_probe("dns", "169.254.53.53", name, "udp", timeout=30)
        except Exception as error:
            value = {"error": type(error).__name__}
        report["checks"]["guest -> container stub 169.254.53.53 (informational)"] = {
            "passed": value.get("addresses") == [peer_ip], "result": value}
        image = fixture.PYTHON_IMAGE
        step("docker pull -q {} >/dev/null && docker network create selfrun-vps-dns-check >/dev/null".format(
            shlex.quote(image)), timeout=600)
        container_probe = ("import json,socket,ssl,sys,urllib.request\n"
                           "def r(n):\n"
                           " try: return sorted({a[4][0] for a in socket.getaddrinfo(n,None,socket.AF_INET)})\n"
                           " except OSError: return None\n"
                           "try:\n"
                           " c=ssl.create_default_context(cafile='/ca/directory-ca.pem')\n"
                           " d='newOrder' in json.load(urllib.request.urlopen(sys.argv[4],context=c,timeout=10))\n"
                           "except Exception as e: d=type(e).__name__+': '+str(e)[:200]\n"
                           "print(json.dumps({'app':r(sys.argv[1]),'acme':r(sys.argv[2]),'public':bool(r(sys.argv[3])),"
                           "'missing':r('missing.'+sys.argv[2].split('.',1)[1]),'newOrder':d,"
                           "'resolv':open('/etc/resolv.conf').read()[-300:]}))\n")
        for network in ("bridge", "selfrun-vps-dns-check"):
            value = json.loads(step(
                "docker run --rm --network {net} -v /opt/selfrun-vps-dnsacme-check:/ca:ro {img} python -c {code} "
                "{app} {acme} cloud-images.ubuntu.com {url}".format(
                    net=network, img=shlex.quote(image), code=shlex.quote(container_probe), app=name,
                    acme=service.acme_hostname, url=shlex.quote(service.directory_url)), timeout=180))
            check("container ({}) resolves app + ACME names and reaches the directory".format(network), value,
                  value["app"] == [peer_ip] and value["acme"] == [service.address] and value["missing"] is None
                  and value["newOrder"] is True)
            report["checks"]["container ({}) public name still resolves (informational)".format(network)] = {
                "passed": value["public"], "result": value["public"]}
        report["stage"] = "checks"
        value = peer_probe("issue", service.directory_url, "/opt/selfrun-vps-dnsacme-check/directory-ca.pem", name,
                           "/opt/selfrun-vps-dnsacme-check/work", timeout=180)
        check("real HTTP-01 issuance: Pebble -> participant:80", value,
              value.get("issued") and value.get("challenge_sources") == [service.address])
        on_peer("systemd-run --unit=selfrun-vps-tls-check --collect python3 -B {} serve-tls "
                "/opt/selfrun-vps-dnsacme-check/work 60".format(GUEST_PROBE))
        time.sleep(1)
        value = service_probe("https", peer_ip, name)
        check("public roots alone reject the test certificate (service->participant:443)", value,
              value.get("verify") is True)
        issuer = service.root_shell("cat > /opt/selfrun-vps-dnsacme-check/issuer-root.pem",
                                    input_bytes=(Path(context.run_dir) / "dns-acme" / "issuer-root.pem").read_bytes())
        del issuer
        value = service_probe("https", peer_ip, name, "/opt/selfrun-vps-dnsacme-check/issuer-root.pem")
        check("guest->guest HTTPS 443 verified with issuing root", value,
              value.get("status") == 200 and value.get("body") == "selfrun-vps-sim-tls-ok")
        check("issuing root still bound to the original Pebble start", service.verify_root()["sha256"], True)
        service.root_shell("systemctl restart selfrun-vps-pebble.service")
        try:
            service.verify_root()
            rotated = False
        except Exception as error:
            rotated = "start a new run" in str(error).lower()
        check("restarted Pebble invalidates the recorded issuing root", rotated, rotated)
        report["stage"] = "done"
    except BaseException as error:
        failure = error
        report["failure"] = "{}: {}".format(type(error).__name__, str(error)[:300])
    finally:
        if service is not None:
            service.close()
        report["elapsed_seconds"] = round(time.monotonic() - started, 1)
        report["harness_log"] = log_lines
        if args.keep:
            report["teardown"] = "kept; remove with vps-sim down --run-id " + manifest["run_id"]
        else:
            result = store.teardown(manifest["run_id"])
            report["teardown"] = {"ok": result.ok, "failures": result.failures}
        evidence = Path(manifest["run_dir"]["path"]) / "dns-acme-live.json"
        try:
            evidence.write_text(json.dumps(report, indent=2, sort_keys=True) + "\n")
        except OSError:
            pass
        print(json.dumps(report, indent=2, sort_keys=True))
    return 1 if failure else 0


if __name__ == "__main__":
    sys.exit(main())
