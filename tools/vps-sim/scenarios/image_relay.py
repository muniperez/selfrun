# SPDX-License-Identifier: MPL-2.0
"""`image-relay`: deploy a locally built image through a disposable MinIO relay store."""

import hashlib
import json
import os
import re
import secrets
import shlex
import stat
import time

from . import seed_deploy
from .framework import Scenario, Step, StepFailed
from .runner_vm import WORKDIR

NAME = "image-relay"
MINIO_IMAGES = {
    "linux/amd64": "ghcr.io/disaster37/minio@sha256:a447f50c0c9402081a5056ce33fac756c0ca8ce3843671e0ef4ed6e267516fa3",
    "linux/arm64": "ghcr.io/disaster37/minio@sha256:f75baa31e11b695a12a5252bf8f2bd44e38fb6f5467d8a90984360bb36ce5dd0",
}
REGISTRY_IMAGE = "registry:3.1.2@sha256:01cd312e67026f06f5d89c3e133a4a9adc7cb9eeb9b1194e0b2954dfd770efd2"
MINIO_ROOT = "/var/lib/selfrun-vps-sim-relay"
MINIO_CERTS = MINIO_ROOT + "/certs"
MINIO_DATA = MINIO_ROOT + "/data"
MINIO_BUCKET = "vps-sim-relay"
RELAY_PREFIX = "vps-sim-relay/"
RELAY_URL_LIFETIME = "00:30:00"
RELAY_OBJECT_MAX_AGE = "01:00:00"


def _target(state, command, *, input_bytes=None, timeout=300):
    result = seed_deploy._target_root(state, command, input_bytes=input_bytes, timeout=timeout)
    if result.returncode:
        raise StepFailed("simulator target command failed (exit {}): {}".format(
            result.returncode, result.output.strip().splitlines()[-1:] or ["no output"]))
    return result.output.strip()


def _private_directory(path):
    os.makedirs(path, mode=0o700, exist_ok=True)
    os.chmod(path, 0o700)
    return path


def _read(path):
    with open(path, "rb") as handle:
        return handle.read()


def _reported_container_id(output):
    ids = [line.strip() for line in output.splitlines()
           if re.fullmatch(r"(?:[0-9a-f]{12}|[0-9a-f]{64})", line.strip())]
    return ids[-1] if ids else None


def _cli_build_diagnostics(state):
    result = state.runner.sh("tail -n 20 {}".format(shlex.quote(seed_deploy.APP_DEPLOY_LOG)), timeout=30)
    if result.returncode:
        return []
    lines = []
    for line in result.output.splitlines():
        if not re.search(r"(?i)error|failed|denied|exception|unsupported", line):
            continue
        line = re.sub(r"(?i)(authorization|bearer|token|secret|password|credential|access.?key)\S*",
                      "[REDACTED]", line)
        line = re.sub(r"https?://\S+", "[URL]", line)
        lines.append(line[:300])
    return lines[-5:]


def _api_error_diagnostics(state):
    try:
        api_ids = _target(
            state,
            "docker ps --filter label=com.docker.compose.project=selfrun "
            "--filter label=com.docker.compose.service=api --no-trunc --format '{{.ID}}'",
        ).splitlines()
        if len(api_ids) != 1 or not re.fullmatch(r"[0-9a-f]{64}", api_ids[0]):
            return []
        logs = _target(state, "docker logs --tail 100 {}".format(shlex.quote(api_ids[0])), timeout=30)
    except StepFailed:
        return []
    lines = []
    for line in logs.splitlines():
        if not re.search(r"(?i)registry|amazon|s3|minio|exception|error|failed|denied", line):
            continue
        line = re.sub(r"(?i)(authorization|bearer|token|secret|password|credential|access.?key)\S*",
                      "[REDACTED]", line)
        line = re.sub(r"https?://\S+", "[URL]", line)
        lines.append(line[:300])
    return lines[-20:]


