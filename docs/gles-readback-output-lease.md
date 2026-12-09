# Shared Worker GPU readback: two-phase checked output commit

> Historical qualification at `c20734e4`. Mode selectors and build
> commands below describe that archived stage. Current Browser builds
> use [the single Shared Sync transport](gles-browser-sync-only.md).

Baseline `58ce318e`. 0051 adds large read-only Buffer map delivery and an
opt-in shared Worker output transaction for it and byte-identical tight
RGBA8 ReadPixels. Ordinary Worker continues using the existing checked
transport (native map read-only can now eliminate its ANGLE shadow
handoff to that transport). No Guest ABI, address-space layout, cap,
default backend selection or scheduler algorithm change.

## Data and lifetime contract

1. Initial command has bounded normal argument words and response SAB,
   *no* external writable backing descriptor. Checked GLES validation,
   GPU copy, flush and MapRead remain in the existing ANGLE path. The
   shared ANGLE transaction gate owns the entire command across the GPU
   wait. Both existing cooperative and synchronous host-pump schedulers
   can run other Guest tasks.
2. The private native JSPI import reaches a real mapped GPU readback
   range. It verifies identity, usage, map ownership, bounds, byte count,
   pitch and layout. The ANGLE stack and map stay alive while its
   Promise awaits a one-time ready/decision receipt; the parent observes
   readiness by IRQ or polling.
3. Only on the scheduler owner, after GPU readiness, assess the live
   task/address space and original VMA identity. A private anonymous,
   nonexecutable read/write VMA must cover the exact requested span.
   The existing checked write-fault preparation handles cold pages and
   ordinary COW. Recheck VMA identity, enumerate native mappings in
   bounded batches, require actual Write and Read permission and the
   checked writable physical translation, verify each managed owner,
   page index, backing identity and generation, and acquire the existing
   disjoint, singly-owned pooled BackingRunLease. No SMP path is enabled.
4. During a short **synchronous** commit the scheduler cannot run
   another Guest task. The trusted parent sends the current shared
   heap reference and exact retained-run descriptors only now, after
   memory growth if any. The worker checks the bounded view and copies
   from the still-mapped range in logical byte order. Source pitch and
   reverse rows are handled directly without a scratch array. The
   native map is then unmapped and normal command/ownership bookkeeping
   completes. Release the output lease only on the terminal receipt
   (or a negative guaranteed pre-post refusal). An uncertain commit
   crossing the host boundary must not resume the guest scheduler.
5. No eligible write lease, retirement, changed mapping, or unsupported
   format/layout: choose the original bounded SAB return or existing
   native PackPixels path, no external writable descriptor. Guest
   liveness and ordinary checked writeback still apply. Map staging
   must remain the same owned VMA before installing the guest mapping.
   Read-only native map pointer remains an identity, not a Guest pointer.
   Read+write maps keep their initialized native shadow for ordinary
   flush/unmap; invalidation and other layouts are unchanged.

The physical backing lifetime alone is not authority to write across
scheduler turns. No writable run is held during asynchronous GPU wait,
and no writable raw span survives terminal settlement. This reuses the
input pin machinery for the bounded synchronous commit, with separate
output qualification and scope. No guest-supplied host addresses or
new mapping APIs.

## Explicit copies

| Path | Old return CPU copies | New shared return CPU copies | GPU copies |
| --- | ---: | ---: | ---: |
| Full tight RGBA8 ReadPixels (0050 -> 0051) | 3 | 1 | 1 |
| Aligned read-only MapBufferRange (0050 -> 0051) | 5 | 1 | usually 1 |
| Read-only map on ordinary Worker | 5 | 3 | usually 1 |
| Mixed read/write, clipped/padded destination, other fallback | unchanged | unchanged | unchanged |

The ReadPixels initial destination preservation still makes three
incoming CPU copies; the **return** direction alone is one copy.
The zero-initialized managed/SAB allocations and native mapping storage
are retained for compatible fallback and mapping identity; successful read-only
map does not copy the zero array into its transport packet. No claim
about hidden browser/driver copies or total physical memory.

## Actual AArch64 qualification and performance

