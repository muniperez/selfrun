#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Opt-in synthetic first-boot and authenticated SSH smoke test."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shlex
import shutil
import subprocess
import sys
import time
import urllib.request

import driver as vm_contract
import hetzner
import host_platform
import lima_driver
import lima_seed


SCRIPT = b"""#!/bin/sh
set -eu
mkdir -p /var/lib/selfrun-sim-smoke
printf 'once\\n' >> /var/lib/selfrun-sim-smoke/script-once
"""

CONFIG = b"""#cloud-config
bootcmd:
  - [ sh, -c, 'mkdir -p /var/lib/selfrun-sim-smoke; echo boot >> /var/lib/selfrun-sim-smoke/config-boots' ]
write_files:
  - path: /var/lib/selfrun-sim-smoke/config-written
    permissions: '0600'
    content: configured
runcmd:
  - [ sh, -c, 'echo once >> /var/lib/selfrun-sim-smoke/config-once' ]
"""

ROOT_DISABLED = b"""#cloud-config
disable_root: true
write_files:
  - path: /var/lib/selfrun-sim-smoke/root-disabled
    permissions: '0644'
    content: disabled
"""


class SmokeFailure(RuntimeError):
    pass


class EmulatorClient:
    def __init__(self, url):
        self.url = url
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def call(self, method, path, body=None):
        data = None if body is None else json.dumps(body).encode("utf-8")
        request = urllib.request.Request(self.url + path, data=data, method=method)
        request.add_header("Authorization", "Bearer " + hetzner.TOKEN)
        if data is not None:
            request.add_header("Content-Type", "application/json")
        with self.opener.open(request, timeout=600) as response:
            return json.loads(response.read(1024 * 1024).decode("utf-8"))


def root(run, instance, identity, command, *, allowed=(0,), timeout=180):
    return run._ssh(instance, [command], user="root", identity=identity, allowed=allowed, timeout=timeout).decode().strip()


def check_guest(run, instance, identity, payload, kind, expected_boots):
    reported_digest = root(run, instance, identity, "sha256sum /var/lib/cloud/instance/user-data.txt").split()[0]
    if reported_digest != hashlib.sha256(payload).hexdigest():
        raise SmokeFailure("The guest did not receive the exact raw user-data")
    if kind == "script":
        counts = root(run, instance, identity, "wc -l < /var/lib/selfrun-sim-smoke/script-once")
        if counts != "1":
            raise SmokeFailure("The user script did not run exactly once")
    else:
        counts = root(run, instance, identity,
                      "test -f /var/lib/selfrun-sim-smoke/config-written && "
                      "wc -l < /var/lib/selfrun-sim-smoke/config-once && "
                      "wc -l < /var/lib/selfrun-sim-smoke/config-boots").split()
        if counts != ["1", str(expected_boots)]:
            if all(count.isdecimal() for count in counts):
                raise SmokeFailure("Cloud-config marker counts differ: " + ",".join(counts))
            raise SmokeFailure("Cloud-config marker counts are invalid")


def reboot_guest(run, instance, identity):
    original = root(run, instance, identity, "cat /proc/sys/kernel/random/boot_id")
    root(run, instance, identity, "systemctl reboot", allowed=(0, 255), timeout=25)
    deadline = time.monotonic() + 120
    while time.monotonic() < deadline:
        time.sleep(2)
        try:
            current = root(run, instance, identity, "cat /proc/sys/kernel/random/boot_id", timeout=15)
            if current and current != original:
                root(run, instance, identity, "cloud-init status --wait", allowed=(0, 2), timeout=120)
                return
        except (lima_driver.DriverError, OSError):
            continue
    raise SmokeFailure("Guest reboot did not complete")