def _worker_relay_diagnostics(state):
    try:
        worker_ids = _target(
            state,
            "docker ps --filter label=com.docker.compose.project=selfrun "
            "--filter label=com.docker.compose.service=worker --no-trunc --format '{{.ID}}'",
        ).splitlines()
        worker_ids = [value for value in worker_ids if re.fullmatch(r"[0-9a-f]{64}", value)]
        if len(worker_ids) != 1:
            return []
        logs = _target(state, "docker logs --tail 2000 {}".format(shlex.quote(worker_ids[0])), timeout=30)
    except StepFailed:
        return []
    lines = []
    for line in logs.splitlines():
        if not re.search(r"(?i)relay|amazon|s3|exception|error|failed|denied", line):
            continue
        line = re.sub(r"(?i)(authorization|bearer|token|secret|password|credential|access.?key)\S*",
                      "[REDACTED]", line)
        line = re.sub(r"https?://\S+", "[URL]", line)
        lines.append(line[:300])
    return lines[-10:]


def _openssl(state, args, *, cwd):
    result = state.host.run(["openssl", *args], env=state.context.env, cwd=cwd, timeout=60)
    if not result.ok:
        raise StepFailed("could not create the disposable MinIO TLS identity")


def _write_target(state, path, data, mode="0600"):
    command = "umask 077; install -d -m 0700 {directory}; cat > {path}; chmod {mode} {path}".format(
        directory=shlex.quote(os.path.dirname(path)), path=shlex.quote(path), mode=mode)
    _target(state, command, input_bytes=data)


def _start_minio(state, ca_path, server_cert, server_key, access_key, secret_key, image):
    for path, data, mode in (
        (MINIO_CERTS + "/public.crt", _read(server_cert), "0644"),
        (MINIO_CERTS + "/private.key", _read(server_key), "0600"),
        (MINIO_CERTS + "/CAs/ca.crt", _read(ca_path), "0644"),
    ):
        _write_target(state, path, data, mode)

    ip = state.target["ipv4"]
    command = (
        "set -eu; docker rm -f vps-sim-minio >/dev/null 2>&1 || true; "
        "uid=$(docker run --pull=missing --rm --entrypoint /bin/sh {image} -c 'id -u'); "
        "gid=$(docker run --pull=missing --rm --entrypoint /bin/sh {image} -c 'id -g'); "
        "home=$(docker run --pull=missing --rm --entrypoint /bin/sh {image} -c 'printf %s \"$HOME\"'); "
        "case \"$home\" in /*) ;; *) echo 'MinIO image has no absolute HOME' >&2; exit 1 ;; esac; "
        "docker run --pull=missing --rm --user 0:0 --volume {data}:/data "
        "--volume {certs}:/certs "
        "--env MINIO_UID=\"$uid\" --env MINIO_GID=\"$gid\" "
        "--entrypoint /bin/sh {image} -c 'chown -R \"$MINIO_UID:$MINIO_GID\" /data /certs; "
        "chmod 0700 /certs /certs/CAs; chmod 0600 /certs/private.key'; "
        "docker run --pull=missing --detach --name vps-sim-minio --restart=no "
        "--publish {ip}:9000:9000 --volume {certs}:\"$home/.minio/certs\":ro "
        "--volume {data}:/data --env MINIO_ROOT_USER={access} "
        "--env MINIO_ROOT_PASSWORD={secret} {image} server /data --address :9000"
    ).format(ip=shlex.quote(ip), certs=shlex.quote(MINIO_CERTS), data=shlex.quote(MINIO_DATA),
             access=shlex.quote(access_key), secret=shlex.quote(secret_key), image=shlex.quote(image))
    launch_id = _reported_container_id(_target(state, command, timeout=1200))
    if launch_id is None:
        raise StepFailed("MinIO did not report a valid Docker container ID")
    container_id = launch_id if len(launch_id) == 64 else _target(
        state, "docker inspect --format '{{.Id}}' vps-sim-minio")
    if not re.fullmatch(r"[0-9a-f]{64}", container_id) or (
            len(launch_id) == 12 and not container_id.startswith(launch_id)):
        raise StepFailed("MinIO container identity did not match its Docker launch result")

    ca_data = _read(ca_path)
    ca_remote = WORKDIR + "/relay/minio-ca.crt"
    state.runner.upload(ca_data, ca_remote, mode="0644")
    state.runner.root(
        "set -e; install -d -m 0755 /usr/local/share/ca-certificates; "
        "install -m 0644 {source} /usr/local/share/ca-certificates/vps-sim-minio.crt; "
        "update-ca-certificates >/dev/null".format(source=shlex.quote(ca_remote)),
        timeout=120)
    endpoint = "https://{}:9000/minio/health/ready".format(ip)
    for _ in range(60):
        probe = state.runner.sh(
            "curl -fsS --max-time 3 --cacert {ca} {url}".format(
                ca=shlex.quote(ca_remote), url=shlex.quote(endpoint)),
            timeout=10)
        if probe.returncode == 0 and not probe.output.strip():
            break
        time.sleep(1)
    else:
        logs = _target(state, "docker logs --tail 12 vps-sim-minio", timeout=30)
        raise StepFailed("MinIO did not become ready: {}".format(logs[-500:]))

    client = (
        "docker run --pull=missing --rm --network host --entrypoint /bin/sh "
        "--env MINIO_ROOT_USER={access} --env MINIO_ROOT_PASSWORD={secret} {image} -c "
        "{script}"
    ).format(
        access=shlex.quote(access_key), secret=shlex.quote(secret_key),
        image=shlex.quote(image),
        script=shlex.quote(
            "set -eu; mc --insecure alias set sim https://{ip}:9000 "
            "\"$MINIO_ROOT_USER\" \"$MINIO_ROOT_PASSWORD\"; "
            "mc --insecure mb --ignore-existing sim/{bucket}; "
            "mc --insecure ls --recursive sim/{bucket}"
        ).format(ip=ip, bucket=MINIO_BUCKET))
    _target(state, client, timeout=1200)

    image_id = _target(state, "docker image inspect --format '{{{{.Id}}}}' {}".format(shlex.quote(image)))
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", image_id):
        raise StepFailed("MinIO image did not report a verified local image ID: {!r}".format(image_id[-160:]))
    state.facts["minio_image_id"] = image_id.splitlines()[-1]
    state.facts["minio_container_id"] = container_id[:12]


