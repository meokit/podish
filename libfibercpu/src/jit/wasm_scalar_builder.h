#pragma once

#include "i386/ops/builder_shift.h"
#include "jit/wasm_builder.h"

namespace fiberish::wasm_jit {

struct WasmScalarBuilder {
    static auto U32(uint32_t value) {
        return [=](WasmCodeEmitter& w) { w.I32ConstU(value); };
    }
    static auto Local(uint32_t slot) {
        return [=](WasmCodeEmitter& w) { w.LocalGet(slot); };
    }

    template <auto emit, class Left, class Right>
    static auto Binary(Left left, Right right) {
        return [=](WasmCodeEmitter& w) {
            left(w);
            right(w);
            (w.*emit)();
        };
    }

    static auto And(auto a, auto b) { return Binary<&WasmCodeEmitter::I32And>(a, b); }
    static auto Or(auto a, auto b) { return Binary<&WasmCodeEmitter::I32Or>(a, b); }
    static auto Xor(auto a, auto b) { return Binary<&WasmCodeEmitter::I32Xor>(a, b); }
    static auto Sub(auto a, auto b) { return Binary<&WasmCodeEmitter::I32Sub>(a, b); }
    static auto Shl(auto a, auto b) { return Binary<&WasmCodeEmitter::I32Shl>(a, b); }
    static auto Shr(auto a, auto b) { return Binary<&WasmCodeEmitter::I32ShrU>(a, b); }
    static auto Sar(auto a, auto b) { return Binary<&WasmCodeEmitter::I32ShrS>(a, b); }
    static auto LessEqual(auto a, auto b) { return Binary<&WasmCodeEmitter::I32LeU>(a, b); }

    static auto Choose(auto condition, auto yes, auto no) {
        return [=](WasmCodeEmitter& w) {
            yes(w);
            no(w);
            condition(w);
            w.Select();
        };
    }

    static auto Truncate(auto value, unsigned width) {
        return [=](WasmCodeEmitter& w) {
            value(w);
            if (width != 32) {
                w.I32ConstU(i386::builder::ShiftMask(width));
                w.I32And();
            }
        };
    }

    static auto SignExtend(auto value, unsigned width) {
        return [=](WasmCodeEmitter& w) {
            value(w);
            if (width == 8) w.I32Extend8S();
            if (width == 16) w.I32Extend16S();
        };
    }

    static auto RotateLeft(auto value, auto count, auto complement, unsigned width) {
        return [=](WasmCodeEmitter& w) {
            if (width == 32) {
                Binary<&WasmCodeEmitter::I32Rotl>(value, count)(w);
            } else {
                Truncate(Binary<&WasmCodeEmitter::I32Or>(Shl(value, count), Shr(value, complement)), width)(w);
            }
        };
    }

    static auto RotateRight(auto value, auto count, auto complement, unsigned width) {
        return [=](WasmCodeEmitter& w) {
            if (width == 32) {
                Binary<&WasmCodeEmitter::I32Rotr>(value, count)(w);
            } else {
                Truncate(Binary<&WasmCodeEmitter::I32Or>(Shr(value, count), Shl(value, complement)), width)(w);
            }
        };
    }
};

}  // namespace fiberish::wasm_jit
