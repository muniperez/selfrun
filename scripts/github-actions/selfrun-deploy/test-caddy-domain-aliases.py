#!/usr/bin/env python3
"""Render the production Caddy block with multiple, disabled and private bindings."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

source = Path(__file__).with_name("remote-deploy.sh").read_text()
origin_start = source.index("render_regional_origin() {")
origin_end = source.index("\nCADDY\n}\n", origin_start) + len("\nCADDY\n}\n")
origin = source[origin_start:origin_end]
start = source.index("  {\n    printf '%s' \"${SERVICES_JSON}\" | jq")
end = source.index('  } > "${CADDY_NEXT}"', start) + len('  } > "${CADDY_NEXT}"')
block = source[start:end]
cases = [
    ({"name": "portal", "public": True, "hosts": ["legacy.example.test", "nexus.example.test"], "host_port": 18082},
     "legacy.example.test {\n  reverse_proxy 127.0.0.1:18082\n}\nnexus.example.test {\n  reverse_proxy 127.0.0.1:18082\n}\n"),
    ({"name": "disabled", "public": True, "hosts": [], "host_port": 18083}, ""),
    ({"name": "private", "public": False, "hosts": ["private.example.test"], "host_port": 18084}, ""),
    ({"name": "workflow", "public": True, "host": "workflow.example.test", "host_port": 18085},
     "workflow.example.test {\n  reverse_proxy 127.0.0.1:18085\n}\n"),
]
artifacts = Path(".local/artifacts")
artifacts.mkdir(parents=True, exist_ok=True)
with tempfile.TemporaryDirectory(dir=artifacts) as directory:
    target = Path(directory) / "app.caddy.next"
    for service, expected in cases:
        env = dict(os.environ, SERVICES_JSON=json.dumps([service]), CUSTOMER="org", APP_NAME="app",
                   DOMAIN="fallback.example.test", CADDY_NEXT=str(target))
        subprocess.run(["bash", "-c", "set -euo pipefail\n" + block], env=env, check=True)
        assert target.read_text() == expected, (service, target.read_text())
    host = "origin.example.test"
    site = {"bundleId": "a" * 64, "readinessPath": "/ready",
            "edgeCidrs": ["192.0.2.0/24"], "probeCidrs": ["198.51.100.10/32", "2001:db8::10/128"]}
    env = dict(os.environ, SERVICES_JSON=json.dumps([{"name": "web", "public": True, "hosts": [host], "host_port": 18082}]),
               CUSTOMER="org", APP_NAME="app", DOMAIN="", CADDY_NEXT=str(target),
               REGIONAL_ORIGINS_JSON=json.dumps({host: site}))
    command = ["bash", "-c", "set -euo pipefail\n" + origin + "\nrender() {\n" + block + "\n}\nrender"]
    subprocess.run(command, env=env, check=True)
    regional = target.read_text()
    assert f"tls /opt/selfrun/caddy/certs/app/{site['bundleId']}/tls.crt" in regional
    assert "@selfrun_edge remote_ip 192.0.2.0/24" in regional
    assert "remote_ip 198.51.100.10/32 2001:db8::10/128\n    path /ready" in regional
    assert "handle {\n    respond 403" in regional and "client_ip" not in regional
    if "--real-caddy" in sys.argv:
        fixture = Path(directory).resolve()
        bundle = fixture / "certs" / "app" / site["bundleId"]
        bundle.mkdir(parents=True)
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
                        "-subj", f"/CN={host}", "-days", "1", "-keyout", bundle / "tls.key",
                        "-out", bundle / "tls.crt"], check=True, capture_output=True)
        caddyfile = fixture / "Caddyfile"
        caddyfile.write_text(regional.replace("/opt/selfrun/caddy/certs/", "/fixture/certs/"))
        image = json.loads((Path(__file__).resolve().parents[3] / "packaging/server/release.json").read_text())["dependencies"]["caddy"]
        subprocess.run(["docker", "run", "--rm", "--network", "none", "--pull", "never",
                        "-v", f"{fixture}:/fixture:ro", image, "caddy", "validate", "--config",
                        "/fixture/Caddyfile", "--adapter", "caddyfile"], check=True)
    env["REGIONAL_ORIGINS_JSON"] = "{}"
    assert subprocess.run(command, env=env).returncode != 0
    assert "reverse_proxy" not in target.read_text()
print("Passed: both aliases share the service port; disabled/private bindings omitted; workflow host preserved")
print("Passed: regional TLS bundle, peer-IP restrictions, exact probe path, and fail-closed missing site")