def _start_registry(state, registry_cert):
    cert = MINIO_ROOT + "/registry-signing.crt"
    _write_target(state, cert, _read(registry_cert), "0644")
    network = _target(
        state,
        "docker network ls --filter label=com.docker.compose.project=selfrun "
        "--filter label=com.docker.compose.network=private --no-trunc --format '{{.Name}}'",
    ).splitlines()
    if len(network) != 1 or not re.fullmatch(r"[a-z0-9_-]+", network[0]):
        raise StepFailed("could not identify the Selfrun private Compose network")
    api_ids = _target(
        state,
        "docker ps --filter label=com.docker.compose.project=selfrun "
        "--filter label=com.docker.compose.service=api --no-trunc --format '{{.ID}}'",
    ).splitlines()
    if len(api_ids) != 1 or not re.fullmatch(r"[0-9a-f]{64}", api_ids[0]):
        raise StepFailed("could not identify the API container for registry storage")
    volume = _target(
        state,
        "docker inspect --format '{{{{range .Mounts}}}}{{{{if eq .Destination \"/var/lib/selfrun/registry\"}}}}"
        "{{{{.Name}}}}{{{{end}}}}{{{{end}}}}' {}".format(shlex.quote(api_ids[0])),
    )
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]*", volume):
        raise StepFailed("the API registry storage volume is not mounted")
    command = (
        "set -eu; docker rm -f vps-sim-registry >/dev/null 2>&1 || true; "
        "docker run --pull=missing --detach --name vps-sim-registry --restart=no --user 0:0 "
        "--network {network} --network-alias registry "
        "--volume {cert}:/auth/cert.pem:ro --volume {volume}:/var/lib/registry "
        "--env REGISTRY_LOG_LEVEL=warn --env REGISTRY_HTTP_ADDR=0.0.0.0:5000 "
        "--env REGISTRY_HTTP_RELATIVEURLS=true --env REGISTRY_HTTP_SECRET={secret} "
        "--env REGISTRY_STORAGE_DELETE_ENABLED=true --env REGISTRY_AUTH=token "
        "--env REGISTRY_AUTH_TOKEN_REALM=http://api:8080/api/registry/token "
        "--env REGISTRY_AUTH_TOKEN_SERVICE=selfrun-registry "
        "--env REGISTRY_AUTH_TOKEN_ISSUER=selfrun-registry "
        "--env REGISTRY_AUTH_TOKEN_ROOTCERTBUNDLE=/auth/cert.pem "
        "--env OTEL_TRACES_EXPORTER=none {image}; "
        "sleep 2; test \"$(docker inspect --format '{{{{.State.Status}}}}' vps-sim-registry)\" = running"
    ).format(
        network=shlex.quote(network[0]), cert=shlex.quote(cert), volume=shlex.quote(volume),
        secret=shlex.quote(secrets.token_hex(32)), image=shlex.quote(REGISTRY_IMAGE))
    _target(state, command, timeout=1200)
    registry_image_id = _target(
        state, "docker image inspect --format '{{{{.Id}}}}' {}".format(shlex.quote(REGISTRY_IMAGE)))
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", registry_image_id):
        raise StepFailed("test registry did not report a verified local image ID")
    state.facts["registry_image_id"] = registry_image_id


