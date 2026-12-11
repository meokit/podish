# Browser transfer modes: 0051 wire benchmark

> Historical comparison. Current Browser builds use Shared Sync only.
> Reproduce the three-mode experiment at commit `07fa47a2`, not on the
> [consolidated transport](gles-browser-sync-only.md).

Baseline `c20734e4`. This is a measurement-only round; no production
graphics, MMU or scheduler changes. Compare the three modes of the
*same* current published shared-capable Browser artifact:

- **Default Worker**: shared transport not selected.
- **Shared Cooperative**: shared transport selected, cooperative host
  pump and Promise-based wait.
- **Shared Sync**: shared transport selected, synchronous host pump and
  IRQ/terminal-receipt scheduling.

The separate historical statically linked ANGLE experiment and Native
ANGLE/Zink are not the same runtime/backend artifact, so are not mixed
into these numbers. This benchmark is not a game FPS or system boot
gate.

## Method

Apple M5 Max (64 GiB RAM), Chrome 158.0.8127.108, actual generated
AArch64 musl GLES3 Guest on the Apple Metal WebGPU adapter. Exact same
CLI, native and managed runtime, ANGLE module, Guest fixture, browser
settings and per-operation correctness checks in all modes. Three
interleaved rounds, at most one test Chrome. No upload trace logging
during the timed measurements; the default runner behavior is unchanged
unless the benchmark explicitly asks to disable it. Previous 0051
qualification on these exact artifacts proved the mode's direct routes.

The fixture pre-touches its source/output storage and records serial
and runnable-peer phases in that order. Peer phase adds a Guest thread
that repeatedly yields and tracks progress, including longest scheduling
gap while the timed API call is active. It is intentionally a simple
runnable workload, not a game thread. Each mode uses the same phase
ordering; do not equate the serial/peer difference with an isolated
scheduler cost (later phase can also be warmer).

For Image and Buffer upload/update, time the actual Guest ioctl from
entry to return, then separately through a real `glFinish` fence
before proceeding. The texture's last update in every group is forced
to a real FBO and checked at four corners; Buffer groups use complete
byte comparisons. All readback samples compare the entire output. CPU
source fill, app map write, validation/correctness checking and logging
are outside the measured interval. ReadPixels/MapRead return only after
data is delivered, so their return and settled times coincide. All
measurements use the same Guest monotonic time domain. The settled
metric is API + queue fence, not calibrated GPU hardware bandwidth;
in particular deferred texture/Buffer materialization is not forced
into every timed interval. The checks verify actual data, not physical
completion bandwidth for a particular GPU resource.

The full matrix records API and settled p50/p95/max, warm p50 (exclude
first sample of each operation/size group in each fresh run), API and
settled effective MiB/s, and runnable-peer progress fraction/count
and gap statistics. Throughput is aggregate payload bytes divided by
the **sum** of measured intervals, not the reciprocal of the median.
Small groups have 9 or 15 samples per mode/phase (p95 is descriptive,
near the maximum, not a stable tail estimate). No p99 extrapolation.
No-payload GetError/ClearColor has 72 samples per mode/phase.
PBO upload means CPU BufferData/SubData/Unmap/Flush to the unpack
buffer; PBO-to-texture GPU-only transfer is measured separately below.

Each successful run captures 420 unique expected samples. The first
terminal-only run was incomplete (218 captured unique records despite
Guest success), and is excluded; a subsequent fixture build failed
on an undeclared exit function and is retained. Final fixture stores
samples in Guest memory and emits them only after timing. A test-only
capture hook in the cloned published main-thread output drain retains
raw Guest bytes; the capture verifies exact count, keys and Guest pass.
No data is captured by replaying operations. The parser rejects
missing/duplicate or malformed samples, failed runner status and
invalid timing order.

## Artifacts and reproduction

- CoreCLR native SHA256: `edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022`
- Managed R2R: `1a4d5edf764db3440bedef4bf36c8069538f10d7b0c84c1046cb31f064a807ac`
- ANGLE 0051 Wasm: `4c707f8a1d7d892e416da015536eada2030788c5fdd2904d4595b39f8b6d55d3`
- ANGLE JS: `5f79dcef845d9ff9e97b81560d72abba50eca9de0b2dc2fee9968b191b5f454a`
- GLES manifest: `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c`

