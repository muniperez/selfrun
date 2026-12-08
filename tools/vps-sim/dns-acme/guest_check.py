# SPDX-License-Identifier: MPL-2.0
"""In-guest probes for the Lima DNS/ACME live check (Ubuntu python3 + openssl only).

Uses normal TLS verification with explicitly supplied CA files; never disables it.
"""

import base64
import hashlib
import http.server
import json
import os
import socket
import ssl
import struct
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request


def dns_query(server, name, transport):
    labels = b"".join(bytes([len(part)]) + part.encode() for part in name.split("."))
    query = struct.pack("!6H", os.getpid() & 0xFFFF, 0x0100, 1, 0, 0, 0) + labels + b"\0" + struct.pack("!HH", 1, 1)
    if transport == "udp":
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
            sock.settimeout(3)
            sock.sendto(query, (server, 53))
            data = sock.recv(4096)
    else:
        with socket.create_connection((server, 53), timeout=3) as sock:
            sock.sendall(struct.pack("!H", len(query)) + query)
            size = struct.unpack("!H", sock.recv(2))[0]
            data = b""
            while len(data) < size:
                data += sock.recv(size - len(data))
    flags, _, answers = struct.unpack("!HHH", data[2:8])
    addresses = []
    if answers:
        addresses = [socket.inet_ntoa(data[-4:])]
    return {"rcode": flags & 0x000F, "authoritative": bool(flags & 0x0400), "addresses": addresses}


def resolve(name):
    try:
        return sorted({item[4][0] for item in socket.getaddrinfo(name, 443, socket.AF_INET, socket.SOCK_STREAM)})
    except socket.gaierror:
        return None


def connect(host, port):
    try:
        socket.create_connection((host, int(port)), timeout=3).close()
        return {"connected": True}
    except OSError as error:
        return {"connected": False, "error": type(error).__name__}


def b64(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def openssl(*args, data=None):
    return subprocess.run(["openssl", *args], input=data, capture_output=True, check=True).stdout


class Acme:
    """Minimal RFC 8555 HTTP-01 client (ES256 via the openssl CLI)."""

    def __init__(self, directory, cafile, work):
        self.context = ssl.create_default_context(cafile=cafile)
        self.work = work
        self.key = os.path.join(work, "account.key")
        openssl("ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", self.key)
        point = openssl("ec", "-in", self.key, "-pubout", "-outform", "DER")[-64:]
        self.jwk = {"crv": "P-256", "kty": "EC", "x": b64(point[:32]), "y": b64(point[32:])}
        self.thumbprint = b64(hashlib.sha256(json.dumps(self.jwk, sort_keys=True, separators=(",", ":")).encode()).digest())
        self.directory = self.request(directory)[1]
        self.kid = None

    def request(self, url, body=None, method=None):
        request = urllib.request.Request(url, data=body, method=method,
                                         headers={"Content-Type": "application/jose+json"} if body else {})
        try:
            with urllib.request.urlopen(request, context=self.context, timeout=15) as response:
                raw, headers = response.read(), response.headers
        except urllib.error.HTTPError as error:
            raise SystemExit("ACME {} failed: {} {}".format(url, error.code, error.read()[:300]))
        self.nonce = headers.get("Replay-Nonce") or getattr(self, "nonce", None)
        kind = headers.get("Content-Type", "")
        return headers, (json.loads(raw) if "json" in kind else raw)

    def sign(self, data):
        der = openssl("dgst", "-sha256", "-sign", self.key, data=data)
        # DER SEQUENCE { INTEGER r, INTEGER s } -> 32-byte r || s
        offset = 3 if der[1] & 0x80 == 0 else 4
        values = []
        for _ in range(2):
            length = der[offset]
            values.append(int.from_bytes(der[offset + 1:offset + 1 + length], "big").to_bytes(32, "big"))
            offset += length + 2
        return values[0] + values[1]

    def post(self, url, payload):
        if not getattr(self, "nonce", None):
            self.request(self.directory["newNonce"], method="HEAD")
        protected = {"alg": "ES256", "nonce": self.nonce, "url": url}
        protected.update({"kid": self.kid} if self.kid else {"jwk": self.jwk})
        encoded = [b64(json.dumps(protected).encode()), "" if payload is None else b64(json.dumps(payload).encode())]
        signature = self.sign(".".join(encoded).encode())
        body = json.dumps({"protected": encoded[0], "payload": encoded[1], "signature": b64(signature)}).encode()
        self.nonce = None
        return self.request(url, body)

    def poll(self, url, done):
        for _ in range(60):
            value = self.post(url, None)[1]
            if value.get("status") in done:
                return value
            if value.get("status") == "invalid":
                raise SystemExit("ACME object invalid: " + json.dumps(value)[:400])
            time.sleep(0.5)
        raise SystemExit("ACME polling timed out")

    def issue(self, name):
        headers, _ = self.post(self.directory["newAccount"], {"termsOfServiceAgreed": True})
        self.kid = headers["Location"]
        headers, order = self.post(self.directory["newOrder"], {"identifiers": [{"type": "dns", "value": name}]})
        order_url = headers["Location"]
        authz_url = order["authorizations"][0]
        challenge = [item for item in self.post(authz_url, None)[1]["challenges"] if item["type"] == "http-01"][0]
        answer = (challenge["token"] + "." + self.thumbprint).encode()
        path = "/.well-known/acme-challenge/" + challenge["token"]
        hits = []

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                ok = self.path == path
                hits.append(self.client_address[0])
                self.send_response(200 if ok else 404)
                self.send_header("Content-Length", str(len(answer) if ok else 0))
                self.end_headers()
                if ok:
                    self.wfile.write(answer)

            def log_message(self, *_):
                pass

        server = http.server.ThreadingHTTPServer(("0.0.0.0", 80), Handler)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            self.post(challenge["url"], {})
            self.poll(authz_url, ("valid",))
        finally:
            server.shutdown()
            server.server_close()
        key = os.path.join(self.work, "cert.key")
        csr = openssl("req", "-new", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes",
                      "-keyout", key, "-subj", "/CN=" + name, "-addext", "subjectAltName=DNS:" + name,
                      "-outform", "DER")
        self.post(order["finalize"], {"csr": b64(csr)})
        order = self.poll(order_url, ("valid",))
        chain = self.post(order["certificate"], None)[1]
        with open(os.path.join(self.work, "chain.pem"), "wb") as stream:
            stream.write(chain)
        return {"issued": True, "challenge_sources": sorted(set(hits)), "chain_certs": chain.count(b"BEGIN CERTIFICATE")}


def serve_tls(work, seconds):
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(os.path.join(work, "chain.pem"), os.path.join(work, "cert.key"))

    class Handler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            body = b"selfrun-vps-sim-tls-ok"
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *_):
            pass

    server = http.server.ThreadingHTTPServer(("0.0.0.0", 443), Handler)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    threading.Timer(float(seconds), server.shutdown).start()
    server.serve_forever()


