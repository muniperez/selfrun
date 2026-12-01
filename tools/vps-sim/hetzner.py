#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Loopback-only Hetzner API subset backed by an independent VM driver."""

import argparse
import base64
import binascii
import hashlib
import hmac
import ipaddress
import json
import re
import signal
import socket
import sys
import threading
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Dict, Optional
from urllib.parse import parse_qsl, unquote, urlsplit

sys.dont_write_bytecode = True
import catalog
from driver import DriverError, FakeVmDriver, VmCreateRequest, VmDriver, VmInfo

TOKEN = "vps-sim-test-only"
MAX_BODY = 8 * 1024 * 1024
KEY_PATTERN = re.compile(r"[A-Za-z0-9][A-Za-z0-9._/-]{0,255}\Z")
VALUE_PATTERN = re.compile(r"[A-Za-z0-9._-]{0,63}\Z")


class ApiError(Exception):
    def __init__(self, status, code, message):
        super().__init__(code)
        self.status = status
        self.code = code
        self.message = message


def invalid():
    return ApiError(400, "invalid_input", "Malformed or invalid input.")


def unsupported():
    return ApiError(501, "unsupported_operation", "Operation is not supported by this simulator.")


def missing():
    return ApiError(404, "not_found", "Resource not found.")


def conflict():
    return ApiError(409, "uniqueness_error", "Resource conflicts with an existing resource.")


def locked():
    return ApiError(423, "locked", "The server has a running action.")


def driver_failed():
    return ApiError(503, "driver_error", "VM driver outcome unavailable; reconcile before retrying.")


def _object(value, required, allowed):
    if not isinstance(value, dict) or not set(required).issubset(value):
        raise invalid()
    if set(value) - set(allowed):
        raise unsupported()
    return value


def _name(value):
    if (not isinstance(value, str) or not value.strip() or len(value) > 255
            or any(ord(char) < 32 or ord(char) == 127 for char in value)):
        raise invalid()
    return value


def _labels(value):
    if not isinstance(value, dict) or len(value) > 100:
        raise invalid()
    for key, label in value.items():
        if (not isinstance(key, str) or not KEY_PATTERN.fullmatch(key)
                or not isinstance(label, str) or not VALUE_PATTERN.fullmatch(label)):
            raise invalid()
    return dict(value)


def _ssh_key(value):
    if (not isinstance(value, str) or len(value) > 16384
            or any(ord(char) < 32 and char != "\t" for char in value)):
        raise invalid()
    parts = value.split()
    supported = {
        "ssh-ed25519", "ssh-rsa", "ecdsa-sha2-nistp256",
        "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521",
    }
    if len(parts) < 2:
        raise invalid()
    if parts[0] not in supported:
        raise unsupported()
    try:
        wire = base64.b64decode(parts[1], validate=True)

        def read_field(position):
            if position + 4 > len(wire):
                raise ValueError()
            length = int.from_bytes(wire[position:position + 4], "big")
            position += 4
            if length > len(wire) - position:
                raise ValueError()
            return wire[position:position + length], position + length

        kind, offset = read_field(0)
        if kind != parts[0].encode("ascii"):
            raise ValueError()
        first, offset = read_field(offset)
        if parts[0] == "ssh-ed25519":
            valid = len(first) == 32
        else:
            second, offset = read_field(offset)
            if parts[0] == "ssh-rsa":
                valid = bool(first and second) and not (first[0] & 128 or second[0] & 128)
            else:
                curve = parts[0].removeprefix("ecdsa-sha2-")
                point_length = {"nistp256": 65, "nistp384": 97, "nistp521": 133}[curve]
                valid = first == curve.encode("ascii") and len(second) == point_length and second[0] == 4
        if not valid or offset != len(wire):
            raise ValueError()
    except (ValueError, UnicodeError, binascii.Error):
        raise invalid()
    fingerprint = hashlib.md5(wire, usedforsecurity=False).hexdigest()
    return wire, ":".join(fingerprint[index:index + 2] for index in range(0, 32, 2))