def _enable_relay(state, ca_path, access_key, secret_key, registry_cert, registry_key):
    secret_dir = "/opt/selfrun/secrets"
    runtime = json.loads(_target(
        state,
        "python3 -c 'import json; s=json.load(open(\"/opt/selfrun/installation.json\")); "
        "c=s[\"configuration\"]; print(json.dumps({k:c[k] for k in "
        "(\"apiUrl\", \"consoleUrl\", \"apiHostname\", \"consoleHostname\", \"appDomain\")} | "
        "{\"installationId\":s[\"installationId\"], \"manageDnsRecords\":c.get(\"manageDnsRecords\", False), "
        "\"sourceUrl\":c.get(\"sourceUrl\", \"https://github.com/muniperez/selfrun\")}))'",
    ))
    installation_id = runtime.get("installationId", "")
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._:-]{0,127}", installation_id):
        raise StepFailed("running API container has no valid persistent installation identity")
    host_id = _target(
        state,
        "python3 -c 'from pathlib import Path; p=Path(\"/opt/selfrun/host-id\"); "
        "print(p.read_text().strip() if p.exists() else \"\")'",
    )
    for name, value in (
        ("registry-relay-access-key-id", access_key),
        ("registry-relay-secret-access-key", secret_key),
    ):
        _target(state, "umask 077; printf %s {} > {}/{}; chmod 0600 {}/{}".format(
            shlex.quote(value), secret_dir, name, secret_dir, name))

    env_values = {
        "API_URL": runtime["apiUrl"],
        "CONSOLE_URL": runtime["consoleUrl"],
        "API_HOSTNAME": runtime["apiHostname"],
        "CONSOLE_HOSTNAME": runtime["consoleHostname"],
        "APP_DOMAIN": runtime["appDomain"],
        "MANAGE_DNS_RECORDS": str(runtime["manageDnsRecords"]).lower(),
        "SELFRUN_SOURCE_URL": runtime["sourceUrl"],
        "SELFRUN_INSTALLATION_ID": installation_id,
        "SELFRUN_SECRETS_DIR": secret_dir,
        "SELFRUN_HOST_ID": host_id,
        "SELFRUN_GOOGLE_OIDC_ENABLED": "false",
        "Registry__Enabled": "true",
        "SELFRUN_REGISTRY_RELAY_ENDPOINT": "https://{}:9000".format(state.target["ipv4"]),
        "SELFRUN_REGISTRY_RELAY_REGION": "us-east-1",
        "SELFRUN_REGISTRY_RELAY_BUCKET": MINIO_BUCKET,
        "SELFRUN_REGISTRY_RELAY_PREFIX": RELAY_PREFIX,
        "SELFRUN_REGISTRY_RELAY_PART_SIZE_BYTES": str(5 * 1024 * 1024),
        "SELFRUN_REGISTRY_RELAY_URL_LIFETIME": RELAY_URL_LIFETIME,
        "SELFRUN_REGISTRY_RELAY_OBJECT_MAX_AGE": RELAY_OBJECT_MAX_AGE,
        "Registry__PublicUrl": runtime["apiUrl"],
        "Registry__BackendUrl": "http://registry:5000",
    }
    lines = "\n".join("{}={}".format(key, value) for key, value in env_values.items()) + "\n"
    _target(state, "cat >> /opt/selfrun/bundle/images.env", input_bytes=lines.encode())
    _target(state, "chmod 0600 /opt/selfrun/bundle/images.env")
    registry_url_overlay = """services:
  api:
    environment:
      Registry__PublicUrl: ${Registry__PublicUrl:?set local registry URL}
      Registry__BackendUrl: ${Registry__BackendUrl:?set local registry backend}
      Registry__StoragePath: /var/lib/selfrun/registry
    volumes:
      - registry-data:/var/lib/selfrun/registry
  worker:
    environment:
      Logging__LogLevel__Default: Information
      Registry__PublicUrl: ${Registry__PublicUrl:?set local registry URL}
      Registry__BackendUrl: ${Registry__BackendUrl:?set local registry backend}
      Registry__StoragePath: /var/lib/selfrun/registry
    volumes:
      - registry-data:/var/lib/selfrun/registry
volumes:
  registry-data:
"""
    registry_url_overlay_path = MINIO_ROOT + "/compose.registry-url.yml"
    _write_target(state, registry_url_overlay_path, registry_url_overlay.encode(), "0600")

    runtime_env = " ".join("{}={}".format(key, shlex.quote(value))
                           for key, value in env_values.items()
                           if key in {"API_URL", "CONSOLE_URL", "API_HOSTNAME", "CONSOLE_HOSTNAME", "APP_DOMAIN",
                                      "MANAGE_DNS_RECORDS", "SELFRUN_SOURCE_URL", "SELFRUN_INSTALLATION_ID",
                                      "SELFRUN_SECRETS_DIR", "SELFRUN_HOST_ID", "SELFRUN_GOOGLE_OIDC_ENABLED",
                                      "Registry__PublicUrl", "Registry__BackendUrl"})
    compose = (
        "env {runtime_env} docker compose --project-name selfrun --project-directory /opt/selfrun/bundle "
        "--env-file /opt/selfrun/bundle/images.env "
        "-f /opt/selfrun/bundle/compose.yml "
        "-f /opt/selfrun/bundle/compose.registry-relay.yml "
        "-f {registry_url_overlay} up -d api worker"
    ).format(runtime_env=runtime_env, registry_url_overlay=shlex.quote(registry_url_overlay_path))
    _target(state, compose, timeout=600)

    test_ca = state.dns.verify_root()
    with open(test_ca["path"], "rb") as handle:
        test_ca_data = handle.read()
    if hashlib.sha256(test_ca_data).hexdigest() != test_ca["sha256"]:
        raise StepFailed("test ACME root differs from the simulator's recorded SHA256")
    minio_ca_target = MINIO_ROOT + "/minio-ca.crt"
    acme_ca_target = MINIO_ROOT + "/acme-ca.crt"
    _write_target(state, minio_ca_target, _read(ca_path), "0644")
    _write_target(state, acme_ca_target, test_ca_data, "0644")
    registry_cert_target = MINIO_ROOT + "/registry-signing.crt"
    registry_key_target = MINIO_ROOT + "/registry-signing.key"
    _write_target(state, registry_cert_target, _read(registry_cert), "0644")
    _write_target(state, registry_key_target, _read(registry_key), "0600")
    _start_registry(state, registry_cert)
    trust = r"""set -eu
minio_ca=$1
acme_ca=$2
registry_cert=$3
registry_key=$4
registry_uid=
registry_gid=
for service in api worker; do
  ids=$(docker ps --filter label=com.docker.compose.project=selfrun \
    --filter label=com.docker.compose.service="$service" --no-trunc --format '{{.ID}}')
  [ "$(printf '%s\n' "$ids" | sed '/^$/d' | wc -l | tr -d ' ')" = 1 ] || {
    echo "expected one running selfrun $service container" >&2; exit 31;
  }
  id=$(printf '%s\n' "$ids" | sed -n '1p')
  case "$id" in *[!0-9a-f]*) echo "invalid container id" >&2; exit 32;; esac
  [ "${#id}" = 64 ] || { echo "invalid container id length" >&2; exit 33; }
  uid=$(docker exec "$id" id -u)
  gid=$(docker exec "$id" id -g)
  if [ "$service" = api ]; then
    registry_uid=$uid
    registry_gid=$gid
    docker exec -u 0 "$id" mkdir -p /var/lib/selfrun/artifacts/registry-auth
    docker cp "$registry_cert" "$id:/var/lib/selfrun/artifacts/registry-auth/cert.pem" >/dev/null
    docker cp "$registry_key" "$id:/var/lib/selfrun/artifacts/registry-auth/key.pem" >/dev/null
    docker exec -u 0 "$id" chown "$uid:$gid" \
      /var/lib/selfrun/artifacts/registry-auth/cert.pem \
      /var/lib/selfrun/artifacts/registry-auth/key.pem
    docker exec -u 0 "$id" chmod 0644 /var/lib/selfrun/artifacts/registry-auth/cert.pem
    docker exec -u 0 "$id" chmod 0600 /var/lib/selfrun/artifacts/registry-auth/key.pem
  elif [ "$uid:$gid" != "$registry_uid:$registry_gid" ]; then
    echo "API and worker runtime identities differ for shared registry signing keys" >&2; exit 34
  fi
  docker cp "$minio_ca" "$id:/etc/ssl/certs/vps-sim-minio.crt" >/dev/null
  docker cp "$acme_ca" "$id:/etc/ssl/certs/vps-sim-acme.crt" >/dev/null
  docker exec -u 0 "$id" sh -c \
    'cat /etc/ssl/certs/vps-sim-minio.crt /etc/ssl/certs/vps-sim-acme.crt >> /etc/ssl/certs/ca-certificates.crt'
  docker restart -t 30 "$id" >/dev/null
done
"""
    _target(state, "sh -c {} sh {} {} {} {}".format(
        shlex.quote(trust), shlex.quote(minio_ca_target), shlex.quote(acme_ca_target),
        shlex.quote(registry_cert_target), shlex.quote(registry_key_target)), timeout=300)

    # Startup runs the canary probe; this checks readiness without exposing any relay credentials.
    for _ in range(60):
        response = seed_deploy._https(state, "api." + seed_deploy.DOMAIN, "/api/instance")
        if response["exit"] == 0 and response["http"] == "200":
            return
        time.sleep(2)
    raise StepFailed("control plane did not recover after enabling the test relay")


