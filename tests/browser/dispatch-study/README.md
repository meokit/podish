# Wasm dispatch microbenchmark

Independent qualification fixture; it does not run the emulator. See
[the dispatch study](../../../docs/browser-dispatch-study.md) for measured
results and the test limitations. Use a recent Binaryen `wasm-as` that
supports typed tables and Wasm tail calls (the tested Emscripten SDK
includes Binaryen 129), Node for auxiliary tests, and Python Playwright
plus installed Chrome for the real browser runs.

```sh
python3 generate.py --wasm-as /path/to/wasm-as
node --liftoff-only bench-node.mjs --n=131072 --warmups=1 --repeats=3 --patterns=cycle,random
node --no-liftoff bench-node.mjs --n=131072 --warmups=1 --repeats=3 --patterns=cycle,random
python3 bench-chrome.py --mode liftoff --n 524288 --warmups 1 --repeats 3
python3 bench-chrome.py --mode optimized --n 524288 --warmups 1 --repeats 3
python3 bench-chrome.py --mode default --n 524288 --warmups 2 --repeats 3
```

Use `--chrome /path/to/chrome` on a non-macOS host. Each browser run
uses a separate temporary Chrome profile and loopback HTTP server
with COOP/COEP. Run serially without other benchmarks active.
The timing includes the virtual instruction's simple memory operation
and budget handling, not just dispatch. The fused4 variant is an
optimistic dispatch amortization model, not the real fusion engine.

## Finding the crossover

Compare a growable Wasm function table with an in-function switch. The
`hot8` pattern keeps the same eight targets while the switch grows. The
`cycle` pattern restarts at each trace boundary, so a width that does
not divide 4096 ends in a partial cycle. Run each process separately.

```sh
widths=2,4,6,8,10,12,16,20,24,28,32,40,48,56,64,80,96,128,192,256,384,512,768,1024,1536,2048,4096
python3 generate.py --variants indirect-grow,loop --handlers "$widths" --wasm-as /path/to/wasm-as
node bench-node.mjs --n=1048576 --warmups=5 --repeats=7 --patterns=cycle,random,hot8,skew
python3 bench-chrome.py --handlers "$widths" --n 1048576 --warmups 5 --repeats 7 --patterns cycle,random,hot8,skew
```

### Extracted AArch64 integer handlers

From this directory, supply a published Browser native Wasm and its
matching unstripped function index map (`index:demangled name`).
The extractor uses WABT's `wasm-objdump`. It recognizes the current
four-argument ABI, type index 0 and 12-byte single-op fallthrough.
It skips calls, branches out of the function, and multi-slot handlers.
The optional `--hist counts.json` accepts a map of original function
table slots to sampled frequencies from **the same publish**. It sorts
cases by frequency and adds independent weighted draws. Omit it to
use slot order and skip the weighted pattern.

```sh
python3 families/extract.py "$wasm" "$symbols" shared/real --hist counts.json
node families/sweep.mjs shared/real
python3 bench-chrome.py --families --dir shared/real --n 524288 --warmups 4 --repeats 7 --tag real
python3 families/extract.py "$wasm" "$symbols" shared/wide --hist counts.json --repeat \
  --widths 1536,1664,1792,1920,2048,2176,2304,2560
node --no-liftoff families/sweep.mjs shared/wide
python3 bench-chrome.py --mode optimized --families --dir shared/wide --n 524288 --warmups 4 --repeats 7 --tag wide
```

The `indirect` case dispatches between separate functions. The `dense`
loop uses the ID in each slot directly. The `tag` loop first looks it up
in a byte array and masks off a reserved bit, limiting it to 127 cases.
Both loops include a sentinel exit in addition to the requested width.
`--repeat` copies kernels into extra cases and functions beyond the
available set. The weighted distribution assigns copies zero probability.