Run `tests/gles/run-browser-godot-es3-wire.sh CLI WWWROOT MODULE NEW_SCRATCH transfer-bench`
with `GLES_SHARED_TRACE=0` and use the mode selection environment above
(`GLES_SHARED_ANGLE=1` for shared, `GLES_SHARED_PUMP=sync` only for Sync).
Leave the original upload wait policy unchanged. Interleave the modes,
and use `tests/gles/summarize-transfer-modes.py EVIDENCE
--run-map EVIDENCE/run-map.json --pbo` to validate this round
and produce samples.csv, summary.csv, summary.json, aggregate.csv and
pbo-summary.json. For a new uninterrupted run, omit --run-map; name
main runs default-r1, coop-r1, sync-r1, etc., and PBO runs pbo-default-r1,
pbo-coop-r1, pbo-sync-r1, etc. The PBO probe uses the unchanged
`pbo-image-direct` runner mode.
Evidence: `podish-transfer-modes.rs6Twq/`.


## Final results

Nine complete main runs: 3780 strictly verified samples, 216
mode/phase/operation/size groups. The third Cooperative attempt reached
the serial phase PASS but timed out at the original 90-second outer
test window before a complete capture (retained, no latency claims).
One unchanged-fixture retry completed under a 150-second benchmark-only
outer deadline. The default 90-second deadline for other wire/Android
gates is unchanged. All other final runs passed. The actual run order
was Sync/Default/Cooperative, Default/Cooperative/Sync,
Cooperative/Sync/Default, followed by the one Cooperative retry.
The retained run map selects the corrected first Sync capture and
the Cooperative retry.

### Aggregate fixture mix

Effective GiB/s; each mode/phase transfers 3.007 GiB in 336 measured
upload operations and 0.885 GiB in 150 measured readback operations.
Only measured API/fence intervals are summed; not elapsed whole-fixture
wall time or physical hardware bandwidth.

| Phase | Metric | Default | Cooperative | Sync |
| --- | --- | ---: | ---: | ---: |
| serial | upload API | 1.459 | 2.365 | 10.916 |
| serial | upload + fence | 0.952 | 0.764 | 3.106 |
| serial | readback | 0.581 | 0.540 | 0.889 |
| peer | upload API | 1.514 | 0.772 | 13.783 |
| peer | upload + fence | 1.085 | 0.297 | 5.230 |
| peer | readback | 0.605 | 0.352 | 0.978 |


### Serial operation matrix

Each cell is API p50 / p95 in ms, followed by aggregate settled
GiB/s (API + fence for uploads, delivered pixels/bytes for reads).
For no payload, latency only. Complete per-mode samples and API
throughput are in the CSV/JSON.

