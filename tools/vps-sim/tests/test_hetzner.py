# SPDX-License-Identifier: MPL-2.0
import base64
import contextlib
import hashlib
import http.client
import io
import json
import os
from concurrent.futures import ThreadPoolExecutor
from dataclasses import replace
from decimal import Decimal
from pathlib import Path
import select
import socket
import struct
import subprocess
import sys
import threading
import unittest
from urllib.parse import urlencode, urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from driver import DriverError, FakeVmDriver, VmCreateRequest, VmInfo
import hetzner
from hetzner import LoopbackServer, TOKEN


def public_key(number):
    kind = b"ssh-ed25519"
    key = hashlib.sha256(("synthetic-{}".format(number)).encode()).digest()
    wire = struct.pack(">I", len(kind)) + kind + struct.pack(">I", len(key)) + key
    return "ssh-ed25519 " + base64.b64encode(wire).decode() + " synthetic"


def create_payload(name, **changes):
    payload = {
        "name": name, "location": "fsn1", "server_type": "cx23",
        "image": 1001, "ssh_keys": [], "labels": {},
        "public_net": {"enable_ipv4": True, "enable_ipv6": False},
        "start_after_create": True,
    }
    payload.update(changes)
    return payload


class FakeDriverTests(unittest.TestCase):
    def test_create_inspect_delete_and_bootstrap_are_isolated(self):
        driver = FakeVmDriver()
        request = VmCreateRequest(
            1, "fake-1", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40,
            (public_key(1),), "synthetic-user-data\n\0",
        )
        self.assertFalse(request.ssh_public_keys[0] in repr(request), "Request repr exposed a public key.")
        self.assertFalse(request.user_data in repr(request), "Request repr exposed user data.")
        self.assertEqual(VmInfo(1, "running", "198.18.0.1"), driver.create(request))
        self.assertEqual(request, driver.inspect_request(1))
        second = VmCreateRequest(
            2, "fake-2", "cx23", "nbg1", "ubuntu-24.04", "x86", 2, 4096, 40, (), None,
        )
        self.assertEqual("198.18.0.2", driver.create(second).ipv4)
        with self.assertRaises(DriverError) as error:
            driver.create(request)
        self.assertFalse(error.exception.outcome_unknown)
        driver.delete(1)
        driver.delete(1)
        self.assertIsNone(driver.inspect(1))
        self.assertIsNone(driver.inspect_request(1))
        self.assertEqual(VmInfo(2, "running", "198.18.0.2"), driver.inspect(2))

    def test_invalid_requests_do_not_create_a_vm(self):
        driver = FakeVmDriver()
        invalid = VmCreateRequest(1, "fake", "cx23", "fsn1", "ubuntu-24.04", "x86",
                                  0, 4096, 40, (), None)
        with self.assertRaises(DriverError):
            driver.create(invalid)
        self.assertIsNone(driver.inspect(1))
        beyond_capacity = replace(invalid, server_id=131071, cpus=2)
        with self.assertRaises(DriverError) as error:
            driver.create(beyond_capacity)
        self.assertEqual("capacity", error.exception.code)
        self.assertFalse(error.exception.outcome_unknown)


class BindingTests(unittest.TestCase):
    def test_requires_literal_loopback_and_valid_port(self):
        for host in ("localhost", "0.0.0.0", "192.0.2.1", "::", "::ffff:127.0.0.1"):
            with self.subTest(host=host), self.assertRaises(ValueError):
                LoopbackServer(host, 0, FakeVmDriver())
        for port in (-1, 65536, True):
            with self.subTest(port=port), self.assertRaises(ValueError):
                LoopbackServer("127.0.0.1", port, FakeVmDriver())

    def test_ipv6_loopback_binding_when_available(self):
        if not socket.has_ipv6:
            self.skipTest("IPv6 is unavailable")
        try:
            server = LoopbackServer("::1", 0, FakeVmDriver())
        except OSError:
            self.skipTest("IPv6 loopback is unavailable")
        try:
            self.assertEqual("::1", server.server_address[0])
        finally:
            server.server_close()

    @unittest.skipUnless(os.name == "posix", "SIGTERM shutdown requires POSIX")
    def test_command_line_startup_readiness_and_shutdown(self):
        executable = Path(__file__).resolve().parents[1] / "hetzner.py"
        process = subprocess.Popen(
            [sys.executable, "-B", str(executable), "--host", "127.0.0.1", "--port", "0"],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
            env={"PATH": os.environ.get("PATH", "/usr/bin:/bin"), "PYTHONDONTWRITEBYTECODE": "1"},
        )
        try:
            ready, _, _ = select.select([process.stdout], [], [], 5)
            self.assertTrue(ready, "Simulator did not report readiness.")
            address = urlsplit(process.stdout.readline().strip())
            self.assertEqual(("http", "127.0.0.1", "/v1/"),
                             (address.scheme, address.hostname, address.path))
            connection = http.client.HTTPConnection("127.0.0.1", address.port, timeout=3)
            try:
                connection.request("GET", "/v1/servers", headers={"Authorization": "Bearer " + TOKEN})
                response = connection.getresponse()
                self.assertEqual(200, response.status)
                self.assertEqual([], json.loads(response.read())["servers"])
            finally:
                connection.close()
            process.terminate()
            remaining, errors = process.communicate(timeout=5)
            self.assertEqual(0, process.returncode)
            self.assertFalse(remaining or errors, "Simulator emitted unexpected output.")
            with self.assertRaises(OSError):
                socket.create_connection(("127.0.0.1", address.port), timeout=1)
        finally:
            if process.poll() is None:
                process.kill()
                process.communicate(timeout=5)


