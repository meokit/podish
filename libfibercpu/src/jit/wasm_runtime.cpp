#include "jit/wasm_runtime.h"

#include <emscripten/em_js.h>

namespace fiberish {

// ============================================================================
// JS / WebAssembly Runtime Bridge (CoreCLR-compatible wasmTable + wasmMemory)
// ============================================================================

// clang-format off
EM_JS(int, fiber_wasm_table_pool_grow_js, (int pool_size), {
    var tbl = (typeof wasmTable !== 'undefined')
                  ? wasmTable
                  : (typeof __indirect_function_table !== 'undefined' ? __indirect_function_table : null);
    if (!tbl || typeof wasmMemory === 'undefined') return -1;
    try {
        return tbl.grow(pool_size);
    } catch (e) {
        console.error('[WasmJIT] table.grow failed:', e);
        return -1;
    }
});

EM_JS(int, fiber_wasm_compile_and_install_js,
      (int table_slot, const uint8_t* ptr, int len, int read_slow_idx, int write_slow_idx), {
          var tbl = (typeof wasmTable !== 'undefined')
                        ? wasmTable
                        : (typeof __indirect_function_table !== 'undefined' ? __indirect_function_table : null);
          if (!tbl || typeof wasmMemory === 'undefined') return 0;
          try {
              var bytes = (typeof SharedArrayBuffer !== 'undefined' && HEAPU8.buffer instanceof SharedArrayBuffer)
                              ? HEAPU8.slice(ptr, ptr + len)
                              : HEAPU8.subarray(ptr, ptr + len);
              var mod = new WebAssembly.Module(bytes);
              var imports = {
                  env : {
                      memory : wasmMemory,
                      __indirect_function_table : tbl,
                  }
              };
              if (read_slow_idx >= 0) imports.env.read_slow = tbl.get(read_slow_idx);
              if (write_slow_idx >= 0) imports.env.write_slow = tbl.get(write_slow_idx);
              var inst = new WebAssembly.Instance(mod, imports);
              tbl.set(table_slot, inst.exports.f);
              return 1;
          } catch (e) {
              console.error('[WasmJIT] compile/instantiate failed (len=' + len + '):', e);
              return 0;
          }
      });

EM_JS(void, fiber_wasm_table_clear_slot_js, (int table_slot), {
    var tbl = (typeof wasmTable !== 'undefined')
                  ? wasmTable
                  : (typeof __indirect_function_table !== 'undefined' ? __indirect_function_table : null);
    if (tbl) tbl.set(table_slot, null);
});

EM_JS(double, fiber_wasm_now_ms_js, (),
      { return (typeof performance !== 'undefined' && performance.now) ? performance.now() : Date.now(); });
// clang-format on

int fiber_wasm_table_pool_grow(int pool_size) { return fiber_wasm_table_pool_grow_js(pool_size); }

int fiber_wasm_compile_and_install(int table_slot, const uint8_t* bytes, int size, int read_slow_idx,
                                   int write_slow_idx) {
    return fiber_wasm_compile_and_install_js(table_slot, bytes, size, read_slow_idx, write_slow_idx);
}

void fiber_wasm_table_clear_slot(int table_slot) { fiber_wasm_table_clear_slot_js(table_slot); }

double fiber_wasm_now_ms() { return fiber_wasm_now_ms_js(); }

}  // namespace fiberish
