# BoringTun 0.7.1 provenance

Crate from crates.io, upstream commit `051c9d47dc9c5cb36e461b7d36dcd673820dc98b`
(BSD-3-Clause). Sources/metadata copied from the published crate; LICENSE
from that upstream commit. The package's own lockfile is omitted because
Fiberish.Netstack/Cargo.lock pins the resolved dependency graph.

README trailing whitespace normalized and unused wireguard_ffi.h formatted by the repository hook. Only Rust source change: include Emscripten in the CLOCK_MONOTONIC selection in
`src/sleepyinstant/unix.rs`. The default CLOCK_BOOTTIME returns EINVAL in
the pinned .NET Emscripten runtime. No handshake, crypto, timer thresholds,
or native OS behaviors changed. Do not use the mock-instant feature outside
tests. Re-evaluate/remove this patch when upstream supports Emscripten.