def _only_query(query, allowed):
    if set(query) - set(allowed):
        raise unsupported()


def _pagination(items, field_name, query):
    def number(key, default, maximum):
        text = query.get(key, str(default))
        if not re.fullmatch(r"[0-9]{1,9}", text):
            raise invalid()
        value = int(text)
        if not 1 <= value <= maximum:
            raise invalid()
        return value

    page = number("page", 1, 100000000)
    per_page = number("per_page", 25, 100)
    count = len(items)
    last = max(1, (count + per_page - 1) // per_page)
    start = (page - 1) * per_page
    return {
        field_name: items[start:start + per_page],
        "meta": {"pagination": {
            "page": page, "per_page": per_page,
            "previous_page": page - 1 if page > 1 else None,
            "next_page": page + 1 if page < last else None,
            "last_page": last, "total_entries": count,
        }},
    }


def _label_predicates(selector):
    if not selector or len(selector) > 4096:
        raise invalid()
    parts, start, depth = [], 0, 0
    for index, char in enumerate(selector):
        if char == "(":
            depth += 1
            if depth > 1:
                raise invalid()
        elif char == ")":
            depth -= 1
            if depth < 0:
                raise invalid()
        elif char == "," and depth == 0:
            parts.append(selector[start:index].strip())
            start = index + 1
    if depth:
        raise invalid()
    parts.append(selector[start:].strip())
    predicates = []
    for part in parts:
        group = re.fullmatch(r"([A-Za-z0-9][A-Za-z0-9._/-]*)\s+(in|notin)\s*\(([^()]*)\)", part)
        equality = re.fullmatch(r"([A-Za-z0-9][A-Za-z0-9._/-]*)\s*(==|!=|=)\s*([A-Za-z0-9._-]*)", part)
        existence = re.fullmatch(r"(!?)([A-Za-z0-9][A-Za-z0-9._/-]*)", part)
        if group:
            key, op, raw = group.groups()
            values = tuple(value.strip() for value in raw.split(","))
            if (not KEY_PATTERN.fullmatch(key)
                    or any(not value or not VALUE_PATTERN.fullmatch(value) for value in values)):
                raise invalid()
            predicates.append((key, op, values))
        elif equality:
            key, op, value = equality.groups()
            if not KEY_PATTERN.fullmatch(key) or not VALUE_PATTERN.fullmatch(value):
                raise invalid()
            predicates.append((key, op, (value,)))
        elif existence:
            negate, key = existence.groups()
            if not KEY_PATTERN.fullmatch(key):
                raise invalid()
            predicates.append((key, "absent" if negate else "exists", ()))
        else:
            raise invalid()
    return predicates


def _matches_labels(labels, predicates):
    for key, operation, values in predicates:
        present = key in labels
        if operation == "exists" and not present:
            return False
        if operation == "absent" and present:
            return False
        if operation in ("=", "==", "in") and (not present or labels[key] not in values):
            return False
        if operation in ("!=", "notin") and present and labels[key] in values:
            return False
    return True


def _filter(items, query, labels=False):
    if "name" in query:
        _name(query["name"])
        items = [item for item in items if item["name"] == query["name"]]
    if labels and "label_selector" in query:
        predicates = _label_predicates(query["label_selector"])
        items = [item for item in items if _matches_labels(item.get("labels", {}), predicates)]
    return items


def _resource_id(value):
    if not re.fullmatch(r"[1-9][0-9]{0,17}", value):
        raise invalid()
    return int(value)


@dataclass
class KeyRecord:
    id: int
    name: str
    public_key: str = field(repr=False)
    wire: bytes = field(repr=False)
    fingerprint: str
    labels: Dict[str, str]

    def response(self):
        return {"id": self.id, "name": self.name, "public_key": self.public_key,
                "fingerprint": self.fingerprint, "labels": dict(self.labels)}


@dataclass
class ServerRecord:
    id: int
    name: str
    location: dict
    server_type: dict
    image: dict
    labels: Dict[str, str]
    primary_ip_id: int
    # "creating" until the asynchronous driver create settles, then "ready";
    # "unresolved" when the create outcome is unknown and the VM must be reconciled.
    state: str = "ready"
    planned_ipv4: Optional[str] = None


def _start_thread(job):
    thread = threading.Thread(target=job, name="vps-sim-create", daemon=False)
    thread.start()
    return thread


class HetznerSimulator:
    def __init__(self, driver: VmDriver, create_runner=None):
        self.driver = driver
        # Runs the driver create after POST /servers has answered. The default uses a thread like
        # real Hetzner's asynchronous create action; tests pass an inline runner for determinism.
        self.create_runner = create_runner or _start_thread
        self._pending = []
        self._lock = threading.RLock()
        self._keys: Dict[int, KeyRecord] = {}
        self._servers: Dict[int, ServerRecord] = {}
        self._primary_ips: Dict[int, int] = {}
        self._actions: Dict[int, dict] = {}
        self._next_key = 1
        self._next_server = 1
        self._next_ip = 1
        self._next_action = 1

    def _checked_info(self, server_id, info):
        if (not isinstance(info, VmInfo) or type(info.server_id) is not int
                or info.server_id != server_id):
            raise driver_failed()
        if info.status not in ("initializing", "running", "off"):
            raise driver_failed()
        if info.ipv4 is not None:
            try:
                if not isinstance(info.ipv4, str):
                    raise ValueError()
                address = ipaddress.IPv4Address(info.ipv4)
                if (address.is_unspecified or address.is_loopback or address.is_multicast
                        or address == ipaddress.IPv4Address("255.255.255.255")):
                    raise ValueError()
            except (ipaddress.AddressValueError, TypeError, ValueError):
                raise driver_failed()
        elif info.status == "running":
            raise driver_failed()
        return info

    def _inspect(self, record):
        try:
            info = self.driver.inspect(record.id)
        except Exception:
            raise driver_failed()
        return self._checked_info(record.id, info)

    def _observe(self, record):
        if record.state == "creating":
            return VmInfo(record.id, "initializing", record.planned_ipv4)
        if record.state == "unresolved":
            try:
                info = self._inspect(record)
            except ApiError:
                info = None
            return info if info is not None else VmInfo(record.id, "off", None)
        return self._inspect(record)

    def _server(self, record, info=None):
        info = info if info is not None else self._observe(record)
        return {
            "id": record.id, "name": record.name, "status": info.status,
            "labels": dict(record.labels), "location": dict(record.location),
            "datacenter": {"location": dict(record.location)},
            "server_type": dict(record.server_type), "image": dict(record.image),
            "public_net": {"ipv4": {"id": record.primary_ip_id, "ip": info.ipv4},
                           "ipv6": None},
        }

    def _primary_ip(self, record):
        info = self._observe(record)
        return {"id": record.primary_ip_id, "ip": info.ipv4, "type": "ipv4",
                "location": dict(record.location), "auto_delete": True,
                "assignee_type": "server", "assignee_id": record.id}

    def _action(self, command, server_id, status="success"):
        action = {"id": self._next_action, "command": command, "status": status,
                  "progress": 100 if status == "success" else 0,
                  "resources": [{"id": server_id, "type": "server"}], "error": None}
        self._actions[self._next_action] = action
        self._next_action += 1
        return action

    def list_keys(self, query):
        _only_query(query, {"name", "label_selector", "page", "per_page"})
        with self._lock:
            items = _filter([key.response() for key in self._keys.values()], query, labels=True)
            return _pagination(items, "ssh_keys", query)

    def create_key(self, payload):
        _object(payload, {"name", "public_key"}, {"name", "public_key", "labels"})
        name, labels = _name(payload["name"]), _labels(payload.get("labels", {}))
        wire, fingerprint = _ssh_key(payload["public_key"])
        with self._lock:
            if any(key.name == name or key.wire == wire for key in self._keys.values()):
                raise conflict()
            key = KeyRecord(self._next_key, name, payload["public_key"], wire, fingerprint, labels)
            self._keys[key.id] = key
            self._next_key += 1
            return {"ssh_key": key.response()}

    def get_key(self, key_id):
        with self._lock:
            key = self._keys.get(key_id)
            if key is None:
                raise missing()
            return {"ssh_key": key.response()}

    def delete_key(self, key_id):
        with self._lock:
            if self._keys.pop(key_id, None) is None:
                raise missing()

    def list_servers(self, query):
        _only_query(query, {"name", "label_selector", "page", "per_page"})
        with self._lock:
            records = list(self._servers.values())
            metadata = [{"id": record.id, "name": record.name, "labels": record.labels}
                        for record in records]
            selected = {item["id"] for item in _filter(metadata, query, labels=True)}
            servers = [self._server(record) for record in records if record.id in selected]
            return _pagination(servers, "servers", query)

    def create_server(self, payload):
        _object(payload, {"name", "location", "server_type", "image"},
                {"name", "location", "server_type", "image", "ssh_keys", "labels",
                 "public_net", "user_data", "start_after_create"})
        name = _name(payload["name"])
        labels = _labels(payload.get("labels", {}))
        if "user_data" in payload and not isinstance(payload["user_data"], str):
            raise invalid()
        user_data = payload.get("user_data")
        if type(payload.get("start_after_create", True)) is not bool:
            raise invalid()
        if not payload.get("start_after_create", True):
            raise unsupported()
        if "public_net" in payload:
            net = _object(payload["public_net"], set(), {"enable_ipv4", "enable_ipv6"})
            ipv4, ipv6 = net.get("enable_ipv4", True), net.get("enable_ipv6", False)
            if type(ipv4) is not bool or type(ipv6) is not bool:
                raise invalid()
            if not ipv4 or ipv6:
                raise unsupported()
        if not isinstance(payload["location"], str) or not isinstance(payload["server_type"], str):
            raise invalid()
        location = next((item for item in catalog.LOCATIONS if item["name"] == payload["location"]), None)
        size = next((item for item in catalog.SERVER_TYPES if item["name"] == payload["server_type"]), None)
        if location is None or size is None:
            raise invalid()
        if not any(dc["location"]["id"] == location["id"]
                   and size["id"] in dc["server_types"]["available"]
                   for dc in catalog.DATACENTERS):
            raise invalid()
        image_ref = payload["image"]
        if type(image_ref) not in (str, int):
            raise invalid()
        image = next((item for item in catalog.IMAGES
                      if (str(item["id"]) == str(image_ref) or item["name"] == image_ref)
                      and item["architecture"] == size["architecture"]), None)
        if image is None or size["disk"] < image["disk_size"]:
            raise invalid()
        key_ids = payload.get("ssh_keys", [])
        if (not isinstance(key_ids, list) or len(key_ids) > 100
                or any(type(key) is not int or key < 1 for key in key_ids)
                or len(set(key_ids)) != len(key_ids)):
            raise invalid()
        with self._lock:
            if any(record.name == name for record in self._servers.values()):
                raise conflict()
            if any(key_id not in self._keys for key_id in key_ids):
                raise missing()
            server_id, ip_id = self._next_server, self._next_ip
            self._next_server += 1
            self._next_ip += 1
            record = ServerRecord(server_id, name, location, size, image, labels, ip_id)
            self._servers[server_id] = record
            self._primary_ips[ip_id] = server_id
            record.state = "creating"
            planned = getattr(self.driver, "planned_ipv4", None)
            if planned is not None:
                try:
                    record.planned_ipv4 = self._checked_info(server_id, VmInfo(
                        server_id, "initializing", planned(server_id))).ipv4
                except Exception:
                    record.planned_ipv4 = None
            request = VmCreateRequest(
                server_id, name, size["name"], location["name"], image["name"],
                size["architecture"], size["cores"], size["memory"] * 1024, size["disk"],
                tuple(self._keys[key_id].public_key for key_id in key_ids), user_data)
            action = self._action("create_server", server_id, "running")
            response = {"server": self._server(record), "action": dict(action)}
            started = self.create_runner(lambda: self._complete_create(record, request, action))
            if isinstance(started, threading.Thread):
                self._pending = [thread for thread in self._pending if thread.is_alive()] + [started]
            return response

    def _complete_create(self, record, request, action):
        """Runs the driver create outside the API lock and settles the create action."""
        outcome = "unresolved"
        try:
            info = self._checked_info(record.id, self.driver.create(request))
            current = self._inspect(record)
            if (info.status != "off" and current.status != "off"
                    and record.planned_ipv4 in (None, current.ipv4)):
                outcome = "ready"
        except DriverError as error:
            if not error.outcome_unknown:
                outcome = "failed"
        except Exception:
            pass
        with self._lock:
            action["progress"] = 100
            if outcome == "ready":
                record.state = "ready"
                action["status"] = "success"
                return
            action["status"] = "error"
            action["error"] = {"code": "action_failed", "message": "The VM driver could not create the server."}
            if outcome == "failed":
                del self._servers[record.id]
                del self._primary_ips[record.primary_ip_id]
            else:
                record.state = "unresolved"

    def wait_for_creates(self, timeout=None):
        for thread in list(self._pending):
            thread.join(timeout)

    def get_server(self, server_id):
        with self._lock:
            record = self._servers.get(server_id)
            if record is None:
                raise missing()
            return {"server": self._server(record)}

    def delete_server(self, server_id):
        with self._lock:
            record = self._servers.get(server_id)
            if record is None:
                raise missing()
            if record.state == "creating":
                raise locked()
            try:
                self.driver.delete(server_id)
                if self.driver.inspect(server_id) is not None:
                    raise driver_failed()
            except Exception:
                raise driver_failed()
            del self._servers[server_id]
            del self._primary_ips[record.primary_ip_id]
            return {"action": self._action("delete_server", server_id)}

    def get_primary_ip(self, ip_id):
        with self._lock:
            server_id = self._primary_ips.get(ip_id)
            if server_id is None:
                raise missing()
            return {"primary_ip": self._primary_ip(self._servers[server_id])}

    def get_action(self, action_id):
        with self._lock:
            action = self._actions.get(action_id)
            if action is None:
                raise missing()
            return {"action": action}


def _catalog_list(field_name, query):
    allowed = {"name", "page", "per_page"}
    if field_name == "images":
        allowed |= {"type", "architecture"}
    _only_query(query, allowed)
    items = list(getattr(catalog, field_name.upper()))
    if field_name == "images":
        if query.get("type") != "system":
            raise unsupported()
        if "architecture" in query:
            if query["architecture"] not in ("x86", "arm"):
                raise invalid()
            items = [item for item in items if item["architecture"] == query["architecture"]]
    return _pagination(_filter(items, query), field_name, query)


def _unique_pairs(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError()
        result[key] = value
    return result


def _reject_json_constant(value):
    raise ValueError()


class Handler(BaseHTTPRequestHandler):
    server_version = "vps-sim"
    sys_version = ""

    def setup(self):
        super().setup()
        self.connection.settimeout(10)

    def log_message(self, format, *args):
        pass

    def _authorized(self):
        headers = self.headers.get_all("Authorization", [])
        return (len(headers) == 1
                and hmac.compare_digest(headers[0].encode("utf-8"), ("Bearer " + TOKEN).encode("ascii")))

    def _respond(self, status, value=None):
        body = b"" if value is None else json.dumps(value, separators=(",", ":"), ensure_ascii=True).encode("utf-8")
        self.send_response(status)
        if value is not None:
            self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        if status == 401:
            self.send_header("WWW-Authenticate", "Bearer")
        self.end_headers()
        if self.command != "HEAD" and body:
            self.wfile.write(body)

    def _error(self, error):
        self._respond(error.status, {"error": {"code": error.code, "message": error.message}})

    def send_error(self, code, message=None, explain=None):
        if code == 501 and hasattr(self, "headers"):
            error = unsupported() if self._authorized() else ApiError(401, "unauthorized", "Synthetic bearer required.")
        else:
            error = invalid()
        self.close_connection = True
        self._error(error)

    def _body(self):
        if self.headers.get_content_type() != "application/json":
            raise invalid()
        transfers = self.headers.get_all("Transfer-Encoding", [])
        lengths = self.headers.get_all("Content-Length", [])
        if transfers:
            if lengths:
                raise invalid()
            if len(transfers) != 1 or transfers[0].strip().lower() != "chunked":
                raise unsupported()
            raw = self._chunked_body()
        else:
            if len(lengths) != 1 or not re.fullmatch(r"[0-9]{1,9}", lengths[0]):
                raise invalid()
            length = int(lengths[0])
            if length > MAX_BODY:
                raise ApiError(413, "input_too_large", "Request body exceeds the simulator limit.")
            raw = self.rfile.read(length)
            if len(raw) != length:
                raise invalid()
        if not raw:
            raise invalid()
        try:
            return json.loads(raw.decode("utf-8"), object_pairs_hook=_unique_pairs,
                              parse_constant=_reject_json_constant)
        except (ValueError, UnicodeError, RecursionError):
            raise invalid()

    def _chunked_body(self):
        body = bytearray()
        for _ in range(65536):
            line = self.rfile.readline(32)
            if not re.fullmatch(rb"[0-9a-fA-F]{1,8}\r\n", line):
                raise invalid()
            size = int(line[:-2], 16)
            if size > MAX_BODY - len(body):
                raise ApiError(413, "input_too_large", "Request body exceeds the simulator limit.")
            if size == 0:
                if self.rfile.readline(32) != b"\r\n":
                    raise unsupported()
                return bytes(body)
            data = self.rfile.read(size)
            if len(data) != size or self.rfile.read(2) != b"\r\n":
                raise invalid()
            body.extend(data)
        raise invalid()

    def _no_body(self):
        lengths = self.headers.get_all("Content-Length", [])
        if self.headers.get_all("Transfer-Encoding", []) or (lengths and lengths != ["0"]):
            raise invalid()

    def _dispatch(self):
        if not self._authorized():
            raise ApiError(401, "unauthorized", "Synthetic bearer required.")
        try:
            parsed = urlsplit(self.path)
            if parsed.scheme or parsed.netloc or parsed.fragment or not parsed.path.startswith("/"):
                raise invalid()
            path = unquote(parsed.path, errors="strict")
            if any(re.search(r"%(?![0-9A-Fa-f]{2})", component)
                   for component in (parsed.path, parsed.query)):
                raise invalid()
            pairs = (parse_qsl(parsed.query, keep_blank_values=True, strict_parsing=True,
                               encoding="utf-8", errors="strict", max_num_fields=16)
                     if parsed.query else [])
            query = _unique_pairs(pairs)
        except (ValueError, UnicodeError):
            raise invalid()
        parts = path.split("/")
        if len(parts) < 3 or parts[:2] != ["", "v1"]:
            raise unsupported()
        api = self.server.simulator
        method = self.command
        if method in ("GET", "DELETE"):
            self._no_body()

        if len(parts) == 3:
            resource = parts[2]
            if method == "GET" and resource in ("locations", "server_types", "datacenters", "images"):
                return 200, _catalog_list(resource, query)
            if method == "GET" and resource == "pricing":
                _only_query(query, set())
                return 200, {"pricing": catalog.PRICING}
            if resource == "ssh_keys":
                if method == "GET":
                    return 200, api.list_keys(query)
                if method == "POST":
                    _only_query(query, set())
                    return 201, api.create_key(self._body())
            if resource == "servers":
                if method == "GET":
                    return 200, api.list_servers(query)
                if method == "POST":
                    _only_query(query, set())
                    return 201, api.create_server(self._body())
        if len(parts) == 4:
            resource = parts[2]
            if resource in ("ssh_keys", "servers", "primary_ips", "actions"):
                _only_query(query, set())
                resource_id = _resource_id(parts[3])
                if resource == "ssh_keys":
                    if method == "GET":
                        return 200, api.get_key(resource_id)
                    if method == "DELETE":
                        api.delete_key(resource_id)
                        return 204, None
                if resource == "servers":
                    if method == "GET":
                        return 200, api.get_server(resource_id)
                    if method == "DELETE":
                        return 200, api.delete_server(resource_id)
                if resource == "primary_ips" and method == "GET":
                    return 200, api.get_primary_ip(resource_id)
                if resource == "actions" and method == "GET":
                    return 200, api.get_action(resource_id)
        if len(parts) == 5 and parts[2:4] == ["servers", "actions"] and method == "GET":
            _only_query(query, set())
            return 200, api.get_action(_resource_id(parts[4]))
        raise unsupported()

    def _handle(self):
        self.close_connection = True
        try:
            status, value = self._dispatch()
            self._respond(status, value)
        except ApiError as error:
            self._error(error)
        except (BrokenPipeError, ConnectionResetError, TimeoutError):
            pass
        except Exception:
            self._error(ApiError(500, "internal_error", "Simulator request failed."))

    do_GET = _handle
    do_POST = _handle
    do_DELETE = _handle
    do_PUT = _handle
    do_PATCH = _handle
    do_HEAD = _handle
    do_OPTIONS = _handle
    do_TRACE = _handle
    do_CONNECT = _handle


class LoopbackServer(ThreadingHTTPServer):
    daemon_threads = False

    def __init__(self, host: str, port: int, driver: VmDriver):
        if host not in ("127.0.0.1", "::1"):
            raise ValueError("Host must be the literal loopback address 127.0.0.1 or ::1.")
        if type(port) is not int or not 0 <= port <= 65535:
            raise ValueError("Port must be between 0 and 65535.")
        self.address_family = socket.AF_INET6 if host == "::1" else socket.AF_INET
        self.simulator = HetznerSimulator(driver)
        super().__init__((host, port), Handler)

    def handle_error(self, request, client_address):
        pass

    def server_close(self):
        super().server_close()
        self.simulator.wait_for_creates()


def main(argv=None):
    parser = argparse.ArgumentParser(description="Run the fake-driver, loopback-only Hetzner simulator.")
    parser.add_argument("--host", choices=("127.0.0.1", "::1"), default="127.0.0.1")
    parser.add_argument("--port", type=int, default=0, help="Local port, or 0 for an ephemeral port.")
    args = parser.parse_args(argv)
    if not 0 <= args.port <= 65535:
        parser.error("port must be between 0 and 65535")
    try:
        server = LoopbackServer(args.host, args.port, FakeVmDriver())
    except OSError:
        parser.exit(1, "Unable to bind the loopback listener.\n")

    def terminate(signum, frame):
        raise KeyboardInterrupt()

    previous = signal.signal(signal.SIGTERM, terminate)
    host = "[::1]" if args.host == "::1" else args.host
    try:
        print("http://{}:{}/v1/".format(host, server.server_address[1]), flush=True)
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
        signal.signal(signal.SIGTERM, previous)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