class HttpTestCase(unittest.TestCase):
    def setUp(self):
        self.driver = FakeVmDriver()
        self.server = LoopbackServer("127.0.0.1", 0, self.driver)
        self.port = self.server.server_address[1]
        self.thread = threading.Thread(target=self.server.serve_forever,
                                       kwargs={"poll_interval": 0.01}, daemon=True)
        self.thread.start()
        self.addCleanup(self.stop_server)

    def stop_server(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=3)
        self.assertFalse(self.thread.is_alive())

    def request(self, method, path, body=None, *, raw=None, token=TOKEN, headers=None):
        headers = dict(headers or {})
        if token is not None:
            headers["Authorization"] = "Bearer " + token
        if body is not None:
            raw = json.dumps(body, ensure_ascii=False).encode()
            headers.setdefault("Content-Type", "application/json")
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=3)
        try:
            connection.request(method, path, body=raw, headers=headers)
            response = connection.getresponse()
            data = response.read()
            return response.status, json.loads(data) if data else None
        finally:
            connection.close()

    def assert_error(self, method, path, status, code, **kwargs):
        actual_status, result = self.request(method, path, **kwargs)
        self.assertEqual(status, actual_status)
        self.assertEqual(code, result["error"]["code"])
        return result

    def list_all(self, path, field):
        results, page = [], 1
        while page is not None:
            separator = "&" if "?" in path else "?"
            status, body = self.request("GET", path + separator + urlencode({"per_page": 1, "page": page}))
            self.assertEqual(200, status)
            results.extend(body[field])
            meta = body["meta"]["pagination"]
            self.assertEqual(page, meta["page"])
            self.assertEqual(1, meta["per_page"])
            page = meta["next_page"]
        self.assertEqual(len(results), meta["total_entries"])
        return results

    def key(self, number, *, name=None, labels=None):
        status, body = self.request("POST", "/v1/ssh_keys", {
            "name": name or "key-{}".format(number),
            "public_key": public_key(number),
            "labels": labels or {},
        })
        self.assertEqual(201, status)
        return body["ssh_key"]

    def server_create(self, name, **changes):
        status, body = self.request("POST", "/v1/servers", create_payload(name, **changes))
        self.assertEqual(201, status)
        self.settle()
        return body

    def settle(self):
        self.server.simulator.wait_for_creates(5)

    def create_action(self, name, **changes):
        """Dispatches a create, waits for the driver, and returns the settled create action."""
        status, body = self.request("POST", "/v1/servers", create_payload(name, **changes))
        self.assertEqual(201, status)
        self.assertEqual(("initializing", "running"), (body["server"]["status"], body["action"]["status"]))
        self.settle()
        status, action = self.request("GET", "/v1/actions/{}".format(body["action"]["id"]))
        self.assertEqual(200, status)
        return body["server"]["id"], action["action"]


