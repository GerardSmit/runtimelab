#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Serves https on this computer for eng/pipelines/runtimelab/smoke-test-console-sockets, with certificates made for the run.

Usage: tls-server.py <directory>
Writes the trusted root certificate to <directory>/root.crt and the port of each server to <directory>/ports.txt, a line
"<name> <port>" each, and then answers requests until it is stopped. The servers:
  tls13, tls12  a good certificate for "localhost", with an intermediate certificate, and only that version of TLS
  ecdsa         a good certificate with a key for ECDSA
  name          a certificate for another host
  expired       a certificate that is no longer valid
  future        a certificate that is not valid yet
  unknown       a certificate of a root that the test does not trust
  forged        a certificate of a root with the name of the trusted one and another key
  usage         a certificate for clients only
"""

import pathlib
import ssl
import subprocess
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

directory = pathlib.Path(sys.argv[1]).resolve()
SERVER = "basicConstraints=critical,CA:FALSE\nextendedKeyUsage={usage}\nsubjectAltName={name}\n"
AUTHORITY = "basicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign\n"


def openssl(*arguments):
    result = subprocess.run(["openssl", *arguments], cwd=directory, capture_output=True, text=True)
    if result.returncode != 0:
        sys.exit(f"error: openssl {' '.join(arguments)}\n{result.stderr}")


def certificate(name, issuer, extensions, start="20200101000000Z", end="20490101000000Z", key="rsa:2048",
                subject=None):
    """Makes <name>.key and <name>.pem, which has the certificates up to the root."""
    options = ["-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256"] if key == "ec" else ["-newkey", key]
    openssl("req", "-new", *options, "-nodes", "-keyout", f"{name}.key", "-out", f"{name}.csr", "-subj", f"/CN=Test {subject or name}")
    (directory / f"{name}.cnf").write_text(
        "[ca]\ndefault_ca=x\n[x]\ndatabase=index.txt\nnew_certs_dir=.\nrand_serial=yes\ndefault_md=sha256\npolicy=p\n"
        f"unique_subject=no\nx509_extensions=e\n[p]\ncommonName=supplied\n[e]\n{extensions}")
    signer = ["-selfsign", "-keyfile", f"{name}.key"] if issuer is None else ["-keyfile", f"{issuer}.key", "-cert", f"{issuer}.crt"]
    openssl("ca", "-batch", "-notext", "-config", f"{name}.cnf", *signer, "-in", f"{name}.csr", "-out", f"{name}.crt",
            "-startdate", start, "-enddate", end)
    chain = (directory / f"{name}.crt").read_text()
    if issuer == "intermediate":
        chain += (directory / "intermediate.crt").read_text()
    (directory / f"{name}.pem").write_text(chain)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def do_GET(self):
        # A large answer has records of the largest size.
        self.answer(b"x" * 200000 if self.path == "/large" else b"hello " + self.connection.version().encode())

    def do_POST(self):
        self.answer(self.rfile.read(int(self.headers["Content-Length"]))[::-1])

    def answer(self, body):
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *arguments):
        pass


class Server(ThreadingHTTPServer):
    daemon_threads = True

    def handle_error(self, request, address):
        # A client that refuses the certificate ends the connection.
        pass

    def finish_request(self, request, address):
        # The handshake is on the thread of the request.
        request.settimeout(300)
        request.do_handshake()
        super().finish_request(request, address)


def serve(name, version=None):
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(directory / f"{name}.pem", directory / f"{name}.key")
    if version is not None:
        context.minimum_version = context.maximum_version = version
    server = Server(("127.0.0.1", 0), Handler)
    server.socket = context.wrap_socket(server.socket, server_side=True, do_handshake_on_connect=False)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server.server_address[1]


def main():
    directory.mkdir(parents=True, exist_ok=True)
    (directory / "index.txt").write_text("")
    good = SERVER.format(usage="serverAuth", name="DNS:localhost,IP:127.0.0.1")
    certificate("root", None, AUTHORITY)
    certificate("intermediate", "root", AUTHORITY)
    certificate("good", "intermediate", good)
    certificate("ecdsa", "intermediate", good, key="ec")
    certificate("name", "intermediate", SERVER.format(usage="serverAuth", name="DNS:example.test"))
    certificate("expired", "intermediate", good, end="20210101000000Z")
    certificate("future", "intermediate", good, start="20480101000000Z")
    certificate("usage", "intermediate", SERVER.format(usage="clientAuth", name="DNS:localhost"))
    certificate("other", None, AUTHORITY)
    certificate("unknown", "other", good)
    certificate("forger", None, AUTHORITY, subject="root")
    certificate("forged", "forger", good)
    ports = {
        "tls13": serve("good", ssl.TLSVersion.TLSv1_3),
        "tls12": serve("good", ssl.TLSVersion.TLSv1_2),
        **{name: serve(name) for name in ("ecdsa", "name", "expired", "future", "unknown", "forged", "usage")},
    }
    (directory / "ports.txt").write_text("".join(f"{name} {port}\n" for name, port in ports.items()))
    threading.Event().wait()


if __name__ == "__main__":
    main()