def _install_runner_docker(state):
    state.runner.root(
        "set -e; export DEBIAN_FRONTEND=noninteractive; apt-get update -qq; "
        "apt-get install -y -qq --no-install-recommends docker.io docker-buildx ca-certificates; "
        "systemctl enable --now docker; usermod -aG docker simops",
        timeout=1200)
    check = state.runner.sh("docker version --format '{{.Server.Os}}/{{.Server.Arch}}' && docker buildx version",
                            timeout=60)
    if check.returncode:
        raise StepFailed("runner Docker daemon or Buildx is unavailable")
    return {"docker": check.output.splitlines()[0], "buildx": check.output.splitlines()[-1]}


def _wait_for_empty_relay_bucket(state, command):
    last_listing = ""
    for attempt in range(60):
        result = seed_deploy._target_root(state, command, timeout=300)
        if result.returncode:
            raise StepFailed("could not verify relay bucket cleanup")
        last_listing = result.output.strip()
        if not last_listing:
            return attempt * 2
        time.sleep(2)
    worker_diagnostics = _worker_relay_diagnostics(state)
    api_diagnostics = _api_error_diagnostics(state)
    listing_path = os.path.join(state.context.run_dir, "relay-bucket-listing.txt")
    with open(listing_path, "w", encoding="utf-8") as listing:
        listing.write(last_listing + "\n")
    os.chmod(listing_path, stat.S_IRUSR | stat.S_IWUSR)
    raise StepFailed(
        "relay objects remained in the MinIO bucket after cleanup polling; "
        "listing captured in the ignored run artifact; "
        "worker diagnostics: {}; API diagnostics: {}".format(
            " | ".join(worker_diagnostics) if worker_diagnostics else "none",
            " | ".join(api_diagnostics) if api_diagnostics else "none"))


