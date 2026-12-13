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
import time
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Dict, Optional
from urllib.parse import parse_qsl, unquote, urlsplit

sys.dont_write_bytecode = True
import catalog
from driver import DriverError, FakeVmDriver, SnapshotInfo, VmCreateRequest, VmDriver, VmInfo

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
    # Status reported while a power or snapshot action runs in the background.
    busy_status: Optional[str] = None


def _start_thread(job):
    thread = threading.Thread(target=job, name="vps-sim-action", daemon=False)
    thread.start()
    return thread


@dataclass
class PrimaryIpRecord:
    id: int
    ip: str
    location: dict
    created: str
    auto_delete: bool = True
    assignee_id: Optional[int] = None

    def response(self):
        return {"id": self.id, "name": "primary_ip-{}".format(self.id), "ip": self.ip or None, "type": "ipv4",
                "location": dict(self.location), "auto_delete": self.auto_delete,
                "assignee_type": "server" if self.assignee_id is not None else "unassigned",
                "assignee_id": self.assignee_id, "blocked": False, "created": self.created,
                "labels": {}, "protection": {"delete": False}}


@dataclass
class ImageRecord:
    id: int
    description: str
    labels: Dict[str, str]
    architecture: str
    disk_size: int
    source: dict
    created_from: dict
    created: str
    status: str = "creating"
    image_size: Optional[float] = None

    def response(self):
        return {"id": self.id, "type": "snapshot", "status": self.status, "name": None,
                "description": self.description, "image_size": self.image_size,
                "disk_size": self.disk_size, "created": self.created,
                "created_from": dict(self.created_from), "bound_to": None,
                "os_flavor": self.source["os_flavor"], "os_version": self.source["os_version"],
                "architecture": self.architecture, "rapid_deploy": False,
                "protection": {"delete": False}, "deprecated": None, "deleted": None,
                "labels": dict(self.labels)}


FAULT_KINDS = ("http", "delay", "outcome_unknown", "action_running", "action_error")
ACTION_ROUTE = re.compile(r"/v1/servers/[^/]+/actions/[^/]+\Z")
HTTP_FAULTS = {429: "rate_limit_exceeded", 500: "service_error", 502: "service_error",
               503: "unavailable", 504: "timeout"}
POWER_COMMANDS = ("shutdown", "poweroff", "poweron", "reboot")
ACTION_ERROR_CODE = re.compile(r"[a-z][a-z0-9_]{0,63}\Z")
EPOCH = 1767225600  # 2026-01-01T00:00:00Z; timestamps are deterministic per process.


def _fault_rule(value):
    rule = _object(value, {"method", "path", "kind"},
                   {"method", "path", "kind", "times", "status", "seconds", "polls", "code", "close"})
    method, path, kind = rule["method"], rule["path"], rule["kind"]
    if (method not in ("GET", "POST", "PUT", "DELETE") or not isinstance(path, str)
            or not re.fullmatch(r"/v1(/[A-Za-z0-9_*]+){1,4}", path) or kind not in FAULT_KINDS):
        raise invalid()
    times = rule.get("times", 1)
    if type(times) is not int or not 1 <= times <= 1000:
        raise invalid()
    expected = {"http": {"status"}, "delay": {"seconds"}, "outcome_unknown": {"close"},
                "action_running": {"polls"}, "action_error": {"code"}}[kind]
    if not (set(rule) - {"method", "path", "kind", "times"}).issubset(expected):
        raise invalid()
    result = {"method": method, "path": path, "kind": kind, "times": times}
    if kind == "http":
        if type(rule.get("status")) is not int or rule["status"] not in HTTP_FAULTS:
            raise invalid()
        result["status"] = rule["status"]
    elif kind == "delay":
        seconds = rule.get("seconds")
        if type(seconds) not in (int, float) or not 0 < seconds <= 30:
            raise invalid()
        result["seconds"] = seconds
    elif kind == "outcome_unknown":
        if type(rule.get("close", False)) is not bool:
            raise invalid()
        result["close"] = rule.get("close", False)
    elif kind == "action_running":
        polls = rule.get("polls", 1)
        if type(polls) is not int or not 1 <= polls <= 100:
            raise invalid()
        result["polls"] = polls
    else:
        code = rule.get("code", "action_failed")
        if not isinstance(code, str) or not ACTION_ERROR_CODE.fullmatch(code):
            raise invalid()
        result["code"] = code
    if kind.startswith("action_") and (method != "POST" or not ACTION_ROUTE.match(path)):
        raise invalid()
    return result


