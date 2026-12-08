# SPDX-License-Identifier: MPL-2.0
"""Runner-side TCP relay: PRIVATE-IPV4:PORT -> 127.0.0.1:TARGET (the SSH reverse forward).

Runs as the unprivileged runner user on a disposable VM. Only peers inside the
listen address's /24 (the run's Lima user-v2 network) are accepted. The relay
adds no authentication of its own; the emulator behind it accepts only the
synthetic `vps-sim-test-only` bearer token.
"""

import ipaddress
import socket
import sys
import threading


def pipe(source, sink):
    try:
        while True:
            data = source.recv(65536)
            if not data:
                break
            sink.sendall(data)
    except OSError:
        pass
    finally:
        for sock in (source, sink):
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass


def serve(listen_ip, listen_port, target_port):
    network = ipaddress.ip_network(listen_ip + "/24", strict=False)
    server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    server.bind((listen_ip, listen_port))
    server.listen(64)
    print("ready", flush=True)
    while True:
        client, peer = server.accept()
        if ipaddress.ip_address(peer[0]) not in network:
            client.close()
            continue
        try:
            upstream = socket.create_connection(("127.0.0.1", target_port), timeout=10)
            upstream.settimeout(None)
        except OSError:
            client.close()
            continue
        for a, b in ((client, upstream), (upstream, client)):
            threading.Thread(target=pipe, args=(a, b), daemon=True).start()


if __name__ == "__main__":
    ip = str(ipaddress.IPv4Address(sys.argv[1]))
    if not ipaddress.IPv4Address(ip).is_private or ipaddress.IPv4Address(ip).is_loopback:
        raise SystemExit("relay: listen address must be a private non-loopback IPv4")
    serve(ip, int(sys.argv[2]), int(sys.argv[3]))