| Operation | Payload | Default | Cooperative | Sync |
| --- | ---: | ---: | ---: | ---: |
| geterror | — | 0.030/0.120 | 0.026/0.094 | 0.035/0.130 |
| clearcolor | — | 0.031/0.235 | 0.025/0.176 | 0.033/0.225 |
| teximage | 256 KiB | 0.351/2.596; 0.064 | 0.285/16.495; 0.016 | 0.264/4.425; 0.090 |
| teximage | 4 MiB | 2.940/3.275; 0.701 | 0.575/1.039; 1.540 | 0.470/0.984; 1.690 |
| teximage | 19.78 MiB | 12.179/13.140; 1.139 | 1.460/2.380; 3.280 | 1.631/2.540; 3.365 |
| teximage | 64 MiB | 37.394/39.775; 1.289 | 2.520/5.795; 4.413 | 2.765/5.864; 4.940 |
| texsub | 256 KiB | 0.361/0.546; 0.077 | 0.315/0.421; 0.084 | 0.275/0.435; 0.132 |
| texsub | 4 MiB | 2.576/2.806; 0.738 | 0.480/0.669; 1.644 | 0.485/0.729; 1.794 |
| texsub | 19.78 MiB | 11.785/12.185; 1.166 | 1.351/1.820; 3.817 | 1.360/1.620; 4.042 |
| texsub | 64 MiB | 36.990/37.594; 1.383 | 2.534/7.089; 4.717 | 2.359/2.929; 6.089 |
| vbo_data | 64 KiB | 0.095/0.626; 0.021 | 0.120/0.691; 0.005 | 0.085/0.580; 0.038 |
| vbo_data | 4 MiB | 3.595/5.396; 0.629 | 0.625/7.275; 0.571 | 0.494/0.850; 2.009 |
| vbo_data | 16 MiB | 11.075/11.586; 1.143 | 6.070/12.320; 0.943 | 1.400/1.565; 5.550 |
| vbo_sub | 64 KiB | 0.184/0.230; 0.021 | 0.200/0.286; 0.011 | 0.176/0.214; 0.037 |
| vbo_sub | 4 MiB | 2.525/3.479; 0.707 | 4.970/6.869; 0.236 | 0.300/0.650; 1.848 |
| vbo_sub | 16 MiB | 11.095/11.624; 1.054 | 0.860/5.685; 1.156 | 0.699/1.811; 4.074 |
| vbo_mapread | 64 KiB | 0.810/0.920; 0.088 | 0.910/1.386; 0.073 | 0.770/0.970; 0.093 |
| vbo_mapread | 4 MiB | 7.589/10.350; 0.482 | 10.070/16.814; 0.339 | 4.540/7.545; 0.801 |
| vbo_mapread | 16 MiB | 26.159/28.324; 0.589 | 22.820/25.560; 0.711 | 15.564/17.429; 1.003 |
| vbo_unmap | 4 MiB | 4.206/4.945; 0.545 | 11.856/13.576; 0.186 | 1.155/1.809; 1.461 |
| vbo_flush | 4 MiB | 3.535/4.605; 0.588 | 12.149/12.650; 0.171 | 0.424/0.751; 1.902 |
| pbo_data | 64 KiB | 0.095/0.146; 0.022 | 0.100/0.146; 0.010 | 0.089/0.115; 0.040 |
| pbo_data | 4 MiB | 2.629/5.424; 0.646 | 0.534/0.650; 1.795 | 0.426/0.526; 2.165 |
| pbo_data | 16 MiB | 10.049/11.615; 1.185 | 6.785/12.859; 0.880 | 1.380/1.506; 5.498 |
| pbo_sub | 64 KiB | 0.130/0.361; 0.022 | 0.140/0.440; 0.029 | 0.125/0.150; 0.038 |
| pbo_sub | 4 MiB | 2.481/2.774; 0.737 | 4.490/10.309; 0.305 | 0.350/0.585; 2.189 |
| pbo_sub | 16 MiB | 10.040/11.220; 1.217 | 5.955/13.205; 0.896 | 0.905/1.681; 6.263 |
| pbo_mapread | 64 KiB | 0.831/0.931; 0.084 | 0.929/1.095; 0.074 | 0.770/0.931; 0.091 |
| pbo_mapread | 4 MiB | 7.135/10.090; 0.506 | 14.090/17.886; 0.301 | 4.470/7.296; 0.719 |
| pbo_mapread | 16 MiB | 27.135/28.890; 0.579 | 23.715/27.374; 0.676 | 16.024/18.791; 0.958 |
| pbo_unmap | 4 MiB | 4.320/4.741; 0.550 | 12.484/13.689; 0.180 | 1.185/1.330; 1.440 |
| pbo_flush | 4 MiB | 3.676/4.000; 0.605 | 10.811/13.061; 0.175 | 0.516/0.680; 1.990 |
| readpixels | 64 KiB | 0.945/1.254; 0.071 | 0.871/1.230; 0.072 | 0.830/1.280; 0.070 |
| readpixels | 256 KiB | 1.499/4.426; 0.123 | 5.284/8.555; 0.043 | 1.434/2.965; 0.144 |
| readpixels | 4 MiB | 6.600/7.550; 0.596 | 10.741/17.045; 0.336 | 5.465/8.145; 0.714 |
| readpixels | 16 MiB | 21.166/23.841; 0.728 | 19.860/21.635; 0.783 | 14.594/17.800; 1.051 |