def _path_matches(pattern, path):
    expected, actual = pattern.split("/"), path.split("/")
    return len(expected) == len(actual) and all(
        part == "*" or part == value for part, value in zip(expected, actual))


class HetznerSimulator:
    def __init__(self, driver: VmDriver, create_runner=None):
        self.driver = driver
        # Runs driver create, power and snapshot work after the request has answered. The default
        # uses a thread like real Hetzner's asynchronous actions; tests pass an inline runner.
        self.create_runner = create_runner or _start_thread
        self._create_threads = []
        self._lock = threading.RLock()
        self._keys: Dict[int, KeyRecord] = {}
        self._servers: Dict[int, ServerRecord] = {}
        self._primary_ips: Dict[int, PrimaryIpRecord] = {}
        self._images: Dict[int, ImageRecord] = {}
        self._actions: Dict[int, dict] = {}
        self._pending: Dict[int, list] = {}
        self._faults: list = []
        self._fired: list = []
        self._next_key = 1
        self._next_server = 1
        self._next_ip = 1
        self._next_image = 100001
        self._next_action = 1
        self._clock = 0

    def _now(self):
        self._clock += 1
        return time.strftime("%Y-%m-%dT%H:%M:%S+00:00", time.gmtime(EPOCH + self._clock))

    # Test-only fault control. Rules are matched in insertion order and consumed.
    def add_faults(self, payload):
        _object(payload, {"faults"}, {"faults"})
        if not isinstance(payload["faults"], list) or not 1 <= len(payload["faults"]) <= 100:
            raise invalid()
        rules = [_fault_rule(rule) for rule in payload["faults"]]
        with self._lock:
            if len(self._faults) + len(rules) > 100:
                raise invalid()
            self._faults.extend(rules)
            return self.list_faults()

    def list_faults(self):
        with self._lock:
            return {"faults": [dict(rule) for rule in self._faults],
                    "fired": [dict(item) for item in self._fired]}

    def clear_faults(self):
        with self._lock:
            self._faults.clear()
            self._fired.clear()

    def take_fault(self, method, path):
        with self._lock:
            for rule in self._faults:
                if rule["method"] == method and _path_matches(rule["path"], path):
                    if rule["kind"].startswith("action_") and not ACTION_ROUTE.match(path):
                        continue
                    rule["times"] -= 1
                    if rule["times"] == 0:
                        self._faults.remove(rule)
                    if len(self._fired) < 1000:
                        self._fired.append({"method": method, "path": path, "kind": rule["kind"]})
                    return dict(rule)
            return None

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
        info = self._checked_info(record.id, info)
        with self._lock:
            primary = self._primary_ips.get(record.primary_ip_id)
            if info.ipv4 is not None and primary is not None:
                if not primary.ip and primary.assignee_id == record.id:
                    primary.ip = info.ipv4  # Resolves an outcome-unknown create.
                elif info.ipv4 != primary.ip:
                    raise driver_failed()
        return info

    def _observe(self, record):
        if record.state == "creating":
            # A failed create removes the record and its Primary IP; read both under the lock.
            with self._lock:
                primary = self._primary_ips.get(record.primary_ip_id)
                return VmInfo(record.id, "initializing", primary.ip or None if primary is not None else None)
        if record.state == "unresolved":
            try:
                info = self._inspect(record)
            except ApiError:
                info = None
            return info if info is not None else VmInfo(record.id, "off", None)
        return self._inspect(record)

    def _server(self, record, info=None):
        status = record.busy_status
        if status is None:
            info = info if info is not None else self._observe(record)
            status = info.status
        primary = self._primary_ips[record.primary_ip_id]
        return {
            "id": record.id, "name": record.name, "status": status,
            "labels": dict(record.labels), "location": dict(record.location),
            "datacenter": {"location": dict(record.location)},
            "server_type": dict(record.server_type), "image": dict(record.image),
            "public_net": {"ipv4": {"id": primary.id, "ip": primary.ip or None, "blocked": False},
                           "ipv6": None, "floating_ips": [], "firewalls": []},
            "private_net": [], "volumes": [],
        }

    def _action(self, command, resources, *, fault=None, run=None, record=None, busy_status=None):
        """Create an action; `run` performs the mutation now or when a slow action completes.

        With `record`, an unfaulted `run` executes in the background like a real provider
        action: the server answers `busy_status` and other actions are locked until it settles."""
        action_id = self._next_action
        self._next_action += 1
        action = {"id": action_id, "command": command, "status": "success", "progress": 100,
                  "started": self._now(), "finished": None, "resources": resources, "error": None}
        kind = fault["kind"] if fault else None
        self._actions[action_id] = action
        if kind == "action_error":
            self._finish(action, error=fault["code"])
        elif kind == "action_running":
            action.update(status="running", progress=0)
            self._pending[action_id] = [fault["polls"], run]
        elif record is not None and run is not None:
            action.update(status="running", progress=0)
            record.busy_status = busy_status
            response = dict(action)
            self._run_background(record, action, run)
            return response
        else:
            try:
                if run is not None:
                    run()
            except ApiError:
                del self._actions[action_id]
                raise
            self._finish(action)
        return dict(action)

    def _run_background(self, record, action, run):
        def job():
            error = None
            try:
                run()
            except ApiError as exc:
                error = exc.code
            except Exception:
                error = "action_failed"
            with self._lock:
                record.busy_status = None
                self._finish(action, error=error)

        started = self.create_runner(job)
        if isinstance(started, threading.Thread):
            self._create_threads = [thread for thread in self._create_threads
                                    if thread.is_alive()] + [started]

    def _finish(self, action, error=None):
        action["finished"] = self._now()
        action["progress"] = 100
        if error is None:
            action["status"] = "success"
        else:
            action["status"] = "error"
            action["error"] = {"code": error, "message": "Simulated action failure."}

    def _advance(self, action_id):
        pending = self._pending.get(action_id)
        if pending is None:
            return
        pending[0] -= 1
        if pending[0] > 0:
            return
        del self._pending[action_id]
        action = self._actions[action_id]
        try:
            if pending[1] is not None:
                pending[1]()
            self._finish(action)
        except ApiError as error:
            self._finish(action, error=error.code)

    def _require_capability(self, name):
        method = getattr(self.driver, name, None)
        if not callable(method):
            raise unsupported()
        return method

    def _call_driver(self, function, *args):
        try:
            return function(*args)
        except DriverError as error:
            if error.outcome_unknown:
                raise driver_failed()
            if error.code in ("unsupported", "requires_off", "address_unavailable", "snapshot_unavailable"):
                raise unsupported()
            raise ApiError(422, "action_failed", "The VM driver rejected the operation.")
        except ApiError:
            raise
        except Exception:
            raise driver_failed()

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
            matched = {item["id"] for item in _filter(metadata, query, labels=True)}
            selected = [record.id for record in records if record.id in matched]
        return _pagination(self._server_views(selected), "servers", query)

    def _server_views(self, server_ids):
        """Server responses without holding the API lock across driver inspection.

        A VM boot can hold the driver for minutes; only bookkeeping takes the lock, so
        unrelated reads and actions stay responsive."""
        infos = {}
        for _ in range(5):
            with self._lock:
                records = [self._servers[i] for i in server_ids if i in self._servers]
                needed = [record for record in records if record.busy_status is None
                          and record.state != "creating" and record.id not in infos]
                if not needed:
                    return [self._server(record, infos.get(record.id)) for record in records]
            for record in needed:
                infos[record.id] = self._observe(record)
        raise driver_failed()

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
        retained_id = None
        if "public_net" in payload:
            net = _object(payload["public_net"], set(), {"enable_ipv4", "enable_ipv6", "ipv4"})
            ipv4, ipv6 = net.get("enable_ipv4", True), net.get("enable_ipv6", False)
            if type(ipv4) is not bool or type(ipv6) is not bool:
                raise invalid()
            if not ipv4 or ipv6:
                raise unsupported()
            if net.get("ipv4") is not None:
                if type(net["ipv4"]) is not int or net["ipv4"] < 1:
                    raise invalid()
                retained_id = net["ipv4"]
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
        key_ids = payload.get("ssh_keys", [])
        if (not isinstance(key_ids, list) or len(key_ids) > 100
                or any(type(key) is not int or key < 1 for key in key_ids)
                or len(set(key_ids)) != len(key_ids)):
            raise invalid()
        with self._lock:
            snapshot = next((item for item in self._images.values()
                             if str(item.id) == str(image_ref)), None)
            if snapshot is not None:
                if snapshot.status != "available":
                    raise ApiError(409, "conflict", "Snapshot is not available.")
                if snapshot.architecture != size["architecture"] or size["disk"] < snapshot.disk_size:
                    raise invalid()
                image, system_name = snapshot.response(), snapshot.source["name"]
            else:
                image = next((item for item in catalog.IMAGES
                              if (str(item["id"]) == str(image_ref) or item["name"] == image_ref)
                              and item["architecture"] == size["architecture"]), None)
                if image is None or size["disk"] < image["disk_size"]:
                    raise invalid()
                system_name = image["name"]
            retained = None
            if retained_id is not None:
                retained = self._primary_ips.get(retained_id)
                if retained is None:
                    raise missing()
                if retained.assignee_id is not None:
                    raise ApiError(409, "conflict", "Primary IP is already assigned.")
                if retained.location["name"] != location["name"]:
                    raise invalid()
            if any(record.name == name for record in self._servers.values()):
                raise conflict()
            if any(key_id not in self._keys for key_id in key_ids):
                raise missing()
            server_id = self._next_server
            self._next_server += 1
            if retained is None:
                ip_id = self._next_ip
                self._next_ip += 1
            else:
                ip_id = retained.id
            record = ServerRecord(server_id, name, location, size, image, labels, ip_id)
            record.state = "creating"
            request = VmCreateRequest(
                server_id, name, size["name"], location["name"], system_name,
                size["architecture"], size["cores"], size["memory"] * 1024, size["disk"],
                tuple(self._keys[key_id].public_key for key_id in key_ids), user_data,
                snapshot_id=snapshot.id if snapshot is not None else None,
                ipv4=retained.ip if retained is not None else None)
            self._servers[server_id] = record
            if retained is not None:
                retained.assignee_id = server_id
            else:
                planned = getattr(self.driver, "planned_ipv4", None)
                address = ""
                if callable(planned):
                    try:
                        address = self._checked_info(server_id, VmInfo(
                            server_id, "initializing", planned(server_id))).ipv4 or ""
                    except Exception:
                        address = ""
                # Without a planned address the IP stays null until the driver reports it.
                self._primary_ips[ip_id] = PrimaryIpRecord(ip_id, address, dict(location), self._now(),
                                                            assignee_id=server_id)
            action = self._actions[self._action("create_server", [{"id": server_id, "type": "server"}])["id"]]
            action.update(status="running", progress=0, finished=None)
            response = {"server": self._server(record), "action": dict(action),
                        "next_actions": [], "root_password": None}
            started = self.create_runner(lambda: self._complete_create(record, request, action))
            if isinstance(started, threading.Thread):
                self._create_threads = [thread for thread in self._create_threads
                                        if thread.is_alive()] + [started]
            return response

    def _complete_create(self, record, request, action):
        """Runs the driver create outside the API lock and settles the create action."""
        outcome, code, info = "unresolved", "action_failed", None
        try:
            info = self._checked_info(record.id, self.driver.create(request))
        except DriverError as error:
            if not error.outcome_unknown:
                outcome = "failed"
                if error.code in ("unsupported", "snapshot_unavailable", "address_unavailable"):
                    code = "unsupported_operation"
        except Exception:
            pass
        observed = None
        if info is not None and info.status != "off" and info.ipv4 is not None:
            try:
                observed = self._inspect(record)  # outside the API lock; fills an empty Primary IP
            except ApiError:
                pass
        with self._lock:
            primary = self._primary_ips[record.primary_ip_id]
            if observed is not None and observed.status != "off" and info.ipv4 == primary.ip:
                outcome = "ready"
            if outcome == "ready":
                record.state = "ready"
                self._finish(action)
                return
            self._finish(action, error=code)
            action["error"]["message"] = "The VM driver could not create the server."
            if outcome == "failed":
                del self._servers[record.id]
                if request.ipv4 is not None:
                    primary.assignee_id = None
                else:
                    del self._primary_ips[primary.id]
            else:
                record.state = "unresolved"

    def export_state(self):
        """A JSON-safe snapshot of API state for durable run records.

        SSH public keys, key material and user data are omitted; keys are identified by
        fingerprint. `unsettled` lists work whose outcome is not final."""
        with self._lock:
            servers = sorted(self._servers.values(), key=lambda record: record.id)
            running = sorted(action_id for action_id, action in self._actions.items()
                             if action["status"] == "running")
            return {
                "counters": {"next_key": self._next_key, "next_server": self._next_server,
                             "next_ip": self._next_ip, "next_image": self._next_image,
                             "next_action": self._next_action, "clock": self._clock},
                "ssh_keys": [{"id": key.id, "name": key.name, "fingerprint": key.fingerprint,
                              "labels": dict(key.labels)} for key in sorted(self._keys.values(), key=lambda k: k.id)],
                "servers": [{"id": record.id, "name": record.name, "labels": dict(record.labels),
                             "location": record.location["name"], "server_type": record.server_type["name"],
                             "image": record.image.get("id"), "primary_ip_id": record.primary_ip_id,
                             "state": record.state, "busy_status": record.busy_status} for record in servers],
                "primary_ips": [primary.response() for _, primary in sorted(self._primary_ips.items())],
                "images": [image.response() for _, image in sorted(self._images.items())],
                "actions": [json.loads(json.dumps(action)) for _, action in sorted(self._actions.items())],
                "pending_actions": [{"id": action_id, "polls": pending[0]}
                                    for action_id, pending in sorted(self._pending.items())],
                "unsettled": {
                    "creating": [record.id for record in servers if record.state == "creating"],
                    "unresolved": [record.id for record in servers if record.state == "unresolved"],
                    "busy": [{"id": record.id, "status": record.busy_status}
                             for record in servers if record.busy_status is not None],
                    "running_actions": running,
                },
            }

    def wait_for_creates(self, timeout=None):
        """Join background create, power and snapshot actions."""
        for thread in list(self._create_threads):
            thread.join(timeout)

    def get_server(self, server_id):
        servers = self._server_views([server_id])
        if not servers:
            raise missing()
        return {"server": servers[0]}

    def delete_server(self, server_id):
        with self._lock:
            record = self._servers.get(server_id)
            if record is None:
                raise missing()
            if record.state == "creating" or record.busy_status is not None:
                raise locked()
            # The driver runs outside the API lock (it may wait for another VM's boot);
            # meanwhile the server reports `deleting` and other actions get 423.
            record.busy_status = "deleting"
        try:
            self.driver.delete(server_id)
            if self.driver.inspect(server_id) is not None:
                raise driver_failed()
        except Exception:
            with self._lock:
                record.busy_status = None
            raise driver_failed()
        release_ip = None
        with self._lock:
            del self._servers[server_id]
            primary = self._primary_ips.get(record.primary_ip_id)
            if primary is not None:
                primary.assignee_id = None
                if primary.auto_delete:
                    del self._primary_ips[primary.id]
                    release_ip = primary.ip
            action = self._action("delete_server", [{"id": server_id, "type": "server"}])
        release = getattr(self.driver, "release_ipv4", None)
        if callable(release) and release_ip:
            self._call_driver(release, release_ip)
        return {"action": action}

    def server_action(self, server_id, command, payload, fault=None):
        if command not in POWER_COMMANDS + ("create_image",):
            raise unsupported()
        if command in POWER_COMMANDS and payload not in (None, {}):
            raise invalid()
        with self._lock:
            record = self._servers.get(server_id)
            if record is None:
                raise missing()
            if record.state == "creating" or record.busy_status is not None:
                raise locked()
            resources = [{"id": server_id, "type": "server"}]
            if command == "create_image":
                return self._create_image(record, payload or {}, resources, fault)
            power = self._require_capability("power")
            expected = "off" if command in ("shutdown", "poweroff") else "running"

            def run():
                current = self._inspect(record)
                if command != "reboot" and current.status == expected:
                    return
                if current.status == "initializing":
                    raise ApiError(409, "conflict", "Server is still initializing.")
                info = self._checked_info(server_id, self._call_driver(power, server_id, command))
                if info.status != expected:
                    raise driver_failed()
                self._inspect(record)

            busy = "stopping" if expected == "off" else "starting"
            return {"action": self._action(command, resources, fault=fault, run=run, record=record,
                                           busy_status=busy)}

    def _create_image(self, record, payload, resources, fault):
        _object(payload, set(), {"type", "description", "labels"})
        if payload.get("type", "snapshot") != "snapshot":
            raise unsupported()
        description = payload.get("description", "")
        if not isinstance(description, str) or len(description) > 1024:
            raise invalid()
        labels = _labels(payload.get("labels") or {})
        create = self._require_capability("snapshot_create")
        architecture = record.server_type["architecture"]
        source = next((item for item in catalog.IMAGES if item["architecture"] == architecture
                       and item["name"] == record.image.get("name")), None) or next(
            item for item in catalog.IMAGES if item["architecture"] == architecture)
        image = ImageRecord(self._next_image, description, labels, architecture,
                            record.server_type["disk"], source,
                            {"id": record.id, "name": record.name}, self._now())
        self._next_image += 1

        def run():
            try:
                info = self._call_driver(create, record.id, image.id)
                if not isinstance(info, SnapshotInfo) or info.snapshot_id != image.id:
                    raise driver_failed()
            except ApiError:
                with self._lock:
                    self._images.pop(image.id, None)
                raise
            with self._lock:
                image.status, image.image_size = "available", round(float(info.size_gib), 2)

        if fault is None or fault["kind"] != "action_error":
            self._images[image.id] = image
        status = self._observe(record).status if fault is None else None
        try:
            action = self._action("create_image", resources, fault=fault, run=run, record=record,
                                  busy_status=status)
        except ApiError:
            self._images.pop(image.id, None)
            raise
        return {"image": image.response(), "action": action}

    def list_images(self, query):
        _only_query(query, {"name", "type", "architecture", "label_selector", "page", "per_page"})
        kind = query.get("type")
        if kind not in (None, "system", "snapshot"):
            raise unsupported()
        with self._lock:
            items = []
            if kind in (None, "system"):
                items.extend(dict(item) for item in catalog.IMAGES)
            if kind in (None, "snapshot"):
                items.extend(image.response() for image in self._images.values())
        if "architecture" in query:
            if query["architecture"] not in ("x86", "arm"):
                raise invalid()
            items = [item for item in items if item["architecture"] == query["architecture"]]
        return _pagination(_filter(items, query, labels=True), "images", query)

    def get_image(self, image_id):
        with self._lock:
            image = self._images.get(image_id)
            if image is not None:
                return {"image": image.response()}
        system = next((item for item in catalog.IMAGES if item["id"] == image_id), None)
        if system is None:
            raise missing()
        return {"image": dict(system)}

    def delete_image(self, image_id):
        with self._lock:
            image = self._images.get(image_id)
            if image is None:
                if any(item["id"] == image_id for item in catalog.IMAGES):
                    raise ApiError(403, "forbidden", "System images cannot be deleted.")
                raise missing()
            if image.status != "available":
                raise ApiError(409, "conflict", "Snapshot is still being created.")
            delete = self._require_capability("snapshot_delete")
            image.status = "unavailable"
        # The driver may wait behind another VM's boot; keep the API lock free meanwhile.
        try:
            self._call_driver(delete, image_id)
        except BaseException:
            with self._lock:
                image.status = "available"
            raise
        with self._lock:
            del self._images[image_id]

    def get_primary_ip(self, ip_id):
        with self._lock:
            primary = self._primary_ips.get(ip_id)
            if primary is None:
                raise missing()
            return {"primary_ip": primary.response()}

    def update_primary_ip(self, ip_id, payload):
        _object(payload, set(), {"auto_delete"})
        if "auto_delete" in payload and type(payload["auto_delete"]) is not bool:
            raise invalid()
        with self._lock:
            primary = self._primary_ips.get(ip_id)
            if primary is None:
                raise missing()
            if not primary.ip:
                raise driver_failed()
            if "auto_delete" in payload:
                primary.auto_delete = payload["auto_delete"]
            return {"primary_ip": primary.response()}

    def delete_primary_ip(self, ip_id):
        with self._lock:
            primary = self._primary_ips.get(ip_id)
            if primary is None:
                raise missing()
            if primary.assignee_id is not None:
                raise unsupported()
            release = getattr(self.driver, "release_ipv4", None)
            del self._primary_ips[ip_id]
        if callable(release) and primary.ip:
            try:
                self._call_driver(release, primary.ip)
            except BaseException:
                with self._lock:
                    self._primary_ips[ip_id] = primary
                raise

    def assign_primary_ip(self, ip_id, payload):
        _object(payload, {"assignee_id"}, {"assignee_id", "assignee_type"})
        if (type(payload["assignee_id"]) is not int or payload["assignee_id"] < 1
                or payload.get("assignee_type", "server") != "server"):
            raise invalid()
        with self._lock:
            primary = self._primary_ips.get(ip_id)
            if primary is None or payload["assignee_id"] not in self._servers:
                raise missing()
            if primary.assignee_id != payload["assignee_id"]:
                # Moving an address onto an existing VM is not supported by the drivers.
                raise unsupported()
            return {"action": self._action("assign_primary_ip", [{"id": ip_id, "type": "primary_ip"}])}

    def get_action(self, action_id):
        with self._lock:
            if action_id not in self._actions:
                raise missing()
            self._advance(action_id)
            return {"action": dict(self._actions[action_id])}