def step_minio(state):
    """Run MinIO on the simulator target, reachable by both the runner CLI and API/worker."""
    root = _private_directory(os.path.join(state.context.run_dir, "relay-store"))
    ca_key = os.path.join(root, "ca.key")
    ca_path = os.path.join(root, "ca.crt")
    server_key = os.path.join(root, "private.key")
    server_csr = os.path.join(root, "server.csr")
    server_cert = os.path.join(root, "public.crt")
    registry_key = os.path.join(root, "registry-signing.key")
    registry_cert = os.path.join(root, "registry-signing.crt")
    extensions = os.path.join(root, "server.ext")
    ip = state.target["ipv4"]
    image = MINIO_IMAGES.get(state.guest.container_platform)
    if image is None:
        raise StepFailed("no digest-pinned MinIO image is available for this simulator architecture")

    _openssl(state, ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", ca_key,
                     "-out", ca_path, "-days", "2", "-subj", "/CN=Selfrun VPS simulator MinIO CA",
                     "-addext", "basicConstraints=critical,CA:TRUE",
                     "-addext", "keyUsage=critical,keyCertSign,cRLSign"], cwd=root)
    _openssl(state, ["req", "-new", "-newkey", "rsa:2048", "-nodes", "-keyout", server_key,
                     "-out", server_csr, "-subj", "/CN=" + ip], cwd=root)
    with open(extensions, "w", encoding="ascii") as handle:
        handle.write("subjectAltName=IP:{}\nextendedKeyUsage=serverAuth\nkeyUsage=digitalSignature,keyEncipherment\n".format(ip))
    os.chmod(extensions, stat.S_IRUSR | stat.S_IWUSR)
    _openssl(state, ["x509", "-req", "-in", server_csr, "-CA", ca_path, "-CAkey", ca_key,
                     "-CAcreateserial", "-out", server_cert, "-days", "2", "-sha256",
                     "-extfile", extensions], cwd=root)
    _openssl(state, ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", registry_key,
                     "-out", registry_cert, "-days", "2", "-subj", "/CN=Selfrun VPS simulator registry signing",
                     "-addext", "keyUsage=critical,digitalSignature"], cwd=root)
    os.chmod(ca_key, stat.S_IRUSR | stat.S_IWUSR)
    os.chmod(server_key, stat.S_IRUSR | stat.S_IWUSR)
    os.chmod(registry_key, stat.S_IRUSR | stat.S_IWUSR)

    access_key = "vpssim" + secrets.token_hex(8)
    secret_key = secrets.token_urlsafe(32)
    _start_minio(state, ca_path, server_cert, server_key, access_key, secret_key, image)
    _enable_relay(state, ca_path, access_key, secret_key, registry_cert, registry_key)
    state.facts["relay_store"] = {
        "access_key": access_key,
        "secret_key": secret_key,
        "ca_path": ca_path,
    }
    return {"store": "MinIO in the simulator target VM", "image": image,
            "image_id": state.facts.get("minio_image_id"),
            "registry_image_id": state.facts.get("registry_image_id"),
            "container_id": state.facts.get("minio_container_id"),
            "endpoint": "https://{}:9000".format(ip), "bucket": MINIO_BUCKET, "ready": True}


