"""Locate the disposable local tailnet fixture state directory.

The fixture keeps a Headscale binary, SQLite database, Noise/DERP private
keys, a TLS key and a preauth credential. None of that belongs in a
temporary directory: macOS prunes unused entries below /tmp and a reboot
clears all of it, which loses the pinned database mid-qualification.

Resolution order, matching tests/tailnet/*.sh:

1. $PODISH_TAILNET_DIR (explicit override for a parallel fixture)
2. $PODISH_ARTIFACTS/tailnet (set by scripts/podish-env.sh)
3. <repo>/artifacts/tailnet (the same default, resolved from this file)

artifacts/ is gitignored, so credentials stay out of the repository.
"""

import os
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]

STATE = Path(
    os.environ.get("PODISH_TAILNET_DIR")
    or Path(os.environ.get("PODISH_ARTIFACTS") or ROOT / "artifacts") / "tailnet"
)
