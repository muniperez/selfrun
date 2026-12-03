# SPDX-License-Identifier: MPL-2.0
import importlib.util
from pathlib import Path
import struct
import unittest

HERE = Path(__file__).resolve().parent


def load(name):
    spec = importlib.util.spec_from_file_location(name, HERE / f"{name}.py")
    value = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(value)
    return value


dns = load("dns_server")
fixture = load("fixture")


def query(name, record_type=1, flags=0x0100):
    labels = b"".join(bytes([len(part)]) + part.encode() for part in name.split("."))
    return struct.pack("!6H", 0x1234, flags, 1, 0, 0, 0) + labels + b"\0" + struct.pack("!HH", record_type, 1)


class DnsTests(unittest.TestCase):
    records = {"console.vps-sim.example.com": "192.168.64.10"}

    def test_exact_a_answer_only(self):
        response = dns.answer(query("Console.VPS-sim.example.com"), self.records)
        transaction, flags, _, answers = struct.unpack("!4H", response[:8])
        self.assertEqual((0x1234, 0, 1), (transaction, flags & 0x000F, answers))
        self.assertTrue(flags & 0x0400)
        self.assertEqual(bytes([192, 168, 64, 10]), response[-4:])

    def test_aaaa_is_empty_and_unknown_names_are_nxdomain(self):
        aaaa = dns.answer(query("console.vps-sim.example.com", 28), self.records)
        self.assertEqual((0, 0), (struct.unpack("!H", aaaa[2:4])[0] & 0x000F, struct.unpack("!H", aaaa[6:8])[0]))
        missing = dns.answer(query("api.vps-sim.example.com"), self.records)
        self.assertEqual(3, struct.unpack("!H", missing[2:4])[0] & 0x000F)

    def test_names_outside_the_zone_are_refused_not_nxdomain(self):
        zone = "vps-sim.example.com"
        for name in ("deb.debian.org", "evilvps-sim.example.com"):
            flags = struct.unpack("!H", dns.answer(query(name), self.records, zone)[2:4])[0]
            self.assertEqual(5, flags & 0x000F, name)
            self.assertFalse(flags & 0x0400)
        missing = dns.answer(query("api.vps-sim.example.com"), self.records, zone)
        self.assertEqual(3, struct.unpack("!H", missing[2:4])[0] & 0x000F)
        found = dns.answer(query("console.vps-sim.example.com"), self.records, zone)
        self.assertEqual(bytes([192, 168, 64, 10]), found[-4:])

    def test_malformed_or_response_packets_are_ignored(self):
        for packet in (b"", query("console.vps-sim.example.com", flags=0x8000), query("x" * 64 + ".example.com")[:20]):
            self.assertEqual(b"", dns.answer(packet, self.records))


class RecordTests(unittest.TestCase):
    def test_records_are_exact_canonical_ipv4(self):
        self.assertEqual({"web.apps.vps-sim.example.com": "192.168.64.11"},
                         fixture.parse_records(["Web.Apps.vps-sim.example.com.=192.168.64.11"]))
        for value in (["console=192.168.64.10"], ["a.example.com=::1"], ["a.example.com=192.168.064.1"],
                      ["a.example.com=1.2.3.4", "a.example.com=1.2.3.5"], ["a_b.example.com=1.2.3.4"]):
            with self.subTest(value=value), self.assertRaises(fixture.FixtureError):
                fixture.parse_records(value)

    def test_teardown_requires_a_single_run_directory(self):
        self.assertEqual(1, fixture.main(["down", "--state", str(HERE)]))


if __name__ == "__main__":
    unittest.main()