def step_relay_deploy(state):
    """Deploy through relay, then direct, comparing the resulting registry digests."""
    docker = _install_runner_docker(state)
    state.facts["app_build_mode"] = "local"
    state.facts["app_image_transport"] = "relay"
    try:
        relay_result = seed_deploy.step_deploy_app(state)
    except StepFailed as exc:
        diagnostics = _cli_build_diagnostics(state) + _api_error_diagnostics(state)
        raise StepFailed("{}; sanitized diagnostics: {}".format(
            exc, " | ".join(diagnostics) if diagnostics else "none"))
    relay_log = state.runner.sh("cat {}".format(shlex.quote(seed_deploy.APP_DEPLOY_LOG)), timeout=60)
    relay_text = relay_log.output
    relay_match = re.search(r"Image ready: (sha256:[0-9a-f]{64}) \(", relay_text)
    if relay_log.returncode or "using relay transport" not in relay_text or not relay_match:
        raise StepFailed("local deployment did not prove relay transport and report its image digest")

    creds = state.facts["relay_store"]
    list_command = (
        "docker run --rm --network host --entrypoint /bin/sh "
        "--env MINIO_ROOT_USER={access} --env MINIO_ROOT_PASSWORD={secret} {image} -c {script}"
    ).format(
        access=shlex.quote(creds["access_key"]), secret=shlex.quote(creds["secret_key"]),
        image=shlex.quote(MINIO_IMAGES[state.guest.container_platform]),
        script=shlex.quote(
            "mc --insecure alias set sim https://{ip}:9000 \"$MINIO_ROOT_USER\" "
            "\"$MINIO_ROOT_PASSWORD\" >/dev/null && mc --insecure ls --recursive sim/{bucket}"
        ).format(ip=state.target["ipv4"], bucket=MINIO_BUCKET))
    cleanup_wait = _wait_for_empty_relay_bucket(state, list_command)

    state.facts["app_image_transport"] = "direct"
    direct_result = seed_deploy.step_deploy_app(state)
    direct_log = state.runner.sh("cat {}".format(shlex.quote(seed_deploy.APP_DEPLOY_LOG)), timeout=60)
    direct_text = direct_log.output
    direct_match = re.search(r"Image ready: (sha256:[0-9a-f]{64}) \(", direct_text)
    if direct_log.returncode or "using direct transport" not in direct_text or not direct_match:
        raise StepFailed("local deployment did not prove direct transport and report its image digest")
    if direct_match.group(1) != relay_match.group(1):
        raise StepFailed("direct and relay builds produced different image digests "
                         "(relay {}, direct {})".format(relay_match.group(1), direct_match.group(1)))

    direct_cleanup_wait = _wait_for_empty_relay_bucket(state, list_command)
    return {
        "relay": {"deployment": relay_result.get("deploymentNumber"), "status": relay_result.get("status"),
                  "digest": relay_match.group(1), "objects_after_import": 0,
                  "cleanup_wait_seconds": cleanup_wait},
        "direct": {"deployment": direct_result.get("deploymentNumber"), "status": direct_result.get("status"),
                   "digest": direct_match.group(1)},
        "digest_match": True,
        "bucket_empty_after_cleanup": True,
        "direct_cleanup_wait_seconds": direct_cleanup_wait,
        "runner_docker": docker,
    }


STEPS = [
    *[step for step in seed_deploy.STEPS if step.name != "deploy-app"],
    Step("relay-minio", step_minio, ("worker-test-ca-trust", "owner-bootstrap")),
    Step("relay-and-direct-deploy", step_relay_deploy, ("relay-minio",)),
]


def build(**_options) -> Scenario:
    return Scenario(NAME, list(STEPS), description=__doc__.strip().splitlines()[0])


State = seed_deploy.SeedDeployState
