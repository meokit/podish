#!/usr/bin/env bash
# Source before any Podish build or test: `. scripts/podish-env.sh`
#
# Durable locations only. Do not point these at /tmp: the temporary directory
# is cleared by a reboot and macOS also prunes unused entries there, which
# previously destroyed the pinned SDK, the Android fixtures and every captured
# evidence directory at once.
#
# Layout:
#   $PODISH_TOOLCHAIN   pinned host SDK and (optionally) the Browser toolchain
#   $PODISH_ARTIFACTS   build/test products, fixtures and evidence (gitignored)

PODISH_TOOLCHAIN="${PODISH_TOOLCHAIN:-$HOME/.podish/toolchain}"
PODISH_SDK_VERSION=12.0.100-alpha.1.26604.107
DOTNET_ROOT="$PODISH_TOOLCHAIN/dotnet-$PODISH_SDK_VERSION"
export PODISH_TOOLCHAIN DOTNET_ROOT

podish_repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PODISH_ARTIFACTS="${PODISH_ARTIFACTS:-$podish_repo_root/artifacts}"
export PODISH_ARTIFACTS

export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_HOME="$PODISH_ARTIFACTS/dotnet-home"
export TMPDIR="$PODISH_ARTIFACTS/tmp"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

# rustup and cargo live in the home directory and survive reboots.
export RUSTUP_HOME="${RUSTUP_HOME:-$HOME/.rustup}"
export CARGO_HOME="${CARGO_HOME:-$HOME/.cargo}"

if [ ! -x "$DOTNET_ROOT/dotnet" ]; then
    echo "podish-env: no SDK at $DOTNET_ROOT" >&2
    echo "podish-env: see docs/browser-shared-toolchain.md for the pinned download" >&2
else
    mkdir -p "$DOTNET_CLI_HOME" "$TMPDIR" "$PODISH_ARTIFACTS"
fi

unset podish_repo_root