class HetznerHttpTests(HttpTestCase):
    def test_authentication_is_required_for_every_operation(self):
        for case, token in enumerate((None, "real-looking-provider-token", "", TOKEN + "-wrong")):
            with self.subTest(case=case):
                result = self.assert_error("GET", "/v1/servers", 401, "unauthorized", token=token)
                if token:
                    self.assertFalse(token in json.dumps(result), "Error response exposed a credential.")
        self.assert_error("POST", "/v1/servers", 401, "unauthorized",
                          body=create_payload("not-created"), token="not-the-synthetic-token")
        status, body = self.request("GET", "/v1/servers")
        self.assertEqual(200, status)
        self.assertEqual([], body["servers"])

        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=3)
        try:
            connection.putrequest("GET", "/v1/servers")
            connection.putheader("Authorization", "Bearer " + TOKEN)
            connection.putheader("Authorization", "Bearer " + TOKEN)
            connection.endheaders()
            response = connection.getresponse()
            self.assertEqual(401, response.status)
            response.read()
        finally:
            connection.close()

    def test_seed_catalog_requirements_for_both_availability_branches(self):
        locations = self.list_all("/v1/locations", "locations")
        types = self.list_all("/v1/server_types", "server_types")
        datacenters = self.list_all("/v1/datacenters", "datacenters")
        status, pricing = self.request("GET", "/v1/pricing")
        self.assertEqual(200, status)
        pricing = pricing["pricing"]
        self.assertEqual(3, len(pricing["currency"]))

        for size_name, arch in (("cx23", "x86"), ("cax11", "arm")):
            with self.subTest(size=size_name):
                size = next(item for item in types if item["name"] == size_name)
                location = next(item for item in locations if item["name"] == "fsn1")
                self.assertEqual(arch, size["architecture"])
                self.assertGreaterEqual(size["cores"], 2)
                self.assertGreaterEqual(size["memory"] * 1024, 2048)
                self.assertGreaterEqual(size["disk"], 20)
                if "locations" in size:
                    self.assertTrue(any(item["name"] == location["name"] and item["available"]
                                        for item in size["locations"]))
                else:
                    self.assertTrue(any(dc["location"]["id"] == location["id"]
                                        and size["id"] in dc["server_types"]["available"]
                                        for dc in datacenters))
                images = self.list_all("/v1/images?type=system&architecture=" + arch, "images")
                ubuntu = [image for image in images if image["os_flavor"] == "ubuntu"
                          and image["os_version"] == "24.04" and image["architecture"] == arch
                          and image["type"] == "system" and image["status"] == "available"
                          and image["deprecated"] is None]
                self.assertEqual(1, len(ubuntu))
                self.assertGreaterEqual(size["disk"], ubuntu[0]["disk_size"])
                server_prices = [item for item in pricing["server_types"] if item["id"] == size["id"]]
                self.assertEqual(1, len(server_prices))
                server_price = next(item for item in server_prices[0]["prices"] if item["location"] == "fsn1")
                ipv4_prices = [item for item in pricing["primary_ips"] if item["type"] == "ipv4"]
                self.assertEqual(1, len(ipv4_prices))
                ip_price = next(item for item in ipv4_prices[0]["prices"] if item["location"] == "fsn1")
                for price in (server_price, ip_price):
                    self.assertGreater(Decimal(price["price_monthly"]["net"]), 0)
                    self.assertGreater(Decimal(price["price_hourly"]["net"]), 0)
                self.assertGreater(server_price["included_traffic"], 0)
                self.assertGreater(Decimal(server_price["price_per_tb_traffic"]["net"]), 0)

        status, body = self.request("GET", "/v1/locations?name=nbg1")
        self.assertEqual(200, status)
        self.assertEqual(["nbg1"], [item["name"] for item in body["locations"]])

    def test_key_inventory_pagination_filters_and_duplicates(self):
        one = self.key(1, labels={"selfrun-seed": "op-one", "managed-by": "selfrun"})
        self.key(2, labels={"selfrun-seed": "op-two"})
        self.key(3, labels={"other": "value"})
        listed = self.list_all("/v1/ssh_keys", "ssh_keys")
        self.assertEqual([1, 2, 3], [key["id"] for key in listed])
        self.assertTrue(public_key(1) == listed[0]["public_key"], "Public key did not round-trip.")
        status, beyond = self.request("GET", "/v1/ssh_keys?per_page=1&page=4")
        self.assertEqual((200, [], 3, None), (status, beyond["ssh_keys"],
                         beyond["meta"]["pagination"]["previous_page"],
                         beyond["meta"]["pagination"]["next_page"]))
        query = urlencode({"name": "key-1", "label_selector": "selfrun-seed=op-one,managed-by"})
        status, body = self.request("GET", "/v1/ssh_keys?" + query)
        self.assertEqual(200, status)
        self.assertEqual([one["id"]], [item["id"] for item in body["ssh_keys"]])
        self.assertTrue(one["public_key"] == body["ssh_keys"][0]["public_key"],
                        "Filtered key did not round-trip.")
        status, body = self.request("GET", "/v1/ssh_keys/1")
        self.assertEqual((200, one["id"], one["labels"]),
                         (status, body["ssh_key"]["id"], body["ssh_key"]["labels"]))
        self.assertTrue(one["public_key"] == body["ssh_key"]["public_key"], "Fetched key did not round-trip.")
        self.assert_error("POST", "/v1/ssh_keys", 409, "uniqueness_error",
                          body={"name": "another-name", "public_key": public_key(1) + " other-comment"})
        self.assert_error("POST", "/v1/ssh_keys", 409, "uniqueness_error",
                          body={"name": "key-1", "public_key": public_key(4)})
        self.assertEqual((204, None), self.request("DELETE", "/v1/ssh_keys/1"))
        self.assert_error("GET", "/v1/ssh_keys/1", 404, "not_found")

    def test_seed_create_get_delete_preserves_ownership_and_driver_inputs(self):
        key = self.key(5, name="mc-seed-op-1", labels={"selfrun-seed": "op-1"})
        data = "#cloud-config\nsynthetic:\n  utf8: 雪\n  nul: \u0000"
        created = self.server_create("mc-seed-op-1", ssh_keys=[key["id"]],
                                     labels={"selfrun-seed": "op-1"}, user_data=data)
        self.assertEqual((1, "initializing", {"id": 1, "ip": "198.18.0.1", "blocked": False}),
                         (created["server"]["id"], created["server"]["status"], created["server"]["public_net"]["ipv4"]))
        self.assertEqual(("create_server", "running", 0), (created["action"]["command"],
                         created["action"]["status"], created["action"]["progress"]))
        server = self.request("GET", "/v1/servers/1")[1]["server"]
        self.assertEqual((1, "running"), (server["id"], server["status"]))
        self.assertEqual({"selfrun-seed": "op-1"}, server["labels"])
        self.assertEqual("fsn1", server["location"]["name"])
        self.assertEqual("cx23", server["server_type"]["name"])
        self.assertEqual(1001, server["image"]["id"])
        self.assertEqual({"id": 1, "ip": "198.18.0.1", "blocked": False}, server["public_net"]["ipv4"])
        self.assertFalse(data in json.dumps(created, ensure_ascii=False), "Server response exposed user data.")
        self.assertFalse(public_key(5) in json.dumps(created), "Server response exposed a public key.")
        request = self.driver.inspect_request(server["id"])
        self.assertEqual((2, 4096, 40, "x86"),
                         (request.cpus, request.memory_mib, request.disk_gib, request.architecture))
        self.assertTrue((public_key(5),) == request.ssh_public_keys, "Driver received different SSH keys.")
        self.assertTrue(data == request.user_data, "Driver received different user data.")

        status, fetched = self.request("GET", "/v1/servers/1")
        self.assertEqual((200, server), (status, fetched["server"]))
        status, primary = self.request("GET", "/v1/primary_ips/1")
        self.assertEqual(200, status)
        self.assertEqual((1, "198.18.0.1", True, "server", 1, "fsn1"),
                         (primary["primary_ip"]["id"], primary["primary_ip"]["ip"],
                          primary["primary_ip"]["auto_delete"], primary["primary_ip"]["assignee_type"],
                          primary["primary_ip"]["assignee_id"], primary["primary_ip"]["location"]["name"]))
        action = self.request("GET", "/v1/actions/1")[1]["action"]
        self.assertEqual(("create_server", "success", 100),
                         (action["command"], action["status"], action["progress"]))
        for path in ("/v1/actions/1", "/v1/servers/actions/1"):
            self.assertEqual((200, {"action": action}), self.request("GET", path))

        other = self.server_create("foreign", labels={"selfrun-seed": "op-2"})["server"]
        status, deleted = self.request("DELETE", "/v1/servers/1")
        self.assertEqual(200, status)
        self.assertEqual(("delete_server", "success"), (deleted["action"]["command"], deleted["action"]["status"]))
        self.assertEqual((200, deleted), self.request("GET", "/v1/actions/3"))
        self.assert_error("GET", "/v1/servers/1", 404, "not_found")
        self.assert_error("GET", "/v1/primary_ips/1", 404, "not_found")
        self.assertIsNone(self.driver.inspect_request(1))
        self.assertEqual(other["id"], self.driver.inspect(2).server_id)
        self.assertEqual((204, None), self.request("DELETE", "/v1/ssh_keys/1"))

    def test_server_name_label_selectors_and_filtered_pagination(self):
        self.server_create("owned-one", labels={"managed-by": "selfrun", "env": "prod", "owner": "one"})
        self.server_create("owned-two", labels={"managed-by": "selfrun", "env": "stage", "owner": "two"})
        self.server_create("foreign", labels={"managed-by": "external", "retired": "yes"})
        selector = "managed-by=selfrun,env in (prod,stage),!retired"
        query = urlencode({"label_selector": selector, "per_page": 1, "page": 1})
        status, first = self.request("GET", "/v1/servers?" + query)
        self.assertEqual(200, status)
        self.assertEqual(["owned-one"], [item["name"] for item in first["servers"]])
        self.assertEqual(2, first["meta"]["pagination"]["total_entries"])
        self.assertEqual(2, first["meta"]["pagination"]["next_page"])
        query = urlencode({"label_selector": selector, "per_page": 1, "page": 2})
        status, second = self.request("GET", "/v1/servers?" + query)
        self.assertEqual(200, status)
        self.assertEqual(["owned-two"], [item["name"] for item in second["servers"]])
        self.assertIsNone(second["meta"]["pagination"]["next_page"])
        for selector, names in (
            ("owner!=one", ["owned-two", "foreign"]),
            ("env notin (prod,stage)", ["foreign"]),
            ("managed-by==selfrun,owner=two", ["owned-two"]),
        ):
            status, body = self.request("GET", "/v1/servers?" + urlencode({"label_selector": selector}))
            self.assertEqual(200, status)
            self.assertEqual(names, [item["name"] for item in body["servers"]])
        query = urlencode({"name": "owned-one", "label_selector": "owner=two"})
        self.assertEqual([], self.request("GET", "/v1/servers?" + query)[1]["servers"])

    def test_worker_create_defaults_to_ipv4_and_accepts_slug_image(self):
        payload = create_payload("worker", image="ubuntu-24.04", user_data="")
        del payload["public_net"]
        del payload["ssh_keys"]
        created = self.request("POST", "/v1/servers", payload)
        self.assertEqual(201, created[0])
        self.assertIsNone(created[1]["server"]["public_net"]["ipv6"])
        self.assertTrue(self.driver.inspect_request(1).ssh_public_keys == (), "Unexpected SSH keys were passed.")
        self.assertTrue(self.driver.inspect_request(1).user_data == "", "Empty user data changed.")

    def test_chunked_json_and_invalid_transfer_framing(self):
        body = json.dumps({"name": "chunked-key", "public_key": public_key(88)}).encode()
        status, result = self.request("POST", "/v1/ssh_keys", raw=iter((body[:7], body[7:])),
                                      headers={"Content-Type": "application/json"})
        self.assertEqual(201, status)
        key_id = result["ssh_key"]["id"]
        body = json.dumps(create_payload("chunked-server", ssh_keys=[key_id])).encode()
        status, result = self.request("POST", "/v1/servers", raw=iter((body[:11], body[11:])),
                                      headers={"Content-Type": "application/json"})
        self.assertEqual((201, "chunked-server"), (status, result["server"]["name"]))

        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=3)
        try:
            connection.putrequest("POST", "/v1/ssh_keys")
            connection.putheader("Authorization", "Bearer " + TOKEN)
            connection.putheader("Content-Type", "application/json")
            connection.putheader("Transfer-Encoding", "chunked")
            connection.putheader("Content-Length", "2")
            connection.endheaders()
            connection.send(b"0\r\n\r\n")
            response = connection.getresponse()
            self.assertEqual(400, response.status)
            response.read()
        finally:
            connection.close()

        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=3)
        try:
            connection.putrequest("POST", "/v1/ssh_keys")
            connection.putheader("Authorization", "Bearer " + TOKEN)
            connection.putheader("Content-Type", "application/json")
            connection.putheader("Transfer-Encoding", "chunked")
            connection.endheaders()
            connection.send(b"800001\r\n")
            response = connection.getresponse()
            self.assertEqual(413, response.status)
            response.read()
        finally:
            connection.close()

        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=3)
        try:
            connection.putrequest("POST", "/v1/ssh_keys")
            connection.putheader("Authorization", "Bearer " + TOKEN)
            connection.putheader("Content-Type", "application/json")
            connection.putheader("Transfer-Encoding", "chunked")
            connection.endheaders()
            connection.send(b"not-a-size\r\n")
            response = connection.getresponse()
            self.assertEqual(400, response.status)
            response.read()
        finally:
            connection.close()

    def test_malformed_and_unsupported_requests_fail_without_mutation(self):
        invalid_bodies = (
            b"{", b'{"name":"a","name":"b"}', b'{"name":NaN}', b"[]",
        )
        for raw in invalid_bodies:
            self.assert_error("POST", "/v1/servers", 400, "invalid_input", raw=raw,
                              headers={"Content-Type": "application/json"})
        for payload in (
            create_payload("bad", ssh_keys=[True]),
            create_payload("bad", ssh_keys=[1, 1]),
            create_payload("bad", user_data=3),
            create_payload("bad", labels={"owner": 42}),
            create_payload("bad", image=1002),
            create_payload("bad", location="nbg1", server_type="cax11", image=1002),
        ):
            self.assert_error("POST", "/v1/servers", 400, "invalid_input", body=payload)
        self.assert_error("POST", "/v1/servers", 404, "not_found",
                          body=create_payload("bad", ssh_keys=[999]))
        for payload in (
            create_payload("bad", start_after_create=False),
            create_payload("bad", public_net={"enable_ipv4": True, "enable_ipv6": True}),
            create_payload("bad", volumes=[1]),
        ):
            self.assert_error("POST", "/v1/servers", 501, "unsupported_operation", body=payload)
        self.assert_error("POST", "/v1/servers", 404, "not_found",
                          body=create_payload("bad", public_net={"enable_ipv4": True, "ipv4": 9}))
        self.assert_error("POST", "/v1/ssh_keys", 400, "invalid_input",
                          body={"name": "bad", "public_key": "ssh-ed25519 not-base64"})
        self.assert_error("POST", "/v1/ssh_keys", 501, "unsupported_operation",
                          body={"name": "bad", "public_key": "ssh-unsupported AAAA"})
        self.assert_error("GET", "/v1/servers?page=0", 400, "invalid_input")
        self.assert_error("GET", "/v1/servers?per_page=101", 400, "invalid_input")
        self.assert_error("GET", "/v1/servers?page=1&page=2", 400, "invalid_input")
        self.assert_error("GET", "/v1/servers?name=%FF", 400, "invalid_input")
        self.assert_error("GET", "/v1/servers?name=%ZZ", 400, "invalid_input")
        self.assert_error("GET", "/v1/servers?label_selector=" + urlencode({"x": "x in (a,)"}).split("=", 1)[1],
                          400, "invalid_input")
        self.assert_error("GET", "/v1/servers?unknown_filter=ignored", 501, "unsupported_operation")
        self.assertEqual([], self.request("GET", "/v1/servers")[1]["servers"])

    def test_omitted_features_never_report_success(self):
        for method, path in (
            ("GET", "/v1/images?type=backup"),
            ("GET", "/v1/volumes"),
            ("POST", "/v1/volumes"),
            ("GET", "/v1/networks?name=n"),
            ("POST", "/v1/networks"),
            ("POST", "/v1/servers/1/actions/attach_to_network"),
            ("POST", "/v1/servers/1/actions/rebuild"),
            ("POST", "/v1/primary_ips"),
            ("POST", "/v1/primary_ips/1/actions/unassign"),
            ("GET", "/v1/unknown"),
        ):
            with self.subTest(method=method, path=path):
                self.assert_error(method, path, 501, "unsupported_operation")
        self.assert_error("GET", "/v1/actions/999", 404, "not_found")

    def test_driver_failure_is_sanitized_and_definite_create_failure_is_not_saved(self):
        class FailOnce(FakeVmDriver):
            def __init__(self):
                super().__init__()
                self.fail = True

            def create(self, request):
                if self.fail:
                    self.fail = False
                    raise DriverError(request.user_data + request.ssh_public_keys[0] + TOKEN)
                return super().create(request)

        driver = FailOnce()
        self.server.simulator.driver = driver
        data = "synthetic-secret-user-data"
        output, errors = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(errors):
            key = self.key(12)
            self.assert_error("GET", "/v1/servers", 401, "unauthorized", token="other-credential")
            server_id, result = self.create_action("retry-safe", ssh_keys=[key["id"]], user_data=data)
        self.assertEqual(("error", "action_failed"), (result["status"], result["error"]["code"]))
        self.assert_error("GET", "/v1/servers/{}".format(server_id), 404, "not_found")
        for sensitive in (data, public_key(12), TOKEN, "other-credential"):
            self.assertFalse(sensitive in json.dumps(result) + output.getvalue() + errors.getvalue(),
                             "Error or output exposed sensitive request material.")
        self.assertEqual([], self.request("GET", "/v1/servers")[1]["servers"])
        server = self.server_create("retry-safe", ssh_keys=[key["id"]], user_data=data)["server"]
        self.assertEqual(2, server["id"])

    def test_ambiguous_create_reserves_name_and_can_be_reconciled(self):
        class AmbiguousDriver(FakeVmDriver):
            def create(self, request):
                super().create(request)
                raise DriverError("unknown", outcome_unknown=True)

        driver = AmbiguousDriver()
        self.server.simulator.driver = driver
        payload = create_payload("uncertain", labels={"selfrun-seed": "op"})
        _, action = self.create_action("uncertain", labels={"selfrun-seed": "op"})
        self.assertEqual(("error", "action_failed"), (action["status"], action["error"]["code"]))
        status, found = self.request("GET", "/v1/servers?name=uncertain")
        self.assertEqual(200, status)
        self.assertEqual((1, {"selfrun-seed": "op"}),
                         (found["servers"][0]["id"], found["servers"][0]["labels"]))
        self.assert_error("POST", "/v1/servers", 409, "uniqueness_error", body=payload)
        self.assertEqual(200, self.request("DELETE", "/v1/servers/1")[0])
        self.assertIsNone(driver.inspect(1))

    def test_uninspectable_create_and_failed_delete_do_not_fabricate_absence(self):
        class UnknownDriver(FakeVmDriver):
            def create(self, request):
                raise RuntimeError("untrusted exception text")

        self.server.simulator.driver = UnknownDriver()
        payload = create_payload("unknown")
        _, action = self.create_action("unknown")
        self.assertEqual("error", action["status"])
        self.assertEqual("off", self.request("GET", "/v1/servers/1")[1]["server"]["status"])
        self.assert_error("POST", "/v1/servers", 409, "uniqueness_error", body=payload)
        self.assertEqual(200, self.request("DELETE", "/v1/servers/1")[0])

        class FailDelete(FakeVmDriver):
            def delete(self, server_id):
                raise DriverError("unavailable", outcome_unknown=True)

        driver = FailDelete()
        self.server.simulator.driver = driver
        self.server_create("survives-failed-delete")
        server = self.request("GET", "/v1/servers/2")[1]["server"]
        self.assert_error("DELETE", "/v1/servers/2", 503, "driver_error")
        self.assertEqual((200, server), (lambda result: (result[0], result[1]["server"]))(
            self.request("GET", "/v1/servers/2")))
        self.assertIsNotNone(driver.inspect(2))

    def test_ambiguous_delete_needs_confirmed_absence_before_removing_state(self):
        class DeleteThenFail(FakeVmDriver):
            def __init__(self):
                super().__init__()
                self.fail = True

            def delete(self, server_id):
                super().delete(server_id)
                if self.fail:
                    self.fail = False
                    raise DriverError("unknown", outcome_unknown=True)

        self.server.simulator.driver = DeleteThenFail()
        self.server_create("delete-unknown")
        self.assert_error("DELETE", "/v1/servers/1", 503, "driver_error")
        self.assert_error("GET", "/v1/servers/1", 503, "driver_error")
        self.assert_error("POST", "/v1/servers", 409, "uniqueness_error",
                          body=create_payload("delete-unknown"))
        self.assertEqual(200, self.request("DELETE", "/v1/servers/1")[0])
        self.assert_error("GET", "/v1/servers/1", 404, "not_found")

    def test_invalid_driver_results_fail_closed_but_keep_the_vm_reconcilable(self):
        for mode in ("identity", "loopback", "off"):
            class InvalidResult(FakeVmDriver):
                def create(self, request):
                    info = super().create(request)
                    if mode == "identity":
                        return VmInfo(True, info.status, info.ipv4)
                    if mode == "loopback":
                        return VmInfo(request.server_id, "running", "127.0.0.1")
                    return VmInfo(request.server_id, "off", None)

            with self.subTest(mode=mode):
                driver = InvalidResult()
                self.server.simulator.driver = driver
                _, action = self.create_action(mode, labels={"owner": mode})
                self.assertEqual("error", action["status"])
                status, found = self.request("GET", "/v1/servers?" + urlencode({"name": mode}))
                self.assertEqual(200, status)
                server_id = found["servers"][0]["id"]
                self.assertEqual({"owner": mode}, found["servers"][0]["labels"])
                self.assertEqual(200, self.request("DELETE", "/v1/servers/{}".format(server_id))[0])
                self.assertIsNone(driver.inspect(server_id))

    def test_create_requires_a_confirmed_inspectable_vm(self):
        class FabricatingDriver(FakeVmDriver):
            def create(self, request):
                return VmInfo(request.server_id, "running", "198.18.0.1")

        self.server.simulator.driver = FabricatingDriver()
        payload = create_payload("unconfirmed")
        _, action = self.create_action("unconfirmed")
        self.assertEqual("error", action["status"])
        self.assertEqual("off", self.request("GET", "/v1/servers/1")[1]["server"]["status"])
        self.assert_error("POST", "/v1/servers", 409, "uniqueness_error", body=payload)
        self.assertEqual(200, self.request("DELETE", "/v1/servers/1")[0])
        self.assert_error("GET", "/v1/servers/1", 404, "not_found")

    def test_concurrent_duplicate_creates_only_allocate_once(self):
        payload = create_payload("same-name")
        with ThreadPoolExecutor(max_workers=2) as pool:
            results = list(pool.map(lambda _: self.request("POST", "/v1/servers", payload), range(2)))
        self.assertEqual([201, 409], sorted(result[0] for result in results))
        self.assertEqual(1, len(self.request("GET", "/v1/servers")[1]["servers"]))
        self.assertIsNotNone(self.driver.inspect(1))
        self.assertIsNone(self.driver.inspect(2))

    def test_create_returns_before_the_driver_finishes_and_locks_delete(self):
        entered, release = threading.Event(), threading.Event()

        class SlowDriver(FakeVmDriver):
            def create(self, request):
                entered.set()
                if not release.wait(5):
                    raise DriverError("timeout", outcome_unknown=True)
                return super().create(request)

        self.server.simulator.driver = SlowDriver()
        status, body = self.request("POST", "/v1/servers", create_payload("slow-boot"))
        self.assertEqual((201, "initializing", "running"),
                         (status, body["server"]["status"], body["action"]["status"]))
        self.assertTrue(entered.wait(3))
        self.assertEqual(("initializing", "198.18.0.1"), (lambda server: (server["status"], server["public_net"]["ipv4"]["ip"]))(
            self.request("GET", "/v1/servers/1")[1]["server"]))
        self.assertEqual("198.18.0.1", self.request("GET", "/v1/primary_ips/1")[1]["primary_ip"]["ip"])
        self.server.simulator.driver.planned_ipv4 = lambda server_id: None
        status, unplanned = self.request("POST", "/v1/servers", create_payload("unplanned"))
        self.assertEqual((201, None), (status, unplanned["server"]["public_net"]["ipv4"]["ip"]))
        self.assertEqual("running", self.request("GET", "/v1/actions/1")[1]["action"]["status"])
        self.assert_error("DELETE", "/v1/servers/1", 423, "locked")
        self.assert_error("POST", "/v1/servers", 409, "uniqueness_error", body=create_payload("slow-boot"))
        release.set()
        self.settle()
        self.assertEqual(("success", 100), (lambda action: (action["status"], action["progress"]))(
            self.request("GET", "/v1/actions/1")[1]["action"]))
        server = self.request("GET", "/v1/servers/1")[1]["server"]
        self.assertEqual(("running", "198.18.0.1"), (server["status"], server["public_net"]["ipv4"]["ip"]))
        self.assertEqual(200, self.request("DELETE", "/v1/servers/1")[0])
        self.assertEqual("running", self.request("GET", "/v1/servers/2")[1]["server"]["status"])

    def test_server_close_waits_for_inflight_driver_call(self):
        entered, release, closed = threading.Event(), threading.Event(), threading.Event()

        class BlockingDriver(FakeVmDriver):
            def create(self, request):
                entered.set()
                if not release.wait(5):
                    raise DriverError("timeout", outcome_unknown=True)
                return super().create(request)

        self.server.simulator.driver = BlockingDriver()
        results, errors = [], []

        def create():
            try:
                results.append(self.request("POST", "/v1/servers", create_payload("in-flight")))
            except Exception:
                errors.append(True)

        def close():
            self.server.shutdown()
            self.server.server_close()
            closed.set()

        requester = threading.Thread(target=create)
        closer = threading.Thread(target=close)
        requester.start()
        try:
            self.assertTrue(entered.wait(3))
            closer.start()
            self.assertFalse(closed.wait(0.1), "Close abandoned an in-flight driver call.")
        finally:
            release.set()
            requester.join(timeout=5)
            if closer.ident is not None:
                closer.join(timeout=5)
        self.assertFalse(requester.is_alive())
        self.assertFalse(closer.is_alive())
        self.assertTrue(closed.is_set())
        self.assertFalse(errors)
        self.assertEqual(201, results[0][0])