def wrong_host_key_is_rejected(run, instance, identity, wrong_public):
    state, _ = run._state(instance)
    info = run._instance_inventory(instance)
    wrong_hosts = run.home / "_home" / "wrong-hosts"
    wrong_hosts.write_text("lima-" + instance + " " + wrong_public + "\n", encoding="ascii")
    wrong_hosts.chmod(0o600)
    args = [
        "/usr/bin/ssh", "-F", "/dev/null", "-o", "BatchMode=yes",
        "-o", "StrictHostKeyChecking=yes", "-o", "UserKnownHostsFile=" + str(wrong_hosts),
        "-o", "GlobalKnownHostsFile=/dev/null", "-o", "HostKeyAlias=lima-" + instance,
        "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none", "-o", "ForwardAgent=no",
        "-o", "ControlMaster=no", "-o", "ControlPath=none", "-o", "ConnectTimeout=10",
        "-i", str(identity), "-p", str(info["sshLocalPort"]), "root@127.0.0.1", "true",
    ]
    run.runner.run(args, env=run._env(), cwd=str(run.home), timeout=20, allowed=(255,))
    if not (state / "verified").is_file():
        raise SmokeFailure("Authenticated host-key state disappeared")


def check_root_disabled(run, instance, identity):
    run._ssh(instance, ["true"], user="ubuntu", identity=identity)
    run._ssh(instance, ["sudo", "-n", "true"], allowed=(1,), timeout=15)
    if run._ssh(instance, ["cat", "/var/lib/selfrun-sim-smoke/root-disabled"]).strip() != b"disabled":
        raise SmokeFailure("The root-disabled cloud-config marker is missing")
    output = run._ssh(instance, ["printf", "vps-sim-root-access"], user="root", identity=identity,
                      allowed=(0, 1, 142, 255), timeout=30)
    if b"vps-sim-root-access" in output:
        raise SmokeFailure("The cloud-config root-login restriction was not respected")


def wrapper_rejects_another_guest(first, first_name, second, second_name):
    first_state, _ = first._state(first_name)
    second_state, _ = second._state(second_name)
    if lima_seed.known_key(first_state / "known_hosts") == lima_seed.known_key(second_state / "known_hosts"):
        raise SmokeFailure("The two fresh VMs have the same SSH host key")
    second._ssh(second_name, ["true"])
    port = second._instance_inventory(second_name)["sshLocalPort"]
    args = [
        str(first.home / "_bin" / "ssh"), "-F", "/dev/null", "-o", "BatchMode=yes",
        "-o", "StrictHostKeyChecking=no", "-o", "UserKnownHostsFile=/dev/null",
        "-o", "HostKeyAlias=lima-" + second_name, "-o", "IdentitiesOnly=yes",
        "-o", "IdentityAgent=none", "-o", "ForwardAgent=no", "-o", "ControlMaster=no",
        "-o", "ControlPath=none", "-o", "ConnectTimeout=10",
        "-i", str(second.home / "_config" / "user"), "-p", str(port),
        lima_seed.USER + "@127.0.0.1", "true",
    ]
    result = subprocess.run(args, env=first._env(wrapper_instance=first_name, port=1),
                            cwd=str(first.home), stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=30, check=False)
    if result.returncode != 255 or b"Host key verification failed" not in result.stderr:
        raise SmokeFailure("The Lima SSH wrapper did not reject another guest's host key")
    second._ssh(second_name, ["true"])


def peer_ssh_banner(run, source, destination_ipv4):
    code = ("import socket; c=socket.create_connection(({},22),10); "
            "assert c.recv(255).startswith(b'SSH-'); c.close()").format(repr(destination_ipv4))
    run._ssh(source, ["/usr/bin/python3", "-c", shlex.quote(code)], timeout=25)


