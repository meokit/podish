#pragma once

#include <cstdint>

namespace fiberish {

extern "C" {
int fiber_wasm_table_pool_grow(int pool_size);
int fiber_wasm_compile_and_install(int table_slot, const uint8_t* bytes, int size, int read_slow_idx = -1,
                                   int write_slow_idx = -1);
void fiber_wasm_table_clear_slot(int table_slot);
double fiber_wasm_now_ms();
}

}  // namespace fiberish
