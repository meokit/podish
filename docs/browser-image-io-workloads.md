# Browser image I/O workloads

`tests/storage/browser-storage-stress.py` can run repeatable guest commands
against a prepared image and a published Browser runtime in owned Chromium
contexts. The real-image `browser-io-*.sh` workloads require an Alpine image with
GCC and Python 3 installed. GCC compiles and executes a small C program;
Python imports several standard modules; the config workload hashes every
regular file under `/etc`. Each also prints SHA256 lines, and the harness
checks that the output is identical across cache modes and cold/warm runs.
The `--min-checksums` threshold guards against an empty or incomplete test.

For example, with a prepared image directory and published `wwwroot`:

```sh
python3 tests/storage/browser-storage-stress.py \
  --wwwroot /path/to/wwwroot --image /path/to/image --out /tmp/io-gcc \
  --cache-only --cache-repeats 1 --cache-modes on \
  --rtt-ms 100 --mib-sec 0 --timeout-sec 600 \
  --cache-script-file tests/storage/browser-io-gcc.sh \
  --image-query 'imageIo=baseline&imageCacheTrace=1'
```

Replace the script with `browser-io-config.sh --min-checksums 20`,
`browser-io-python.sh`, or `browser-io-headers.sh --min-checksums 200` for the
other workloads. The latter reads 200 actual `/usr/include` files, which are
headers, not configuration. Use a distinct output path for
each run. `--frontend-root` points to a fixed copy of `Podish.Browser/frontend`
when comparing source changes; the runtime itself comes from `--wwwroot`.
Each mode uses a fresh browser context, and warm runs reuse the same context
with a new page and guest worker. The logs, request counts, actual body bytes,
cache stats, and checksums are written to `results.json` and per-case files.
The delay is **100 ms per fixture HTTP request**, not TCP RTT emulation;
`--mib-sec 0` disables bandwidth shaping. Frontend and WASM requests are not
shaped. `off` re-fetches data even in the warm run; cached warm runs assert no
blob, pack, index, or metadata requests. Requests for the sidecar remain.

An exploratory run on macOS/Chrome used the locally prepared x86 Alpine GCC
image and a previously published WASM runtime from `coremark-browser-local`.
The host was macOS 27.2.1 arm64 with Chrome 158.0.8127.108; the GCC fixture is
32-bit i386 Alpine (the GCC interpreter is `/lib/ld-musl-i386.so.1`). Its
`image.json` SHA256 was
`b1334e89ecd3c879fbd01acbf0f2d929d3c9d82c1d8731f3210b1887272516da`.
One sample each, not a controlled speed comparison:

| Workload | Cache | Cold ms | Warm ms | Cold blob requests | Warm blob requests |
| --- | --- | ---: | ---: | ---: | ---: |
| GCC compile | on, baseline | 11402 | 2518 | 75 | 0 |
| Read 87 config files | off | 7134 | 7401 | 53 | 53 |
| Read 87 config files | on | 3142 | 1234 | 13 | 0 |
| Python startup/import | off | 16917 | 16949 | 136 | 136 |
| Python startup/import | on | 5507 | 2148 | 29 | 0 |

The GCC result used `/tmp/browser-io-frontend-snapshot`; the config and Python
samples used the then-current frontend during active development. Raw results
are under `/tmp/browser-io-gcc-trace-baseline`, `/tmp/browser-io-config100`,
and `/tmp/browser-io-python100` on the measurement machine. The x86 fixture was
`artifacts/coremark-browser-local/wwwroot/rootfs` in a sibling worktree;
its parent `wwwroot` contained the published runtime. These local paths are not
distributed fixtures and the published runtime is not a build of the current
worktree. Rebuild and repeat on a quiet host before drawing performance
conclusions.

## Shaped GCC comparison

The following serial runs used a fixed frontend snapshot, the same runtime and
GCC command above, fresh contexts, a 100 ms delay per fixture request and a
shared 8 MiB/s body limit. Where two samples are shown, they used different contexts.
Profile prefetch is explicitly selected, not enabled for every workload.

| Image and policy | Cold ms | Warm ms | Cold payload requests | Cold payload bytes |
| --- | --- | --- | ---: | ---: |
| Raw, baseline | 24103, 25659 | 2470, 2353 | 75 blob | 78,643,200 |
| Raw, parallel + GCC profile | 10569, 10604 | 1752, 1719 | 75 blob | 78,643,200 |
| Gzip pack, baseline | 16648 | 2385 | 75 pack | 30,523,794 |
| Gzip pack, parallel + GCC profile | 6272, 6588 | 1751, 1799 | 75 pack | 30,523,794 |

Warm payload request counts were zero; compiler checksums agreed. The raw
baseline and raw profile data are in `/tmp/browser-io-gcc-baseline-8m*` and
`/tmp/browser-io-gcc-rolling-8m*`; pack data are in
`/tmp/browser-io-gcc-packbaseline-8m` and `/tmp/browser-io-gcc-packrolling-8m`.
Raw profile and pack fixtures contain the same image plus sidecars; the
original image remains unchanged. For reproduction use the command above with
`--frontend-root /tmp/browser-io-frontend-rolling --mib-sec 8`; substitute
`--image /tmp/browser-io-profile.7Yulf5` and
`--image-query 'imageIo=parallel&imageCacheProfile=gcc-full&imageCacheTrace=1'`
for raw profile, or `--image /tmp/browser-io-pack.NjkGoJ` for compressed data.
These are ephemeral machine-local snapshots, not committed fixtures.

Cross-checking a different workload against that GCC profile matters: for the
87-file config workload, the pack with parallel policy and no profile fetched
13 requests / 6,235,606 bytes cold; selecting the GCC profile fetched 27 /
11,704,194 bytes. All 87 checksums matched. The observed cold times (2819 and
2439 ms respectively, one sample, unlimited bandwidth) are too noisy for a
speed conclusion, but the extra 5,468,588 bytes is measurable. Those runs used
`/tmp/browser-io-frontend-final`, the pack image and the config script; outputs
are `/tmp/browser-io-config-pack-parallel` and `...-profile`.

On the same pack and frontend snapshot, parallel policy with no profile and
100 ms/request but no bandwidth cap, Python startup/import took 5832/2017 ms
cold/warm, and hashing 200 header files took 3505/1735 ms; each checksum was
consistent between cold and warm. Outputs are
`/tmp/browser-io-python-pack-parallel` and
`/tmp/browser-io-headers200-pack-parallel`. GCC with no bandwidth cap and raw
image took 11498/1731 ms for `imageIo=memory` and 11407/1703 ms for
`imageIo=adaptive`, one sample each (`/tmp/browser-io-gcc-memory-unlimited`
and `/tmp/browser-io-gcc-adaptive-unlimited`). These two ablation modes
have been removed from the final code; the results are retained as evidence
for the selected default policy.

Additional exploratory logs, all under `/tmp`, are `browser-io-gcc100`,
`browser-io-gcc-trace-parallel`, `browser-io-gcc-profile100`,
`browser-io-gcc-profile-full100`, `browser-io-config-inline100`,
`browser-io-gcc-inline-on100`, and `browser-io-gcc-inline100`. The last has
only its first off-cache cold result: the rest was interrupted. Some of these
runs overlapped and their timings are not controlled comparisons. Initial
`browser-io-100ms-baseline` failed loading incompatible published modules;
`browser-io-headers-pack-parallel` failed its 512-file requirement because
the image contains fewer headers. Both failures remain in their output logs.
