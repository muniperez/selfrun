# SPDX-License-Identifier: MPL-2.0
"""Authoritative test DNS: exact A answers from a read-only JSON file, NXDOMAIN otherwise.

With a zone, names outside it get a non-authoritative REFUSED so stub resolvers
that list this server next to a public one (Docker copies systemd-resolved's
upstream list) try the next server instead of stopping at NXDOMAIN."""

import ipaddress
import json
import os
import socketserver
import struct
import threading

A, IN = 1, 1


def answer(query, records, zone=None):
    if len(query) < 17:
        return b""
    transaction, flags, questions = struct.unpack("!3H", query[:6])
    if questions != 1 or flags & 0x8000 or flags & 0x7800:
        return b""
    cursor, labels = 12, []
    while cursor < len(query) and query[cursor]:
        length = query[cursor]
        if length > 63 or cursor + length + 1 > len(query):
            return b""
        try:
            labels.append(query[cursor + 1:cursor + 1 + length].decode("ascii").lower())
        except UnicodeDecodeError:
            return b""
        cursor += length + 1
    cursor += 1
    if cursor + 4 > len(query):
        return b""
    record_type, record_class = struct.unpack("!HH", query[cursor:cursor + 4])
    name = ".".join(labels)
    if zone is not None and name != zone and not name.endswith("." + zone):
        return struct.pack("!6H", transaction, 0x8000 | (flags & 0x0100) | 5, 1, 0, 0, 0) + query[12:cursor + 4]
    values = []
    if name in records and record_class == IN and record_type == A:
        values = [ipaddress.IPv4Address(records[name]).packed]
    # Authoritative answer without recursion: no other resolver is consulted.
    header = struct.pack("!6H", transaction, 0x8400 | (flags & 0x0100) | (0 if name in records else 3),
                         1, len(values), 0, 0)
    body = b"".join(b"\xc0\x0c" + struct.pack("!HHIH", A, IN, 5, 4) + value for value in values)
    return header + query[12:cursor + 4] + body


def serve(records, address="0.0.0.0", zone=None):
    class Udp(socketserver.BaseRequestHandler):
        def handle(self):
            data, sock = self.request
            response = answer(data, records, zone)
            if response:
                sock.sendto(response, self.client_address)

    class Tcp(socketserver.BaseRequestHandler):
        def handle(self):
            size = self.request.recv(2)
            if len(size) != 2:
                return
            remaining, data = struct.unpack("!H", size)[0], b""
            while len(data) < remaining:
                chunk = self.request.recv(remaining - len(data))
                if not chunk:
                    return
                data += chunk
            response = answer(data, records, zone)
            if response:
                self.request.sendall(struct.pack("!H", len(response)) + response)

    class UdpServer(socketserver.ThreadingUDPServer):
        daemon_threads = True

    class TcpServer(socketserver.ThreadingTCPServer):
        daemon_threads = allow_reuse_address = True

    udp, tcp = UdpServer((address, 53), Udp), TcpServer((address, 53), Tcp)
    threading.Thread(target=tcp.serve_forever, daemon=True).start()
    print("test DNS listening on UDP/TCP 53 for", len(records), "names", flush=True)
    udp.serve_forever()


if __name__ == "__main__":
    with open(os.environ.get("DNS_RECORDS_FILE", "/fixture/records.json")) as source:
        serve(json.load(source), os.environ.get("DNS_BIND_ADDRESS", "0.0.0.0"),
              os.environ.get("DNS_ZONE", "").lower().rstrip(".") or None)