def _catalog_list(field_name, query):
    _only_query(query, {"name", "page", "per_page"})
    items = list(getattr(catalog, field_name.upper()))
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


CONTROL_FAULTS = "/__vps-sim/faults"


class InjectedFault(Exception):
    def __init__(self, error, headers):
        super().__init__(error.code)
        self.error = error
        self.headers = headers


class DropConnection(Exception):
    pass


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

    def _respond(self, status, value=None, headers=()):
        body = b"" if value is None else json.dumps(value, separators=(",", ":"), ensure_ascii=True).encode("utf-8")
        self.send_response(status)
        for name, header in headers:
            self.send_header(name, header)
        if value is not None:
            self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        if status == 401:
            self.send_header("WWW-Authenticate", "Bearer")
        self.end_headers()
        if self.command != "HEAD" and body:
            self.wfile.write(body)

    def _error(self, error, headers=()):
        self._respond(error.status, {"error": {"code": error.code, "message": error.message}}, headers)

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
        api = self.server.simulator
        method = self.command
        if path == CONTROL_FAULTS:
            _only_query(query, set())
            if method == "GET":
                self._no_body()
                return 200, api.list_faults()
            if method == "POST":
                return 201, api.add_faults(self._body())
            if method == "DELETE":
                self._no_body()
                api.clear_faults()
                return 204, None
            raise unsupported()
        if len(parts) < 3 or parts[:2] != ["", "v1"]:
            raise unsupported()
        if method in ("GET", "DELETE"):
            self._no_body()
        fault = api.take_fault(method, path)
        if fault is not None:
            if fault["kind"] == "http":
                status = fault["status"]
                headers = (("RateLimit-Limit", "3600"), ("RateLimit-Remaining", "0"),
                           ("RateLimit-Reset", str(EPOCH + 3600))) if status == 429 else ()
                raise InjectedFault(ApiError(status, HTTP_FAULTS[status], "Injected simulator fault."), headers)
            if fault["kind"] == "delay":
                time.sleep(fault["seconds"])
            elif fault["kind"] == "outcome_unknown":
                try:
                    self._route(api, method, parts, query, None)
                except ApiError:
                    pass
                if fault["close"]:
                    raise DropConnection()
                raise ApiError(504, "timeout", "Injected outcome-unknown fault; reconcile before retrying.")
            else:
                return self._route(api, method, parts, query, fault)
        return self._route(api, method, parts, query, None)

    def _route(self, api, method, parts, query, fault):
        if len(parts) == 3:
            resource = parts[2]
            if method == "GET" and resource in ("locations", "server_types", "datacenters"):
                return 200, _catalog_list(resource, query)
            if method == "GET" and resource == "images":
                return 200, api.list_images(query)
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
            if resource in ("ssh_keys", "servers", "primary_ips", "actions", "images"):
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
                if resource == "primary_ips":
                    if method == "GET":
                        return 200, api.get_primary_ip(resource_id)
                    if method == "PUT":
                        return 200, api.update_primary_ip(resource_id, self._body())
                    if method == "DELETE":
                        api.delete_primary_ip(resource_id)
                        return 204, None
                if resource == "images":
                    if method == "GET":
                        return 200, api.get_image(resource_id)
                    if method == "DELETE":
                        api.delete_image(resource_id)
                        return 204, None
                if resource == "actions" and method == "GET":
                    return 200, api.get_action(resource_id)
        if len(parts) == 5 and parts[2:4] == ["servers", "actions"] and method == "GET":
            _only_query(query, set())
            return 200, api.get_action(_resource_id(parts[4]))
        if len(parts) == 6 and parts[4] == "actions" and method == "POST":
            _only_query(query, set())
            resource_id = _resource_id(parts[3])
            if parts[2] == "servers":
                payload = self._body() if self._has_body() else None
                return 201, api.server_action(resource_id, parts[5], payload, fault)
            if parts[2] == "primary_ips" and parts[5] == "assign":
                return 201, api.assign_primary_ip(resource_id, self._body())
        raise unsupported()

    def _has_body(self):
        lengths = self.headers.get_all("Content-Length", [])
        return bool(self.headers.get_all("Transfer-Encoding", [])) or (bool(lengths) and lengths != ["0"])

    def _handle(self):
        self.close_connection = True
        try:
            status, value = self._dispatch()
            self._respond(status, value)
        except InjectedFault as fault:
            self._error(fault.error, fault.headers)
        except DropConnection:
            pass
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

    def __init__(self, host: str, port: int, driver: VmDriver, handler=Handler, create_runner=None):
        if host not in ("127.0.0.1", "::1"):
            raise ValueError("Host must be the literal loopback address 127.0.0.1 or ::1.")
        if type(port) is not int or not 0 <= port <= 65535:
            raise ValueError("Port must be between 0 and 65535.")
        self.address_family = socket.AF_INET6 if host == "::1" else socket.AF_INET
        self.simulator = HetznerSimulator(driver, create_runner)
        super().__init__((host, port), handler)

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
