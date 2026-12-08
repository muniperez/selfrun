# SPDX-License-Identifier: MPL-2.0
"""In-container probes for the DNS/ACME fixture. Uses only normal TLS verification."""

import http.server
import json
import socket
import ssl
import sys
import urllib.request


def https(url, cafile=None):
    # cafile=None uses the image's ordinary public roots; never disable verification.
    context = ssl.create_default_context(cafile=cafile)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=context))
    with opener.open(url, timeout=5) as response:
        return response.status, response.read(1024 * 1024)


def main(command, *args):
    if command == "fetch-root":
        status, body = https(args[0], args[1])
        if status != 200 or body.count(b"-----BEGIN CERTIFICATE-----") != 1 or b"PRIVATE KEY" in body:
            raise SystemExit("unexpected root response")
        sys.stdout.buffer.write(body)
    elif command == "https":
        try:
            status, body = https(args[0], args[1] if len(args) > 1 else None)
            print(json.dumps({"status": status, "body": body[:200].decode(errors="replace")}))
        except Exception as error:  # Report the failure class for the caller's assertion.
            reason = getattr(error, "reason", error)
            print(json.dumps({"error": type(reason).__name__, "verify": isinstance(reason, ssl.SSLCertVerificationError)}))
    elif command == "resolve":
        try:
            answers = sorted({item[4][0] for item in socket.getaddrinfo(args[0], 443, type=socket.SOCK_STREAM)})
        except socket.gaierror:
            answers = None
        print(json.dumps({"name": args[0], "addresses": answers}))
    elif command == "connect":
        try:
            socket.create_connection((args[0], int(args[1])), timeout=3).close()
            print(json.dumps({"connected": True}))
        except OSError as error:
            print(json.dumps({"connected": False, "error": type(error).__name__}))
    elif command == "backend":
        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                body = json.dumps({"syntheticFixture": True, "path": self.path}).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def log_message(self, *_):
                pass

        http.server.ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()
    else:
        raise SystemExit("unknown probe")


if __name__ == "__main__":
    main(*sys.argv[1:])