Each timed sample runs 32 passes over 16,384 slots by default. The driver
rotates variant order and checks the end pointer, NZCV and state memory
against the indirect version after each sample. The operands are seeded
synthetic data. Results measure a long uninterrupted stream. Whole-block
coverage, entry/exit costs for short blocks and Android FPS require
separate measurements. See the [results](../../../docs/browser-dispatch-study.md#dispatch-width-sweep).

### Validate the release dispatch loop

Release Browser SMP publishes use the checked-in
[handler profile](../../../Podish.Browser/scripts/dispatch_profile.json).
The 768-slot window ends at the last test-bit branch. Only the
fallthrough of a conditional handler loops. Taken branches retain
their original target entry, budget accounting and slow resolver.
Guard misses resume the switch.

Use the unmodified linked Wasm and its matching symbol map for the
differential test. The production transform runs once during publish.
For a control publish, pass `--no-guarded-dispatch` to the shared
toolchain. Use separate local origins and fresh profiles for each run.

```sh
python3 families/test_static_dispatch.py "$wasm" "$symbols"
python3 ../smp/android_boot.py "$site/wwwroot" "$image" "$trial" --settings --cpu-profile scroll --trace-stalls
python3 ../smp/drag_report.py "$trial" --group profile --symbols "$published_symbols"
```

The test checks mixed integer traces and the decoded slot passed to a
stub on TLB miss. For historical Settings traces containing batched
`FAMS` records, `python3 families/trace_counts.py "$sample_trace" "$training"`
produces the optional slot histogram used by the width benchmarks.
It counts decoded slots, including those after a taken branch. Check
the slot-to-symbol mapping before using a trace from another link.

The Node differential test exercises the build's conditional handlers
with all NZCV patterns, both register values, valid and invalid links
and positive and negative budgets. It redirects the three-argument
slow resolver to a test sentinel. A valid target has a deliberately
different header entry and first slot to detect accidental redispatch.
The integer traces exercise guard hits and misses, including a jump
across more than 127 cases.

### Inspect ARM64 host dispatch

Use the mac-arm64 release d8 15.8.62 shell with its snapshot files and
Python Capstone 5.0.7. The script reads the shell's serialized code for
the linked module. Use only your local build, since warmup instantiates it.
The two commands below reproduce the forced and single-slot feedback
experiments for the AArch64 Android boot cache build. Slot 8310 is a
trained scalar handler in this link. Check the slot before changing builds.

```sh
python3 host_arm64.py "$D8" "$guarded_wasm" "$guarded_symbols" forced.s
python3 host_arm64.py "$D8" "$guarded_wasm" "$guarded_symbols" warm.s --warm-slot 8310
```

The tool checks the internal cache layout, prologue and relative jump table.
External calls can contain relocation placeholders. The function-relative
branches and table offsets are useful for inspecting dispatch. Use Chrome's
`--js-flags="--trace-wasm-compilation-times --print-wasm-code-function-index=15671"`
on a separate guest run to compare tiers. Read the current index from
`StaticHandlerDispatch` in the guarded symbols file.

### Compare linked scalar loops

Use the same unguarded AArch64 Android boot-cache link for both inputs.
Run the emitter from commit `4977e9dd` and the candidate emitter separately
on the original module and symbol map. Pass the resulting guarded Wasm
files in the desired column order.

```sh
"$D8" --wasm-sync-tier-up linked_scalar.js -- "$baseline" "$candidate"
```

The fixture contains 55 single-slot integer IDs and counts from this
Settings link. Check their identities and 12-byte fallthroughs before
using a different link. The script checks that all 55 table entries alias
the dispatch loop. It runs 64 passes over 16,384 slots per sample with
six warmup rounds and 21 measured rounds, rotating module order. It checks
the sentinel pointer, flags and registers after each batch. Each JSON line
contains median nanoseconds per slot and individual timings. The weighted
stream samples the histogram independently. The pair stream alternates
8310 and 9036 to exercise a trained guard. Neither models a full guest.

### Compare Android JIT thresholds

Use one AArch64 SMP release with WebGPU, the Android boot cache and a
matching native symbol map. The site directory must contain `wwwroot`
including the ANGLE assets. For local tests only, `threshold_site.py`
copies the site and edits the device policy embedded in Podish.Core.
It pads shorter numbers outside the JSON string to preserve Webcil
offsets, updates the loader hash and rewrites both compressed variants.
Asset names stay fixed. Use a fresh Chrome profile and HTTP origin for
each run. Do not deploy the patched sites.

From this directory, set `site`, `image`, `symbols` and a fresh output
directory `out`. The official default site serves as the 2048 control.

```sh
mkdir -p "$out"
for n in 2048 1024 512 256; do
    trial="$site"
    if [ "$n" != 2048 ]; then
        trial="$out/site$n"
        python3 threshold_site.py "$site" "$trial" "$n"
    fi
    python3 ../smp/android_boot.py "$trial/wwwroot" "$image" "$out/r$n" \
        --settings --cpu-profile scroll --trace-stalls
done
python3 threshold_report.py "$symbols" "$out/r2048" "$out/r1024" \
    "$out/r512" "$out/r256" > "$out/thresholds.csv"
```

The report compares the Chrome version, native Wasm filename, image,
config and query across the supplied runs. It uses eight regular drags
for FPS and frame intervals, and six additional drags for CPU samples.
Emitter and installer times include their callees on both vCPU workers.
The installer also instantiates cached modules. Neither measurement
captures background V8 compilation. Compilation, reuse and eviction
counts cover the full run through shutdown.

To vary per-vCPU JIT capacity as well, use a build with configurable
Browser SMP lane slots. The Android preset supplies `WasmJitBatch=1`.
The local copy must have enough decimal digits for each replacement.
For example, the four-digit Android policy accepts all of these cases.

```sh
for slots in 1024 2048 4096 8192; do
    for hot in 2048 1024; do
        case_id="s${slots}h${hot}"
        trial="$out/site-$case_id"
        python3 threshold_site.py "$site" "$trial" "$hot" --slots "$slots"
        python3 ../smp/android_boot.py "$trial/wwwroot" "$image" "$out/$case_id" \
            --settings --cpu-profile scroll --trace-stalls
    done
done
python3 threshold_report.py "$symbols" "$out"/s[0-9]*h[0-9]* > "$out/capacity.csv"
```

The directory name identifies the policy in the CSV. Keep instrumented
diagnostic builds in a separate report.
