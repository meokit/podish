#!/usr/bin/env python3
"""Generate a short-lived HTTPS identity for a disposable local tailnet peer.

Only root.pem (the public trust anchor) belongs in the diagnostic Android
overlay. Both private keys stay in this test's mode-0700 state directory;
never install this root on a host or production image.
"""

import argparse
from ipaddress import IPv4Address, IPv4Network
import os
from pathlib import Path
import re
import subprocess


TAILNET_FIXTURE_IPV4 = IPv4Network("100.64.0.0/10")


def fixture_san(host):
    try:
        address = IPv4Address(host)
    except ValueError:
        # Match the disposable fixture's DNS suffix, not an arbitrary public
        # host supplied by the caller.
        if (len(host) <= 253 and host.endswith(".podish.test")
                and all(re.fullmatch(r"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?", label)
                        for label in host.split("."))):
            return "DNS:" + host
    else:
        if address in TAILNET_FIXTURE_IPV4:
            return "IP:" + str(address)
    raise ValueError("HTTPS fixture host must be inside 100.64.0.0/10 or .podish.test")


def make_fixture(out, host):
    san = fixture_san(host)
    out = out.resolve()
    previous_umask = os.umask(0o077)
    try:
        out.mkdir(parents=True, mode=0o700, exist_ok=False)

        def openssl(*args):
            subprocess.run(["openssl", *args], cwd=out, check=True,
                           stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)

        openssl("req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256",
                "-nodes", "-sha256", "-days", "2",
                "-subj", "/CN=Podish Disposable HTTPS Test Root",
                "-addext", "basicConstraints=critical,CA:TRUE,pathlen:0",
                "-addext", "keyUsage=critical,keyCertSign,cRLSign",
                "-keyout", "root.key", "-out", "root.pem")
        openssl("req", "-new", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256",
                "-nodes", "-sha256", "-subj", "/CN=Podish Disposable HTTPS Test Peer",
                "-keyout", "leaf.key", "-out", "leaf.csr")
        (out / "leaf.ext").write_text(
            "basicConstraints=critical,CA:FALSE\n"
            "keyUsage=critical,digitalSignature\n"
            "extendedKeyUsage=serverAuth\n"
            "subjectAltName=" + san + "\n")
        openssl("x509", "-req", "-in", "leaf.csr", "-CA", "root.pem", "-CAkey", "root.key",
                "-CAcreateserial", "-days", "1", "-sha256", "-extfile", "leaf.ext", "-out", "leaf.pem")
        openssl("verify", "-CAfile", "root.pem", "-purpose", "sslserver",
                "-verify_ip" if san.startswith("IP:") else "-verify_hostname", host, "leaf.pem")
    finally:
        os.umask(previous_umask)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("out", type=Path)
    parser.add_argument("--host", required=True)
    args = parser.parse_args()
    try:
        make_fixture(args.out, args.host)
    except ValueError as error:
        parser.error(str(error))
    print("Local HTTPS fixture generated. Only root.pem is copied into the test guest.")
