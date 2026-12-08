// A scalar, non-reentrant standalone Wasm module: no managed runtime, guest
// memory, C heap, or shadow-stack locals need to survive any host call.
__attribute__((import_module("env"), import_name("step"))) extern int step(int i);

__attribute__((export_name("run"))) int run(int n) {
    int sum = 0;
    for (int i = 0; i < n; ++i)
        sum += step(i);
    return sum;
}