def create_vm(run, adapter, server_id, name, payload=None, keys=(), emulator=None, key_id=None):
    if adapter is None:
        return run.create(name, user_data=payload, ssh_public_keys=keys)
    if emulator is None:
        request = vm_contract.VmCreateRequest(
            server_id, name, "synthetic-smoke", "synthetic", "ubuntu-24.04", run.guest.api_arch, 2, 2048, 8,
            tuple(keys), None if payload is None else payload.decode("utf-8"),
        )
        info = adapter.create(request)
        ipv4 = info.ipv4
    else:
        if keys and key_id is None:
            raise SmokeFailure("The emulator SSH key was not registered")
        body = {"name": name, "server_type": run.guest.server_type, "location": "fsn1", "image": "ubuntu-24.04",
                "ssh_keys": [key_id] if keys else []}
        if payload is not None:
            body["user_data"] = payload.decode("utf-8")
        server = emulator.call("POST", "servers", body)["server"]
        if server["id"] != server_id or server["status"] != "running":
            raise SmokeFailure("The emulator did not return the expected running server")
        ipv4 = server["public_net"]["ipv4"]["ip"]
        inspected = emulator.call("GET", "servers/" + str(server_id))["server"]
        if inspected["status"] != "running" or inspected["public_net"]["ipv4"]["ip"] != ipv4:
            raise SmokeFailure("The emulator could not inspect its created server")
    matches = [instance for instance, _, meta in run._states() if meta.get("server_id") == server_id]
    if len(matches) != 1:
        raise SmokeFailure("The harness driver did not retain the VM's ownership mapping")
    return {"id": matches[0], "ipv4": ipv4}


def delete_vm(run, adapter, server_id, instance, emulator=None):
    if adapter is None:
        run.delete(instance)
    else:
        if emulator is None:
            adapter.delete(server_id)
        else:
            emulator.call("DELETE", "servers/" + str(server_id))
        if adapter.inspect(server_id) is not None:
            raise SmokeFailure("The deleted harness VM is still inspectable")


