#!/usr/bin/env python3
"""Capture complete Guest output in a disposable published test site.

The terminal viewport only retains a few visible lines. Capture ordinary
output bytes at the existing main-thread drain, without a per-sample
console call or modifying the measured managed/native runtime.
"""
import re
import sys
from pathlib import Path

site = Path(sys.argv[1]).resolve()
repo = Path(__file__).resolve().parents[2]
if site == repo or repo in site.parents:
    raise RuntimeError("private external test site required")
# Anchor to the existing production queue drain, not an arbitrary callback.
pattern = re.compile(
    r"(?P<packet>[A-Za-z_$][\w$]*)=[A-Za-z_$][\w$]*\.output\.tryReadPacket\(\);"
    r"if\(!(?P=packet)\)break;[^{}]*?\{[^{}]*?continue\}"
    r"(?P<callback>[A-Za-z_$][\w$]*\?\.\(0,(?P=packet)\.payload\))"
)
matches = []
for path in (site / "assets").glob("*worker-client*.js"):
    text = path.read_text()
    for match in pattern.finditer(text):
        matches.append((path, text, match))
if len(matches) != 1:
    raise RuntimeError(f"expected one published output drain, found {len(matches)}")
path, text, match = matches[0]
packet = match.group("packet")
at = match.start("callback")
capture = (
    f"(globalThis.__podishTransferChunks??=[]).push(new Uint8Array({packet}.payload));"
)
path.write_text(text[:at] + capture + text[at:])
for suffix in (".br", ".gz"):
    path.with_name(path.name + suffix).unlink(missing_ok=True)
print(f"Captured raw Guest output in cloned asset {path.name}")