Identical fresh shared CoreCLR runtime and JS transport, same concurrent
Guest fixture, interleaved module 0050 and 0051, three browser runs
per arm, three reads of each kind per run. Baseline has the new
asynchronous checked transport and old native module: no ready/commit
direct delivery. Each candidate run observed fourteen direct deliveries
(six texture, eight VBO/PBO maps including the post-mixed-map check),
two clipped fallback deliveries; all pixel and byte comparisons,
padding/gap guards, VBO/PBO read+write preservation and ordinary
resource teardown pass. Background Guest task progress was positive
during every timed Image and Buffer operation. Separate cooperative
pump run also passed, but not included in the synchronous-pump timing.

Full Guest elapsed ioctl medians, including GPU wait and transport;
not physical GPU completion bandwidth:

| Operation | 0050 (9) | 0051 (9) | Warm 0050 (6) | Warm 0051 (6) |
| --- | ---: | ---: | ---: | ---: |
| RGBA8 1024x1024 | 9.250 ms | 6.966 ms | 8.591 ms | 6.670 ms |
| RGBA8 1000x1024 | 7.494 ms | 5.590 ms | 7.238 ms | 5.380 ms |
| VBO MapRead 4 MiB | 8.679 ms | 5.704 ms | 8.424 ms | 5.653 ms |
| PBO MapRead 4 MiB | 8.181 ms | 5.614 ms | 8.055 ms | 5.510 ms |

Warm excludes the first read in each group. Raw samples and route
counts: `bench-summary.json`. Larger real MapRead 16 MiB/8 MiB and
nonzero aligned ranges exercised on all four buffer targets with
full byte comparisons, ordinary cap and native errors. Actual forced
stop before readiness settled to transport fallback without publishing
an output lease, and the guest did not finish. The diagnostic existing
scheduler message at forced stop remains visible.

Initial focused .NET output tests failed due cold area identity requiring
a not-yet-allocated anon object and test fork missing ordinary native
reprotection. Fixed area observation (the final lease still requires
real anon backing), tested ordinary reprotect/COW sequence; 20 focused
tests now pass, including private cold pages, bounds/guard preservation,
read-only and remapped area refusal, and unchanged fork child content.
The first publish failed because private Crossgen2 selected the system
.NET runtime; retry with explicit private DOTNET_ROOT passed. Initial
stop fixture did not enable its diagnostic hook; that normal completion
is not a stop pass. Corrected wiring and required strict stop markers.

Build: complete 295/295 ANGLE graph, relink, fresh shared Browser publish,
37 shared memory imports audited. Noninstrumented artifacts:

- Wasm: `4c707f8a1d7d892e416da015536eada2030788c5fdd2904d4595b39f8b6d55d3`
- JS: `5f79dcef845d9ff9e97b81560d72abba50eca9de0b2dc2fee9968b191b5f454a`
- GLES manifest unchanged: `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c`
- CoreCLR native: `edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022`
- Managed R2R: `1a4d5edf764db3440bedef4bf36c8069538f10d7b0c84c1046cb31f064a807ac`

Evidence: `podish-readback-commit.KuL5mm/`.

## Regression status

- Shared real Guest: first large readback, all four Buffer targets,
  concurrent image/map/mixed map, three controlled pairs, cooperative
  pump and forced readback stop/drain passed.
- 4096² tight/padded range and concurrent upload, external texture
  validation, ES3 UBO/sync/high pointers, session map/fence/close,
  allocated PBO image and ASTC all 28 formats plus 4K and independent
  references passed.
- Ordinary Worker: strict readback, extended Buffer validation and
  ES3 wire passed.
- Python ABI 16 and graphics wire 20, Node 35, generated manifest,
  .NET 6119 passed (1 skipped, 0 failed).
- Native backends and full Android HOME/P02/game gates were not rerun;
  previous gate status unchanged.
- Separate real output validation: read-only destination produces the
  existing GL_INVALID_OPERATION with all sentinel bytes unchanged;
  shared anonymous destination uses checked fallback with exact pixels.
  Both ready receipts report `direct:false`.
- All seven standalone WebGPU probes passed (Godot ES3/WGSL, legacy
  luminance, NPOT, sampler array, triangle fan, vertex attributes).