### Runnable-peer latency and scheduling gap

Each cell is API p50 ms / peer max-gap p95 ms / percentage of
operations with positive peer progress. Default often blocks the
peer for the whole ioctl. Cooperative can run the peer but incurs
long host completion gaps. Sync permits progress with shorter gaps,
except the synchronous output commit and cold page preparation on
large reads.

| Operation | Payload | Default | Cooperative | Sync |
| --- | ---: | ---: | ---: | ---: |
| geterror | — | 0.022/0.089/0% | 0.025/0.091/0% | 0.021/0.069/0% |
| clearcolor | — | 0.024/0.094/0% | 0.025/0.085/0% | 0.021/0.076/0% |
| texsub | 256 KiB | 0.270/0.336/0% | 0.215/0.251/0% | 0.125/0.180/0% |
| texsub | 4 MiB | 2.391/2.655/0% | 18.120/12.300/100% | 0.300/0.231/100% |
| texsub | 64 MiB | 36.544/39.111/0% | 15.820/12.334/100% | 2.474/0.839/100% |
| vbo_data | 16 MiB | 10.360/10.700/0% | 14.959/12.385/100% | 1.146/0.240/100% |
| vbo_unmap | 4 MiB | 4.120/4.251/0% | 13.055/13.845/100% | 1.010/0.711/100% |
| pbo_flush | 4 MiB | 3.600/3.936/0% | 12.251/12.909/100% | 0.395/0.290/100% |
| readpixels | 4 MiB | 6.109/6.924/0% | 14.114/14.110/100% | 3.895/1.739/100% |
| readpixels | 16 MiB | 20.595/27.226/0% | 20.141/21.245/100% | 13.540/9.600/100% |
| vbo_mapread | 4 MiB | 6.899/9.296/0% | 17.929/15.500/100% | 3.695/2.975/100% |
| vbo_mapread | 16 MiB | 25.536/28.025/0% | 38.281/28.135/100% | 14.364/12.805/100% |
| pbo_mapread | 4 MiB | 6.846/10.094/0% | 18.965/18.475/100% | 4.075/4.999/100% |
| pbo_mapread | 16 MiB | 25.935/28.529/0% | 37.184/28.980/100% | 13.145/12.010/100% |


### Separate PBO-to-Image, 4 MiB GPU-only input

Three interleaved samples per mode, unchanged real PBO fixture
with source-overwrite and sampled-pixel correctness. All nine runs
passed. API p50 in ms; no GPU completion throughput claim (these
GPU-only command submit timings are not the time to physically copy
4 MiB).

| Operation | Default | Cooperative | Sync |
| --- | ---: | ---: | ---: |
| PBO_IMAGE | 1.266 | 1.300 | 1.290 |
| PBO_SUBIMAGE | 0.169 | 0.159 | 0.180 |
| PBO_ALLOCATED_IMAGE | 0.231 | 0.206 | 0.199 |
| PBO_ALLOCATED_SUBIMAGE | 0.131 | 0.125 | 0.101 |


### Interpretation

Bulk upload benefits strongly from Shared Sync: aggregate serial API
rate 10.916 vs 1.459 GiB/s, and API + fence 3.106 vs 0.952 GiB/s.
This is the measured host transfer path, not a claim that the GPU
hardware became faster. Readback improvement is smaller due to GPU
wait, retained original destination preservation and checked output
preparation. With peer load Sync achieves much shorter gaps than the
other two modes, but a 16 MiB output commit can still occupy several
milliseconds and the observed tail contains outliers (see full p95
and max in summary.csv). Small synchronous no-payload calls are
similar across modes (roughly 20–35 us p50); shared asynchronous
scheduling is not unconditionally faster. Cooperative serial upload
API can be fast but its fence and concurrent completion waits can
make effective throughput lower than Default. This benchmark supports
Sync as the preferred experimental shared scheduler mode without
claiming a production default change or attributing the entire
difference to C# async state machines.