def https_to(address, name, cafile):
    context = ssl.create_default_context(cafile=cafile)
    try:
        with socket.create_connection((address, 443), timeout=5) as raw:
            with context.wrap_socket(raw, server_hostname=name) as tls:
                tls.sendall("GET / HTTP/1.1\r\nHost: {}\r\nConnection: close\r\n\r\n".format(name).encode())
                data = b""
                while True:
                    chunk = tls.recv(4096)
                    if not chunk:
                        break
                    data += chunk
        return {"status": int(data.split(b" ", 2)[1]), "body": data.split(b"\r\n\r\n", 1)[-1].decode()}
    except Exception as error:
        return {"error": type(error).__name__, "verify": isinstance(error, ssl.SSLCertVerificationError)}


def directory(url, cafile):
    try:
        with urllib.request.urlopen(url, context=ssl.create_default_context(cafile=cafile), timeout=5) as response:
            return {"status": response.status, "keys": sorted(json.loads(response.read()))}
    except Exception as error:
        reason = getattr(error, "reason", error)
        return {"error": type(reason).__name__, "verify": isinstance(reason, ssl.SSLCertVerificationError)}


def main(command, *args):
    if command == "dns":
        result = dns_query(args[0], args[1], args[2])
    elif command == "resolve":
        result = {"addresses": resolve(args[0])}
    elif command == "connect":
        result = connect(args[0], args[1])
    elif command == "directory":
        result = directory(args[0], args[1])
    elif command == "issue":
        os.makedirs(args[3], mode=0o700, exist_ok=True)
        result = Acme(args[0], args[1], args[3]).issue(args[2])
    elif command == "serve-tls":
        serve_tls(args[0], args[1])
        return
    elif command == "https":
        result = https_to(args[0], args[1], args[2] if len(args) > 2 else None)
    else:
        raise SystemExit("unknown probe")
    print(json.dumps(result, sort_keys=True))


if __name__ == "__main__":
    main(*sys.argv[1:])
