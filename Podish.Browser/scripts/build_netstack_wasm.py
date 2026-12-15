#!/usr/bin/env python3
"""Build the Rust netstack archive for the mandatory shared Browser ABI."""
import argparse
import os
from pathlib import Path
import subprocess
import sys


TARGET = "wasm32-unknown-emscripten"
RUST_VERSION = "1.99.1"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, required=True)
    parser.add_argument("--target-dir", type=Path, required=True)
    parser.add_argument("--emscripten-sdk", type=Path, required=True)
    parser.add_argument("--node", type=Path, required=True)
    parser.add_argument("--cache", type=Path, required=True)
    parser.add_argument("--toolchain", default="stable")
    parser.add_argument("--qualification", action="store_true",
                        help="build the qualification-only tailnet DNS/data-plane feature")
    parser.add_argument("--browser-tailnet", action="store_true", help="strict live DERP relay only")
    parser.add_argument("--smp-probe", action="store_true",
                        help="include qualification-only Browser Rust thread lifecycle probes")
    args = parser.parse_args()
    toolchain = args.toolchain
    install = (f"rustup toolchain install {RUST_VERSION} --profile minimal "
               f"--component rust-src --target {TARGET}")
    try:
        version = subprocess.check_output(
            ["rustup", "run", toolchain, "rustc", "--version"], text=True).strip()
        if version.split()[1] != RUST_VERSION:
            raise RuntimeError(f"Expected rustc {RUST_VERSION}, got {version}. Run: {install}; "
                               f"then set -p:NetstackRustToolchain={RUST_VERSION}")
        components = subprocess.check_output(
            ["rustup", "component", "list", "--toolchain", toolchain, "--installed"],
            text=True).splitlines()
        targets = subprocess.check_output(
            ["rustup", "target", "list", "--toolchain", toolchain, "--installed"],
            text=True).splitlines()
        if "rust-src" not in components or TARGET not in targets:
            raise RuntimeError(f"Rust WASM prerequisites missing. Run: "
                               f"rustup component add --toolchain {toolchain} rust-src; "
                               f"rustup target add --toolchain {toolchain} {TARGET}")
        em = args.emscripten_sdk.resolve() / "emscripten"
        emcc, emar = em / "emcc", em / "emar"
        for path in (emcc, emar, args.node, em / ".emscripten"):
            if not path.is_file():
                raise RuntimeError(f"Missing Emscripten tool: {path}")
        env = dict(os.environ)
        # Only this Cargo invocation uses the unstable, pinned Browser settings.
        env.pop("CARGO_ENCODED_RUSTFLAGS", None)
        env.update(
            RUSTC_BOOTSTRAP="1",
            # CoreCLR links with -fwasm-exceptions -sWASM_LEGACY_EXCEPTIONS=0.
            # Mixing legacy Rust try/catch with try_table fails browser validation.
            RUSTFLAGS=("-C target-feature=+atomics,+bulk-memory,+mutable-globals "
                       "-C llvm-args=-wasm-use-legacy-eh=false"),
            CARGO_PROFILE_RELEASE_PANIC="unwind",
            CARGO_TARGET_DIR=str(args.target_dir.resolve()),
            CC_wasm32_unknown_emscripten=str(emcc),
            AR_wasm32_unknown_emscripten=str(emar),
            CARGO_TARGET_WASM32_UNKNOWN_EMSCRIPTEN_LINKER=str(emcc),
            DOTNET_EMSCRIPTEN_LLVM_ROOT=str(args.emscripten_sdk.resolve() / "bin"),
            DOTNET_EMSCRIPTEN_BINARYEN_ROOT=str(args.emscripten_sdk.resolve()),
            DOTNET_EMSCRIPTEN_NODE_JS=str(args.node.resolve()),
            EM_CONFIG=str(em / ".emscripten"),
            EM_CACHE=str(args.cache.resolve()),
            PATH=os.pathsep.join((str(em), os.environ.get("PATH", ""))),
        )
        features = []
        if args.qualification:
            features.append("qualification")
        elif args.browser_tailnet:
            features.append("browser-tailnet")
        if args.smp_probe:
            features.append("browser-smp-probe")
        print(f"Building shared WASM Fiberish.Netstack with {version}", flush=True)
        subprocess.run(
            ["rustup", "run", toolchain, "cargo", "rustc",
             "-Z", "build-std=std,panic_unwind", "--manifest-path",
             str(args.manifest.resolve()), "--release", "--locked",
             "--target", TARGET, "--lib", "--crate-type", "staticlib",
             *(["--features", ",".join(features)] if features else [])],
            env=env, check=True)
    except (OSError, RuntimeError, subprocess.CalledProcessError) as error:
        print(f"Netstack WASM build failed: {error}\n"
              f"Rust setup (if missing): {install}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