def teardown_harness(store, manifest):
    result = store.teardown(manifest["run_id"], purge=True)
    if not result.ok:
        raise SmokeFailure("Harness teardown is incomplete; the run is retained")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--owner", required=True, help="Absolute path of the main owning product checkout")
    parser.add_argument("--run", action="store_true", help="Explicitly authorize synthetic disposable VMs")
    parser.add_argument("--harness", action="store_true", help="Use the manifest-owned #472 driver seam")
    parser.add_argument("--emulator", action="store_true", help="Use the loopback API and the 40-GiB host-architecture fixture (cax11 or cx23)")
    parser.add_argument("--scenario", choices=("both", "script", "cloud-config", "root-disabled", "peer", "isolation"),
                        default="both")
    args = parser.parse_args()
    if not args.run:
        parser.error("--run is required")
    if args.emulator and (not args.harness or args.scenario in ("peer", "isolation")):
        parser.error("--emulator requires --harness and a cloud-init scenario")
    checkout = Path(__file__).resolve().parents[2]
    revision = subprocess.check_output(["git", "-C", str(checkout), "rev-parse", "HEAD"], text=True).strip()
    dirty = bool(subprocess.check_output(["git", "-C", str(checkout), "status", "--porcelain"], text=True).strip())
    lima_binary = shutil.which("limactl")
    report = {"revision": revision, "worktree_dirty": dirty, "lima": "2.3.0",
              "lima_sha256": lima_seed.digest(lima_binary) if lima_binary else None,
              "python": platform.python_version(), "macos": platform.mac_ver()[0],
              "architecture": platform.machine(), "image_sha256": host_platform.current().image_sha256,
              "harness": args.harness, "emulator": args.emulator, "scenarios": []}
    run = None
    other = None
    store = None
    manifest = None
    adapter = None
    emulator_handle = None
    emulator = None
    primary_closed = False
    failure = None
    try:
        if args.harness:
            from harness.checkout import resolve_checkout
            from harness.cli import _context
            from harness.components import start_emulator
            from harness.runs import RunStore
            from harness.system import Host
            host = Host()
            store = RunStore(host, resolve_checkout(host, args.owner))
            manifest = store.create({"python": sys.executable, "limactl": lima_binary})
            owned_home = manifest["lima_home"]["path"]
            report.update({"harness_run_id": manifest["run_id"], "home": owned_home,
                           "network": manifest["network"]})
            os.environ.update({"HOME": owned_home, "TMPDIR": owned_home, "XDG_CACHE_HOME": owned_home,
                               "SSH": "/usr/bin/ssh"})
            os.environ.pop("SSH_AUTH_SOCK", None)
            context = _context(store, manifest, lambda _: None)
            adapter = lima_driver.create_run_driver(context)
            run = adapter.run
            if args.emulator:
                emulator_handle = start_emulator(adapter)
                emulator = EmulatorClient(emulator_handle.url)
        else:
            run = lima_driver.LimaRun.new(args.owner)
        report["home"] = str(run.home)
        report["network"] = run.network
        report["free_bytes_before_vms"] = shutil.disk_usage(str(run.home)).free
        if args.scenario == "peer":
            report["stage"] = "peer:first-vm"
            first = create_vm(run, adapter, 1, "peer-a")
            report["stage"] = "peer:second-vm"
            second = create_vm(run, adapter, 2, "peer-b")
            if first["ipv4"] == second["ipv4"]:
                raise SmokeFailure("Two active peers have the same guest address")
            scenario = {"kind": "peer-tcp", "first_ipv4": first["ipv4"], "second_ipv4": second["ipv4"]}
            report["scenarios"].append(scenario)
            report["stage"] = "peer:bidirectional-tcp"
            peer_ssh_banner(run, first["id"], second["ipv4"])
            peer_ssh_banner(run, second["id"], first["ipv4"])
            scenario["bidirectional_ssh_banners"] = True
            delete_vm(run, adapter, 1, first["id"])
            if run.inspect(second["id"])["ipv4"] != second["ipv4"]:
                raise SmokeFailure("Deleting one peer affected the other")
            scenario["second_vm_survived_first_delete"] = True
            delete_vm(run, adapter, 2, second["id"])
        elif args.scenario == "isolation":
            report["stage"] = "isolation:first-vm"
            first = create_vm(run, adapter, 1, "isolation-a")
            report["stage"] = "isolation:second-run"
            other = lima_driver.LimaRun.new(args.owner)
            report["other_home"] = str(other.home)
            second = create_vm(other, None, 1, "isolation-b")
            scenario = {"kind": "two-runs", "first_ipv4": first["ipv4"], "second_ipv4": second["ipv4"]}
            report["scenarios"].append(scenario)
            report["stage"] = "isolation:strict-wrapper"
            wrapper_rejects_another_guest(run, first["id"], other, second["id"])
            scenario["wrapper_rejected_other_host_key"] = True
            before = other.inspect(second["id"])
            report["stage"] = "isolation:remove-first-run"
            delete_vm(run, adapter, 1, first["id"])
            if store is not None:
                teardown_harness(store, manifest)
            else:
                run.close()
            primary_closed = True
            if other.inspect(second["id"]) != before:
                raise SmokeFailure("Removing the first run affected the second VM")
            scenario["second_vm_survived_first_run_cleanup"] = True
            other.delete(second["id"])
        else:
            identity = run.home / "_home" / "client"
            wrong_identity = run.home / "_home" / "wrong-client"
            for key in (identity, wrong_identity):
                run.runner.run(["/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", str(key)],
                               env=run._env(), cwd=str(run.home), timeout=30)
            pub = Path(str(identity) + ".pub").read_text(encoding="ascii").strip()
            wrong_pub = Path(str(wrong_identity) + ".pub").read_text(encoding="ascii").strip()
            key_id = None
            if emulator is not None:
                key_id = emulator.call("POST", "ssh_keys", {"name": "synthetic", "public_key": pub})["ssh_key"]["id"]
            scenarios = [(kind, payload) for kind, payload in
                         (("script", SCRIPT), ("cloud-config", CONFIG), ("root-disabled", ROOT_DISABLED))
                         if args.scenario == kind or (args.scenario == "both" and kind != "root-disabled")]
            for server_id, (kind, payload) in enumerate(scenarios, 1):
                scenario = {"kind": kind}
                report["scenarios"].append(scenario)
                report["stage"] = kind + ":create"
                instance = create_vm(run, adapter, server_id, "smoke-" + kind, payload, [pub], emulator, key_id)
                name = instance["id"]
                scenario.update({"instance": name, "ipv4": instance["ipv4"]})
                if emulator is not None:
                    scenario["emulator_catalog"] = run.guest.server_type
                    scenario["emulator_create_and_inspect"] = True
                if kind == "root-disabled":
                    report["stage"] = kind + ":user-override"
                    check_root_disabled(run, name, identity)
                    scenario["root_login_restricted"] = True
                    scenario["provider_key_authenticated_default_user"] = True
                    scenario["service_user_lacks_passwordless_sudo"] = True
                    report["stage"] = kind + ":delete"
                    delete_vm(run, adapter, server_id, name, emulator)
                    if emulator is not None:
                        scenario["emulator_delete"] = True
                    continue
                report["stage"] = kind + ":first-boot"
                check_guest(run, name, identity, payload, kind, 1)
                scenario.update({"raw_userdata_sha256_matches": True, "first_boot_once": True})
                report["stage"] = kind + ":ssh-negative-checks"
                root(run, name, wrong_identity, "true", allowed=(255,), timeout=30)
                wrong_host_key_is_rejected(run, name, identity, wrong_pub)
                scenario.update({"authenticated_strict_ssh": True, "wrong_client_rejected": True,
                                 "wrong_host_key_rejected": True})
                report["stage"] = kind + ":guest-reboot"
                reboot_guest(run, name, identity)
                check_guest(run, name, identity, payload, kind, 2)
                scenario["guest_reboot"] = True
                report["stage"] = kind + ":lima-stop-start"
                before_stop = root(run, name, identity, "cat /proc/sys/kernel/random/boot_id")
                run.restart_for_validation(name)
                after_start = root(run, name, identity, "cat /proc/sys/kernel/random/boot_id")
                if before_stop == after_start:
                    raise SmokeFailure("Lima stop/start did not produce a new guest boot")
                check_guest(run, name, identity, payload, kind, 3)
                scenario.update({"ipv4_after_restart": run.inspect(name)["ipv4"], "lima_stop_start": True,
                                 "cloud_config_bootcmd_per_boot": kind == "cloud-config"})
                report["stage"] = kind + ":delete"
                delete_vm(run, adapter, server_id, name, emulator)
                if emulator is not None:
                    scenario["emulator_delete"] = True
        report.pop("stage", None)
    except (Exception, KeyboardInterrupt) as exc:
        failure = exc
        report["error"] = type(exc).__name__
        if isinstance(exc, (lima_driver.DriverError, SmokeFailure)):
            report["error_stage"] = str(exc)
        if exc.__cause__ is not None:
            report["cause"] = type(exc.__cause__).__name__
            if isinstance(exc.__cause__, lima_driver.DriverError):
                report["cause_stage"] = str(exc.__cause__)
    finally:
        emulator_closed = True
        if emulator_handle is not None:
            try:
                emulator_handle.close()
            except Exception as exc:
                report["emulator_cleanup"] = "incomplete; run retained"
                report["emulator_cleanup_error"] = type(exc).__name__
                failure = failure or exc
                emulator_closed = False
            else:
                report["emulator_cleanup"] = "complete"
        if primary_closed:
            report["cleanup"] = "complete"
        elif run is not None or (store is not None and manifest is not None):
            if failure is not None or not emulator_closed:
                report["cleanup"] = "retained; reconcile before teardown"
            else:
                try:
                    if store is not None:
                        teardown_harness(store, manifest)
                    else:
                        run.close()
                    report["cleanup"] = "complete"
                except Exception as exc:
                    report["cleanup"] = "incomplete; isolated home retained"
                    report["cleanup_error"] = type(exc).__name__
                    failure = failure or exc
        elif failure is not None:
            report["cleanup"] = "retain any allocated state for reconciliation"
        if other is not None:
            if failure is not None or not emulator_closed:
                report["other_cleanup"] = "retained; reconcile before teardown"
            else:
                try:
                    other.close()
                    report["other_cleanup"] = "complete"
                except Exception as exc:
                    report["other_cleanup"] = "incomplete; isolated home retained"
                    report["other_cleanup_error"] = type(exc).__name__
                    failure = failure or exc
    print(json.dumps(report, sort_keys=True))
    return 130 if isinstance(failure, KeyboardInterrupt) else 1 if failure else 0


if __name__ == "__main__":
    sys.exit(main())