class HetznerLifecycleAndFaultTests(HttpTestCase):
    """Sleep/wake API surface (#475) and the test-only fault control surface (#469)."""

    def test_observing_a_create_that_fails_concurrently_does_not_crash(self):
        jobs = []
        simulator = hetzner.HetznerSimulator(FakeVmDriver(), create_runner=jobs.append)
        created = simulator.create_server(create_payload("doomed"))
        record = simulator._servers[created["server"]["id"]]
        def fail(request):
            raise DriverError("create_failed")

        simulator.driver.create = fail
        jobs.pop()()  # The definitive failure removes the record and its Primary IP.
        # A reader that picked the record up before the failure observes it afterwards.
        self.assertEqual("initializing", simulator._observe(record).status)
        with self.assertRaises(hetzner.ApiError) as missing:
            simulator.get_server(record.id)
        self.assertEqual(404, missing.exception.status)
        self.assertEqual([], simulator.list_servers({})["servers"])

    def test_exported_state_omits_key_material_and_user_data_and_lists_unsettled_work(self):
        jobs = []
        simulator = hetzner.HetznerSimulator(FakeVmDriver(), create_runner=jobs.append)
        key = public_key(7)
        simulator.create_key({"name": "k", "public_key": key})
        simulator.create_server(dict(create_payload("pending"), ssh_keys=[1], user_data="#cloud-config\n# marker-547\n"))
        state = simulator.export_state()
        text = json.dumps(state)
        self.assertNotIn(key.split()[1], text)
        self.assertNotIn("marker-547", text)
        self.assertEqual(state["unsettled"]["creating"], [1])
        self.assertEqual(state["unsettled"]["running_actions"], [1])
        jobs.pop()()
        state = simulator.export_state()
        self.assertFalse(any(state["unsettled"].values()))
        self.assertEqual(([s["state"] for s in state["servers"]], state["actions"][0]["status"]), (["ready"], "success"))

    def test_a_slow_driver_inspect_does_not_block_other_endpoints(self):
        first, _ = self.create_action("slow")
        second, created = self.create_action("fast")
        stuck, release = threading.Event(), threading.Event()
        real_inspect = self.driver.inspect

        def inspect(server_id):
            if server_id == first:
                stuck.set()
                release.wait(10)
            return real_inspect(server_id)

        self.driver.inspect = inspect
        self.addCleanup(release.set)
        with ThreadPoolExecutor(1) as pool:
            slow = pool.submit(self.request, "GET", "/v1/servers/{}".format(first))
            self.assertTrue(stuck.wait(3))
            # Each request uses a 3 s client timeout; any of these would have hung behind the API lock.
            status, body = self.request("GET", "/v1/servers/{}".format(second))
            self.assertEqual((200, "running"), (status, body["server"]["status"]))
            self.assertEqual(200, self.request("GET", "/v1/actions/{}".format(created["id"]))[0])
            self.assertEqual(200, self.request("GET", "/v1/primary_ips/{}".format(body["server"]["public_net"]["ipv4"]["id"]))[0])
            self.assertEqual(200, self.request("GET", "/v1/ssh_keys")[0])
            self.assertFalse(slow.done())
            release.set()
            status, body = slow.result(5)
            self.assertEqual((200, "running"), (status, body["server"]["status"]))

    def raw_request(self, method, path, body=None):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=5)
        try:
            raw = None if body is None else json.dumps(body).encode()
            headers = {"Authorization": "Bearer " + TOKEN}
            if raw is not None:
                headers["Content-Type"] = "application/json"
            connection.request(method, path, body=raw, headers=headers)
            response = connection.getresponse()
            data = response.read()
            return response, json.loads(data) if data else None
        finally:
            connection.close()

    def action(self, path, body=None, settle=True):
        """POST an action; background actions answer `running`, then settle on the next read."""
        status, result = self.request("POST", path, body)
        self.assertEqual(201, status, result)
        if settle and result["action"]["status"] == "running":
            result["action"] = self.poll(result["action"]["id"])
        return result

    def poll(self, action_id):
        return self.request("GET", "/v1/actions/{}".format(action_id))[1]["action"]

    def faults(self, *rules):
        status, body = self.request("POST", "/__vps-sim/faults", {"faults": list(rules)})
        self.assertEqual(201, status, body)

    def test_power_actions_keep_the_primary_address(self):
        self.server_create("power")
        for command, status in (("shutdown", "off"), ("poweron", "running"), ("reboot", "running"),
                                ("poweroff", "off"), ("poweroff", "off"), ("poweron", "running")):
            with self.subTest(command=command):
                result = self.action("/v1/servers/1/actions/" + command)
                self.assertEqual((command, "success", 100), (result["action"]["command"],
                                 result["action"]["status"], result["action"]["progress"]))
                server = self.request("GET", "/v1/servers/1")[1]["server"]
                self.assertEqual((status, "198.18.0.1"), (server["status"], server["public_net"]["ipv4"]["ip"]))
        self.assert_error("POST", "/v1/servers/1/actions/shutdown", 400, "invalid_input", body={"x": 1})
        self.assert_error("POST", "/v1/servers/9/actions/poweron", 404, "not_found")

        class NoPower(FakeVmDriver):
            power = None

        self.server.simulator.driver = NoPower()
        self.server_create("no-power")
        self.assert_error("POST", "/v1/servers/2/actions/poweroff", 501, "unsupported_operation")

    def test_sleep_and_wake_retain_the_address_and_restore_from_snapshot(self):
        self.server_create("sleeper", labels={"selfrun-env": "e1"})
        ip_id = self.request("GET", "/v1/servers/1")[1]["server"]["public_net"]["ipv4"]["id"]
        self.action("/v1/servers/1/actions/shutdown")
        snapshot = self.action("/v1/servers/1/actions/create_image",
                               {"type": "snapshot", "description": "sleep", "labels": {"selfrun-env": "e1"}})
        image_id = snapshot["image"]["id"]
        self.assertEqual(("snapshot", "success"), (snapshot["image"]["type"], snapshot["action"]["status"]))
        image = self.request("GET", "/v1/images/{}".format(image_id))[1]["image"]
        self.assertEqual(("available", {"selfrun-env": "e1"}, 10.0, 40, {"id": 1, "name": "sleeper"}),
                         (image["status"], image["labels"], image["image_size"], image["disk_size"],
                          image["created_from"]))
        listed = self.list_all("/v1/images?type=snapshot", "images")
        self.assertEqual([image_id], [item["id"] for item in listed])
        self.assertEqual([image_id], [item["id"] for item in self.request(
            "GET", "/v1/images?type=snapshot&label_selector=selfrun-env%3De1")[1]["images"]])
        self.assertTrue(all(item["type"] == "system" for item in self.list_all("/v1/images?type=system", "images")))
        self.assert_error("DELETE", "/v1/images/1001", 403, "forbidden")

        status, primary = self.request("PUT", "/v1/primary_ips/{}".format(ip_id), {"auto_delete": False})
        self.assertEqual((200, False), (status, primary["primary_ip"]["auto_delete"]))
        self.assert_error("DELETE", "/v1/primary_ips/{}".format(ip_id), 501, "unsupported_operation")
        self.assertEqual(200, self.request("DELETE", "/v1/servers/1")[0])
        primary = self.request("GET", "/v1/primary_ips/{}".format(ip_id))[1]["primary_ip"]
        self.assertEqual(("198.18.0.1", "unassigned", None), (primary["ip"], primary["assignee_type"],
                                                               primary["assignee_id"]))

        self.assert_error("POST", "/v1/servers", 404, "not_found", body=create_payload(
            "bad-ip", public_net={"enable_ipv4": True, "enable_ipv6": False, "ipv4": 99}))
        self.assert_error("POST", "/v1/servers", 400, "invalid_input", body=create_payload(
            "wrong-arch", server_type="cax11", image=str(image_id)))
        woke = self.server_create("sleeper-restored", image=str(image_id), labels={"selfrun-restore-operation": "w1"},
                                  public_net={"enable_ipv4": True, "enable_ipv6": False, "ipv4": ip_id})
        self.assertEqual((image_id, "snapshot"), (woke["server"]["image"]["id"], woke["server"]["image"]["type"]))
        server = self.request("GET", "/v1/servers?label_selector=selfrun-restore-operation%3Dw1")[1]["servers"][0]
        self.assertEqual(("running", ip_id, "198.18.0.1"), (server["status"], server["public_net"]["ipv4"]["id"],
                                                             server["public_net"]["ipv4"]["ip"]))
        request = self.driver.inspect_request(server["id"])
        self.assertEqual((image_id, "198.18.0.1"), (request.snapshot_id, request.ipv4))
        self.assert_error("POST", "/v1/servers", 409, "conflict", body=create_payload(
            "double", public_net={"enable_ipv4": True, "enable_ipv6": False, "ipv4": ip_id}))
        assign = self.action("/v1/primary_ips/{}/actions/assign".format(ip_id),
                             {"assignee_id": server["id"], "assignee_type": "server"})
        self.assertEqual("success", self.poll(assign["action"]["id"])["status"])
        self.server_create("other")
        self.assert_error("POST", "/v1/primary_ips/{}/actions/assign".format(ip_id), 501,
                          "unsupported_operation", body={"assignee_id": 3, "assignee_type": "server"})

        self.assertEqual((204, None), self.request("DELETE", "/v1/images/{}".format(image_id)))
        self.assert_error("GET", "/v1/images/{}".format(image_id), 404, "not_found")
        self.assertEqual(200, self.request("DELETE", "/v1/servers/2")[0])
        self.assertEqual((204, None), self.request("DELETE", "/v1/primary_ips/{}".format(ip_id)))
        self.assert_error("GET", "/v1/primary_ips/{}".format(ip_id), 404, "not_found")

    def test_fault_control_requires_auth_and_validates_rules(self):
        self.assert_error("GET", "/__vps-sim/faults", 401, "unauthorized", token=None)
        for rule in ({"method": "GET", "path": "/v1/servers", "kind": "http", "status": 418},
                     {"method": "GET", "path": "/v1/servers", "kind": "action_error"},
                     {"method": "PATCH", "path": "/v1/servers", "kind": "delay", "seconds": 1},
                     {"method": "GET", "path": "/v1/servers", "kind": "delay", "seconds": 31},
                     {"method": "GET", "path": "/v1/servers", "kind": "http", "status": 500, "polls": 1}):
            with self.subTest(rule=rule):
                self.assert_error("POST", "/__vps-sim/faults", 400, "invalid_input", body={"faults": [rule]})
        self.assertEqual({"faults": [], "fired": []}, self.request("GET", "/__vps-sim/faults")[1])

    def test_http_faults_are_consumed_in_order(self):
        self.faults({"method": "GET", "path": "/v1/servers", "kind": "http", "status": 429, "times": 2},
                    {"method": "GET", "path": "/v1/servers/*", "kind": "http", "status": 503})
        for _ in range(2):
            response, body = self.raw_request("GET", "/v1/servers")
            self.assertEqual((429, "rate_limit_exceeded", "0"), (response.status, body["error"]["code"],
                             response.getheader("RateLimit-Remaining")))
            self.assertIsNotNone(response.getheader("RateLimit-Reset"))
        self.assertEqual(200, self.request("GET", "/v1/servers")[0])
        self.assert_error("GET", "/v1/servers/5", 503, "unavailable")
        self.assert_error("GET", "/v1/servers/5", 404, "not_found")
        fired = self.request("GET", "/__vps-sim/faults")[1]
        self.assertEqual(([], 3), (fired["faults"], len(fired["fired"])))
        self.faults({"method": "GET", "path": "/v1/servers", "kind": "delay", "seconds": 0.05})
        self.assertEqual(200, self.request("GET", "/v1/servers")[0])
        self.assertEqual((204, None), self.request("DELETE", "/__vps-sim/faults"))
        self.assertEqual({"faults": [], "fired": []}, self.request("GET", "/__vps-sim/faults")[1])

    def test_outcome_unknown_applies_the_mutation_then_fails(self):
        self.server_create("ambiguous-delete")
        self.faults({"method": "DELETE", "path": "/v1/servers/*", "kind": "outcome_unknown"})
        self.assert_error("DELETE", "/v1/servers/1", 504, "timeout")
        self.assert_error("GET", "/v1/servers/1", 404, "not_found")
        self.server_create("dropped")
        self.faults({"method": "POST", "path": "/v1/servers/*/actions/poweroff", "kind": "outcome_unknown",
                     "close": True})
        with self.assertRaises((http.client.HTTPException, ConnectionError)):
            self.request("POST", "/v1/servers/2/actions/poweroff")
        self.assertEqual("off", self.request("GET", "/v1/servers/2")[1]["server"]["status"])

    def test_slow_and_failed_actions(self):
        self.server_create("slow")
        self.action("/v1/servers/1/actions/poweroff")
        self.faults({"method": "POST", "path": "/v1/servers/*/actions/create_image", "kind": "action_running",
                     "polls": 2},
                    {"method": "POST", "path": "/v1/servers/*/actions/poweron", "kind": "action_error",
                     "code": "server_error"})
        created = self.action("/v1/servers/1/actions/create_image", {"type": "snapshot"}, settle=False)
        image_id = created["image"]["id"]
        self.assertEqual(("running", "creating"), (created["action"]["status"], created["image"]["status"]))
        self.assert_error("DELETE", "/v1/images/{}".format(image_id), 409, "conflict")
        self.assertEqual("running", self.poll(created["action"]["id"])["status"])
        self.assertEqual("creating", self.request("GET", "/v1/images/{}".format(image_id))[1]["image"]["status"])
        self.assertEqual("success", self.poll(created["action"]["id"])["status"])
        self.assertEqual("available", self.request("GET", "/v1/images/{}".format(image_id))[1]["image"]["status"])
        failed = self.action("/v1/servers/1/actions/poweron")["action"]
        self.assertEqual(("error", "server_error"), (failed["status"], failed["error"]["code"]))
        self.assertEqual("off", self.request("GET", "/v1/servers/1")[1]["server"]["status"])
        self.assertEqual("success", self.action("/v1/servers/1/actions/poweron")["action"]["status"])

    def test_actions_are_locked_while_create_runs(self):
        release = threading.Event()

        class Slow(FakeVmDriver):
            def create(self, request):
                release.wait(5)
                return super().create(request)

        self.server.simulator.driver = Slow()
        self.assertEqual(201, self.request("POST", "/v1/servers", create_payload("slow"))[0])
        self.assert_error("POST", "/v1/servers/1/actions/poweroff", 423, "locked")
        self.assertEqual("198.18.0.1", self.request("GET", "/v1/primary_ips/1")[1]["primary_ip"]["ip"])
        release.set()
        self.settle()
        self.assertEqual("success", self.action("/v1/servers/1/actions/poweroff")["action"]["status"])

    def test_power_and_snapshot_actions_run_in_the_background(self):
        self.server_create("background")
        started, release = threading.Event(), threading.Event()

        class SlowPower(FakeVmDriver):
            def power(self, server_id, operation):
                started.set()
                release.wait(5)
                return super().power(server_id, operation)

        driver = SlowPower()
        driver.__dict__.update(self.driver.__dict__)
        self.server.simulator.driver = driver
        self.server.simulator.create_runner = hetzner._start_thread
        status, result = self.request("POST", "/v1/servers/1/actions/shutdown")
        self.assertEqual((201, "running", 0), (status, result["action"]["status"], result["action"]["progress"]))
        self.assertTrue(started.wait(5))
        server = self.request("GET", "/v1/servers/1")[1]["server"]
        self.assertEqual(("stopping", "198.18.0.1"), (server["status"], server["public_net"]["ipv4"]["ip"]))
        self.assert_error("POST", "/v1/servers/1/actions/poweron", 423, "locked")
        self.assert_error("DELETE", "/v1/servers/1", 423, "locked")
        self.assertEqual("running", self.poll(result["action"]["id"])["status"])
        release.set()
        self.server.simulator.wait_for_creates(5)
        self.assertEqual("success", self.poll(result["action"]["id"])["status"])
        self.assertEqual("off", self.request("GET", "/v1/servers/1")[1]["server"]["status"])

        class FailingSnapshot(FakeVmDriver):
            def snapshot_create(self, server_id, snapshot_id):
                raise DriverError("requires_off")

        failing = FailingSnapshot()
        failing.__dict__.update(driver.__dict__)
        self.server.simulator.driver = failing
        created = self.action("/v1/servers/1/actions/create_image", {"type": "snapshot"})
        self.assertEqual(("error", "unsupported_operation"),
                         (created["action"]["status"], created["action"]["error"]["code"]))
        self.assert_error("GET", "/v1/images/{}".format(created["image"]["id"]), 404, "not_found")


if __name__ == "__main__":
    unittest.main()
