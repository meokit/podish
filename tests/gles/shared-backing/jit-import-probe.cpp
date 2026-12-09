// Standalone diagnostic: exercise the exact current AArch64 JIT serializer
// on a synthetic scalar load, never a Guest/host address.
#include "jit/wasm_builder.h"
#include <fstream>

int main(int argc, char** argv) {
    if (argc != 2)
        return 2;
    fiberish::wasm_jit::WasmCodeEmitter emitter;
    emitter.ResetAll(fiberish::wasm_jit::kArmHandlerParamCount);
    emitter.LocalGet(0);
    emitter.I32Load();
    emitter.I64ExtendI32U();
    const auto code = emitter.BuildArmModule("owned_test_word");
    std::ofstream out(argv[1], std::ios::binary);
    out.write(reinterpret_cast<const char*>(code.data()), code.size());
    return out ? 0 : 1;
}
