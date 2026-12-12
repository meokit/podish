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
