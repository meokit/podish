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

### Static dispatch in Android

Release Browser SMP publishes now include the guarded loop by default.
For the local comparisons below, create the original publish with
`--no-guarded-dispatch`. Use its original symbol map, and do not apply
the transform twice. The standalone tool modifies a copy of that publish.
It requires Node with Wasm tail calls, WABT and the Python Brotli module.
Use the same published site and function symbols for both commands.
The site directory contains `wwwroot`. Use fresh local server origins
and browser profiles for the two builds because the asset names stay
the same. The output is for local benchmarks only.

```sh
python3 families/test_static_dispatch.py "$wasm" "$symbols"
python3 families/static_dispatch.py "$site" "$symbols" "$out" --width 256
python3 ../smp/android_boot.py "$site/wwwroot" "$image" "$baseline" --settings --cpu-profile scroll --trace-stalls
python3 ../smp/android_boot.py "$out/site/wwwroot" "$image" "$trial" --settings --cpu-profile scroll --trace-stalls
python3 ../smp/drag_report.py "$trial" --group profile --symbols "$out/native.symbols"
```

The decoder already stores a function table index in each slot. The
generator uses the last matching scalar ADD family as the window start
for this build. It appends one function to the native module and changes
only eligible element entries to point to that function. The loop reads
the original slot index, subtracts the base and executes a br_table.
Holes and out-of-range targets dispatch through the original table.
The next eligible handler can re-enter even inside a mixed block.
Memory misses keep their direct return call to MemoryOpGeneric. The
JIT, decoded layout and block entry selection are unchanged.

This prototype depends on the specific release ABI, symbol names,
table layout and WABT disassembly. Check the printed base and member
count when changing builds. Each matching table entry must run with
the current pointer addressing its own decoded slot. The Node test
checks mixed integer traces and the slot passed to a stub on TLB
miss. The latter uses this build's State layout. Validate Android
separately for actual memory operations and JIT promotion.

### Profile-guided branch experiment

Use a Settings sampling trace with batched `FAMS` lines in console.log
and the drag windows in result.json. The ordinary benchmark does not
produce these training records. Each record holds a lane, block size
and the sequence of handler table slots. The collector uses the batch
timestamp and counts all decoded slots, even beyond a taken branch.
Check the slot-to-symbol mapping against the target publish before
reusing a trace. A histogram is optional for the branch transform.

```sh
python3 families/trace_counts.py "$sample_trace" "$training"
python3 families/static_dispatch.py "$site" "$symbols" "$branch_out" \
    --branches --width 768 --hist "$training/counts.json"
python3 families/static_dispatch.py "$site" "$symbols" "$prediction_out" \
    --branches --width 768 --hist "$training/counts.json" --pairs "$training/pairs.json"
```

The branch window ends at the last test-bit branch. The histogram
filter admits IDs seen at least 30 times. A conditional handler must
have the exact 24-byte fallthrough suffix expected by this build.
Only that continuation can loop. A taken branch retains its original
target entry call, budget accounting and slow resolver. B and BR
remain in the table and can be called directly from the switch.

The optional pair experiment selects one successor per source, requiring
200 occurrences and 60% of its observations including block exits. It
reorders cases to support forward jumps and skips backward edges. The
guard compares the ID loaded by the original handler with the predicted
ID before branching to that case. A miss resumes the switch.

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
