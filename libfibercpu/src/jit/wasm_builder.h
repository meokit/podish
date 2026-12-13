#pragma once

#include <array>
#include <cassert>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <span>
#include <string_view>
#include <utility>
#include <vector>

namespace fiberish::wasm_jit {

// The high byte holds the optional opcode prefix, and the remaining bits
// hold the opcode or the LEB128 subopcode.
inline constexpr unsigned kOpcodePrefixShift = 24;
enum class Opcode : uint32_t {
#define WABT_OPCODE(result, arg1, arg2, arg3, width, prefix, code, name, text, decomp) \
    name = (uint32_t{prefix} << kOpcodePrefixShift) | uint32_t{code},
#include "3rdparty/wabt/opcode.def"
#undef WABT_OPCODE
};

enum class ValType : uint8_t {
    Void = 0x40,
    I32 = 0x7F,
    I64 = 0x7E,
    F32 = 0x7D,
    F64 = 0x7C,
    V128 = 0x7B,
    FuncRef = 0x70,
};

enum class SectionId : uint8_t { Custom = 0, Type = 1, Import = 2, Function = 3, Export = 7, Element = 9, Code = 10 };
enum class ExternalKind : uint8_t { Function = 0, Table = 1, Memory = 2, Global = 3 };
enum class TypeForm : uint8_t { Function = 0x60 };
enum class LimitsFlags : uint8_t { MinOnly = 0, SharedMinMax = 3 };
enum class NameSubsection : uint8_t { Function = 1 };

inline constexpr uint32_t kHandlerTypeIndex = 0;
inline constexpr uint32_t kDispatchTableIndex = 0;
inline constexpr uint32_t kIA32ReadSlowFunctionIndex = 0;
inline constexpr uint32_t kIA32WriteSlowFunctionIndex = 1;
inline constexpr uint32_t kIA32HandlerParamCount = 7;
inline constexpr uint32_t kArmHandlerParamCount = 4;

struct ByteBuf {
    std::vector<uint8_t> data;

    void Reserve(size_t n) { data.reserve(n); }
    void Clear() { data.clear(); }
    size_t Size() const { return data.size(); }

    void Byte(uint8_t b) { data.push_back(b); }

    void Bytes(const uint8_t* ptr, size_t n) { data.insert(data.end(), ptr, ptr + n); }

    void Op(Opcode opcode) {
        const auto encoding = static_cast<uint32_t>(opcode);
        const auto prefix = static_cast<uint8_t>(encoding >> kOpcodePrefixShift);
        if (prefix) {
            Byte(prefix);
            U32(encoding & ((uint32_t{1} << kOpcodePrefixShift) - 1));
        } else {
            Byte(static_cast<uint8_t>(encoding));
        }
    }

    void U32(uint32_t v) {
        do {
            uint8_t b = static_cast<uint8_t>(v & 0x7Fu);
            v >>= 7;
            if (v != 0) b |= 0x80u;
            data.push_back(b);
        } while (v != 0);
    }

    void S32(int32_t v) {
        for (;;) {
            uint8_t b = static_cast<uint8_t>(v & 0x7F);
            v >>= 7;
            const bool done = (v == 0 && (b & 0x40) == 0) || (v == -1 && (b & 0x40) != 0);
            if (!done) b |= 0x80u;
            data.push_back(b);
            if (done) break;
        }
    }

    void S64(int64_t v) {
        for (;;) {
            uint8_t b = static_cast<uint8_t>(v & 0x7F);
            v >>= 7;
            const bool done = (v == 0 && (b & 0x40) == 0) || (v == -1 && (b & 0x40) != 0);
            if (!done) b |= 0x80u;
            data.push_back(b);
            if (done) break;
        }
    }

    void Str(std::string_view s) {
        U32(static_cast<uint32_t>(s.size()));
        Bytes(reinterpret_cast<const uint8_t*>(s.data()), s.size());
    }

    void Section(SectionId id, const ByteBuf& payload) {
        Byte(static_cast<uint8_t>(id));
        U32(static_cast<uint32_t>(payload.Size()));
        Bytes(payload.data.data(), payload.Size());
    }
};

class WasmCodeEmitter {
public:
    WasmCodeEmitter() { code_.Reserve(512); }

    void Reset(uint32_t num_params) {
        code_.Clear();
        num_params_ = num_params;
        i32_locals_ = 0;
        i64_locals_ = 0;
    }

    // Locals are laid out as: [params: 0..num_params-1], [i32 locals], [i64 locals].
    // Allocate all i32 locals before finalizing, or allocate by fixed layout:
    // We store i32 locals first and i64 locals second; indices for i64 locals are
    // assigned only after all i32 locals are allocated, OR we use separate groups.
    // Even simpler: allow arbitrary interleaved AddLocal(ValType) and RLE-encode
    // them in the Code section header!
    uint32_t AddLocal(ValType type) {
        const uint32_t idx = num_params_ + static_cast<uint32_t>(local_types_.size());
        local_types_.push_back(type);
        return idx;
    }

    void ResetAll(uint32_t num_params) {
        code_.Clear();
        local_types_.clear();
        num_params_ = num_params;
    }

    const ByteBuf& Code() const { return code_; }
    const std::vector<ValType>& LocalTypes() const { return local_types_; }

    // Control flow
    void Unreachable() { code_.Op(Opcode::Unreachable); }
    void Nop() { code_.Op(Opcode::Nop); }
    void Block(ValType bt = ValType::Void) {
        code_.Op(Opcode::Block);
        code_.Byte(static_cast<uint8_t>(bt));
    }
    void Loop(ValType bt = ValType::Void) {
        code_.Op(Opcode::Loop);
        code_.Byte(static_cast<uint8_t>(bt));
    }
    void If(ValType bt = ValType::Void) {
        code_.Op(Opcode::If);
        code_.Byte(static_cast<uint8_t>(bt));
    }
    void Else() { code_.Op(Opcode::Else); }
    void End() { code_.Op(Opcode::End); }
    void Br(uint32_t depth) {
        code_.Op(Opcode::Br);
        code_.U32(depth);
    }
    void BrIf(uint32_t depth) {
        code_.Op(Opcode::BrIf);
        code_.U32(depth);
    }
    void BrTable(std::span<const uint32_t> depths, uint32_t fallback) {
        code_.Op(Opcode::BrTable);
        code_.U32(static_cast<uint32_t>(depths.size()));
        for (auto depth : depths) code_.U32(depth);
        code_.U32(fallback);
    }
    void Return() { code_.Op(Opcode::Return); }
    void Call(uint32_t func_idx) {
        code_.Op(Opcode::Call);
        code_.U32(func_idx);
    }
    void CallIndirect(uint32_t type_idx, uint32_t table_idx = kDispatchTableIndex) {
        code_.Op(Opcode::CallIndirect);
        code_.U32(type_idx);
        code_.U32(table_idx);
    }
    void ReturnCall(uint32_t func_idx) {
        code_.Op(Opcode::ReturnCall);
        code_.U32(func_idx);
    }
    void ReturnCallIndirect(uint32_t type_idx, uint32_t table_idx = kDispatchTableIndex) {
        code_.Op(Opcode::ReturnCallIndirect);
        code_.U32(type_idx);
        code_.U32(table_idx);
    }

    // Parametric
    void Drop() { code_.Op(Opcode::Drop); }
    void Select() { code_.Op(Opcode::Select); }

    // Locals
    void LocalGet(uint32_t idx) {
        code_.Op(Opcode::LocalGet);
        code_.U32(idx);
    }
    void LocalSet(uint32_t idx) {
        code_.Op(Opcode::LocalSet);
        code_.U32(idx);
    }
    void LocalTee(uint32_t idx) {
        code_.Op(Opcode::LocalTee);
        code_.U32(idx);
    }

    void AtomicCompareExchange32() { MemOp(Opcode::I32AtomicRmwCmpxchg, 2, 0); }

    // Integer atomic loads/stores. Subword loads zero-extend to i32.
    void AtomicMemory(unsigned bytes, bool store, uint32_t offset) {
        switch (bytes) {
            case 1:
                return MemOp(store ? Opcode::I32AtomicStore8 : Opcode::I32AtomicLoad8U, 0, offset);
            case 2:
                return MemOp(store ? Opcode::I32AtomicStore16 : Opcode::I32AtomicLoad16U, 1, offset);
            case 4:
                return MemOp(store ? Opcode::I32AtomicStore : Opcode::I32AtomicLoad, 2, offset);
            case 8:
                return MemOp(store ? Opcode::I64AtomicStore : Opcode::I64AtomicLoad, 3, offset);
            default:
                assert(false && "Unsupported Wasm atomic width");
        }
    }

    // Memory (align is log2(alignment): 0=1B, 1=2B, 2=4B, 3=8B, 4=16B)
    void I32Load(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::I32Load, align, offset); }
    void I64Load(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::I64Load, align, offset); }
    void F32Load(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::F32Load, align, offset); }
    void F64Load(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::F64Load, align, offset); }
    void I32Load8S(uint32_t offset = 0) { MemOp(Opcode::I32Load8S, 0, offset); }
    void I32Load8U(uint32_t offset = 0) { MemOp(Opcode::I32Load8U, 0, offset); }
    void I32Load16S(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::I32Load16S, align, offset); }
    void I32Load16U(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::I32Load16U, align, offset); }
    void I32Store(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::I32Store, align, offset); }
    void I64Store(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::I64Store, align, offset); }
    void F32Store(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::F32Store, align, offset); }
    void F64Store(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::F64Store, align, offset); }
    void I32Store8(uint32_t offset = 0) { MemOp(Opcode::I32Store8, 0, offset); }
    void I32Store16(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::I32Store16, align, offset); }

    // Constants
    void I32Const(int32_t v) {
        code_.Op(Opcode::I32Const);
        code_.S32(v);
    }
    void I32ConstU(uint32_t v) { I32Const(static_cast<int32_t>(v)); }
    void I64Const(int64_t v) {
        code_.Op(Opcode::I64Const);
        code_.S64(v);
    }
    void I64ConstU(uint64_t v) { I64Const(static_cast<int64_t>(v)); }
    void F32Const(float v) {
        code_.Op(Opcode::F32Const);
        uint8_t bytes[4];
        std::memcpy(bytes, &v, 4);
        code_.Bytes(bytes, 4);
    }
    void F64Const(double v) {
        code_.Op(Opcode::F64Const);
        uint8_t bytes[8];
        std::memcpy(bytes, &v, 8);
        code_.Bytes(bytes, 8);
    }

    // i32 comparisons
    void I32Eqz() { code_.Op(Opcode::I32Eqz); }
    void I32Eq() { code_.Op(Opcode::I32Eq); }
    void I32Ne() { code_.Op(Opcode::I32Ne); }
    void I32LtS() { code_.Op(Opcode::I32LtS); }
    void I32LtU() { code_.Op(Opcode::I32LtU); }
    void I32GtS() { code_.Op(Opcode::I32GtS); }
    void I32GtU() { code_.Op(Opcode::I32GtU); }
    void I32LeS() { code_.Op(Opcode::I32LeS); }
    void I32LeU() { code_.Op(Opcode::I32LeU); }
    void I32GeS() { code_.Op(Opcode::I32GeS); }
    void I32GeU() { code_.Op(Opcode::I32GeU); }

    // i64 comparisons
    void I64Eqz() { code_.Op(Opcode::I64Eqz); }
    void I64Eq() { code_.Op(Opcode::I64Eq); }
    void I64Ne() { code_.Op(Opcode::I64Ne); }
    void I64LtS() { code_.Op(Opcode::I64LtS); }
    void I64LtU() { code_.Op(Opcode::I64LtU); }
    void I64GtS() { code_.Op(Opcode::I64GtS); }
    void I64GtU() { code_.Op(Opcode::I64GtU); }
    void I64LeS() { code_.Op(Opcode::I64LeS); }
    void I64LeU() { code_.Op(Opcode::I64LeU); }
    void I64GeS() { code_.Op(Opcode::I64GeS); }
    void I64GeU() { code_.Op(Opcode::I64GeU); }

    // f32 comparisons
    void F32Eq() { code_.Op(Opcode::F32Eq); }
    void F32Ne() { code_.Op(Opcode::F32Ne); }
    void F32Lt() { code_.Op(Opcode::F32Lt); }
    void F32Gt() { code_.Op(Opcode::F32Gt); }
    void F32Le() { code_.Op(Opcode::F32Le); }
    void F32Ge() { code_.Op(Opcode::F32Ge); }

    // f64 comparisons
    void F64Eq() { code_.Op(Opcode::F64Eq); }
    void F64Ne() { code_.Op(Opcode::F64Ne); }
    void F64Lt() { code_.Op(Opcode::F64Lt); }
    void F64Gt() { code_.Op(Opcode::F64Gt); }
    void F64Le() { code_.Op(Opcode::F64Le); }
    void F64Ge() { code_.Op(Opcode::F64Ge); }

    // i32 arithmetic & bitwise
    void I32Clz() { code_.Op(Opcode::I32Clz); }
    void I32Ctz() { code_.Op(Opcode::I32Ctz); }
    void I32Popcnt() { code_.Op(Opcode::I32Popcnt); }
    void I32Add() { code_.Op(Opcode::I32Add); }
    void I32Sub() { code_.Op(Opcode::I32Sub); }
    void I32Mul() { code_.Op(Opcode::I32Mul); }
    void I32And() { code_.Op(Opcode::I32And); }
    void I32Or() { code_.Op(Opcode::I32Or); }
    void I32Xor() { code_.Op(Opcode::I32Xor); }
    void I32Shl() { code_.Op(Opcode::I32Shl); }
    void I32ShrS() { code_.Op(Opcode::I32ShrS); }
    void I32ShrU() { code_.Op(Opcode::I32ShrU); }
    void I32Rotl() { code_.Op(Opcode::I32Rotl); }
    void I32Rotr() { code_.Op(Opcode::I32Rotr); }

    // i64 arithmetic & bitwise
    void I64Clz() { code_.Op(Opcode::I64Clz); }
    void I64Add() { code_.Op(Opcode::I64Add); }
    void I64Sub() { code_.Op(Opcode::I64Sub); }
    void I64Mul() { code_.Op(Opcode::I64Mul); }
    void I64DivS() { code_.Op(Opcode::I64DivS); }
    void I64DivU() { code_.Op(Opcode::I64DivU); }
    void I64And() { code_.Op(Opcode::I64And); }
    void I64Or() { code_.Op(Opcode::I64Or); }
    void I64Xor() { code_.Op(Opcode::I64Xor); }
    void I64Shl() { code_.Op(Opcode::I64Shl); }
    void I64ShrS() { code_.Op(Opcode::I64ShrS); }
    void I64ShrU() { code_.Op(Opcode::I64ShrU); }
    void I64Rotr() { code_.Op(Opcode::I64Rotr); }

    // f32 arithmetic
    void F32Abs() { code_.Op(Opcode::F32Abs); }
    void F32Neg() { code_.Op(Opcode::F32Neg); }
    void F32Nearest() { code_.Op(Opcode::F32Nearest); }
    void F32Sqrt() { code_.Op(Opcode::F32Sqrt); }
    void F32Add() { code_.Op(Opcode::F32Add); }
    void F32Sub() { code_.Op(Opcode::F32Sub); }
    void F32Mul() { code_.Op(Opcode::F32Mul); }
    void F32Div() { code_.Op(Opcode::F32Div); }
    void F32Min() { code_.Op(Opcode::F32Min); }
    void F32Max() { code_.Op(Opcode::F32Max); }

    // f64 arithmetic
    void F64Abs() { code_.Op(Opcode::F64Abs); }
    void F64Neg() { code_.Op(Opcode::F64Neg); }
    void F64Nearest() { code_.Op(Opcode::F64Nearest); }
    void F64Sqrt() { code_.Op(Opcode::F64Sqrt); }
    void F64Add() { code_.Op(Opcode::F64Add); }
    void F64Sub() { code_.Op(Opcode::F64Sub); }
    void F64Mul() { code_.Op(Opcode::F64Mul); }
    void F64Div() { code_.Op(Opcode::F64Div); }
    void F64Min() { code_.Op(Opcode::F64Min); }
    void F64Max() { code_.Op(Opcode::F64Max); }

    // Conversions, reinterprets & sign extension
    void I32WrapI64() { code_.Op(Opcode::I32WrapI64); }
    void I64ExtendI32S() { code_.Op(Opcode::I64ExtendI32S); }
    void I64ExtendI32U() { code_.Op(Opcode::I64ExtendI32U); }
    void F32ConvertI32S() { code_.Op(Opcode::F32ConvertI32S); }
    void F32DemoteF64() { code_.Op(Opcode::F32DemoteF64); }
    void F64ConvertI32S() { code_.Op(Opcode::F64ConvertI32S); }
    void F64PromoteF32() { code_.Op(Opcode::F64PromoteF32); }
    void I32ReinterpretF32() { code_.Op(Opcode::I32ReinterpretF32); }
    void I64ReinterpretF64() { code_.Op(Opcode::I64ReinterpretF64); }
    void F32ReinterpretI32() { code_.Op(Opcode::F32ReinterpretI32); }
    void F64ReinterpretI64() { code_.Op(Opcode::F64ReinterpretI64); }
    void I32Extend8S() { code_.Op(Opcode::I32Extend8S); }
    void I32Extend16S() { code_.Op(Opcode::I32Extend16S); }

    // Saturating float-to-int truncations
    void I32TruncSatF32S() { code_.Op(Opcode::I32TruncSatF32S); }
    void I32TruncSatF64S() { code_.Op(Opcode::I32TruncSatF64S); }

    // SIMD128
    void SimdOp(Opcode opcode) { code_.Op(opcode); }
    void SimdLaneOp(Opcode opcode, uint8_t lane) { LaneOp(opcode, lane); }
    void V128Load(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::V128Load, align, offset); }
    void V128Load64Splat(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::V128Load64Splat, align, offset); }
    void V128Store(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::V128Store, align, offset); }
    void V128Const(uint64_t lo, uint64_t hi) {
        code_.Op(Opcode::V128Const);
        for (unsigned i = 0; i < 64; i += 8) code_.Byte(lo >> i);
        for (unsigned i = 0; i < 64; i += 8) code_.Byte(hi >> i);
    }
    void V128ConstZero() { V128Const(0, 0); }
    void I8x16Shuffle(const uint8_t lanes[16]) {
        code_.Op(Opcode::I8X16Shuffle);
        code_.Bytes(lanes, 16);
    }
    void I32x4Splat() { code_.Op(Opcode::I32X4Splat); }
    void I64x2Splat() { code_.Op(Opcode::I64X2Splat); }
    void F32x4Splat() { code_.Op(Opcode::F32X4Splat); }
    void F64x2Splat() { code_.Op(Opcode::F64X2Splat); }

    void I32x4ExtractLane(uint8_t lane) { LaneOp(Opcode::I32X4ExtractLane, lane); }
    void I32x4ReplaceLane(uint8_t lane) { LaneOp(Opcode::I32X4ReplaceLane, lane); }
    void I64x2ExtractLane(uint8_t lane) { LaneOp(Opcode::I64X2ExtractLane, lane); }
    void I64x2ReplaceLane(uint8_t lane) { LaneOp(Opcode::I64X2ReplaceLane, lane); }
    void F32x4ExtractLane(uint8_t lane) { LaneOp(Opcode::F32X4ExtractLane, lane); }
    void F32x4ReplaceLane(uint8_t lane) { LaneOp(Opcode::F32X4ReplaceLane, lane); }
    void F64x2ExtractLane(uint8_t lane) { LaneOp(Opcode::F64X2ExtractLane, lane); }
    void F64x2ReplaceLane(uint8_t lane) { LaneOp(Opcode::F64X2ReplaceLane, lane); }

    void I8x16Eq() { code_.Op(Opcode::I8X16Eq); }
    void I8x16GtS() { code_.Op(Opcode::I8X16GtS); }
    void I16x8Eq() { code_.Op(Opcode::I16X8Eq); }
    void I16x8GtS() { code_.Op(Opcode::I16X8GtS); }
    void I32x4Eq() { code_.Op(Opcode::I32X4Eq); }
    void I32x4GtS() { code_.Op(Opcode::I32X4GtS); }

    void V128Not() { code_.Op(Opcode::V128Not); }
    void V128And() { code_.Op(Opcode::V128And); }
    void V128AndNot() { code_.Op(Opcode::V128Andnot); }  // a & ~b
    void V128Or() { code_.Op(Opcode::V128Or); }
    void V128Xor() { code_.Op(Opcode::V128Xor); }
    void V128Bitselect() { code_.Op(Opcode::V128BitSelect); }

    void V128Load8Lane(uint8_t lane, uint32_t offset = 0, uint32_t align = 0) {
        MemOp(Opcode::V128Load8Lane, align, offset);
        code_.Byte(lane);
    }
    void V128Load16Lane(uint8_t lane, uint32_t offset = 0, uint32_t align = 0) {
        MemOp(Opcode::V128Load16Lane, align, offset);
        code_.Byte(lane);
    }
    void V128Load32Lane(uint8_t lane, uint32_t offset = 0, uint32_t align = 0) {
        MemOp(Opcode::V128Load32Lane, align, offset);
        code_.Byte(lane);
    }
    void V128Load64Lane(uint8_t lane, uint32_t offset = 0, uint32_t align = 0) {
        MemOp(Opcode::V128Load64Lane, align, offset);
        code_.Byte(lane);
    }
    void V128Store8Lane(uint8_t lane, uint32_t offset = 0, uint32_t align = 0) {
        MemOp(Opcode::V128Store8Lane, align, offset);
        code_.Byte(lane);
    }
    void V128Store16Lane(uint8_t lane, uint32_t offset = 0, uint32_t align = 0) {
        MemOp(Opcode::V128Store16Lane, align, offset);
        code_.Byte(lane);
    }
    void V128Store32Lane(uint8_t lane, uint32_t offset = 0, uint32_t align = 0) {
        MemOp(Opcode::V128Store32Lane, align, offset);
        code_.Byte(lane);
    }
    void V128Store64Lane(uint8_t lane, uint32_t offset = 0, uint32_t align = 0) {
        MemOp(Opcode::V128Store64Lane, align, offset);
        code_.Byte(lane);
    }
    void V128Load32Zero(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::V128Load32Zero, align, offset); }
    void V128Load64Zero(uint32_t offset = 0, uint32_t align = 0) { MemOp(Opcode::V128Load64Zero, align, offset); }

    void F32x4DemoteF64x2Zero() { code_.Op(Opcode::F32X4DemoteF64X2Zero); }
    void F64x2PromoteLowF32x4() { code_.Op(Opcode::F64X2PromoteLowF32X4); }

    void I8x16Bitmask() { code_.Op(Opcode::I8X16Bitmask); }
    void I8x16Add() { code_.Op(Opcode::I8X16Add); }
    void I8x16Sub() { code_.Op(Opcode::I8X16Sub); }
    void I8x16MinU() { code_.Op(Opcode::I8X16MinU); }
    void I8x16MaxU() { code_.Op(Opcode::I8X16MaxU); }

    void I16x8Add() { code_.Op(Opcode::I16X8Add); }
    void I16x8Sub() { code_.Op(Opcode::I16X8Sub); }

    void I32x4Bitmask() { code_.Op(Opcode::I32X4Bitmask); }
    void I32x4Add() { code_.Op(Opcode::I32X4Add); }
    void I32x4Sub() { code_.Op(Opcode::I32X4Sub); }

    void I64x2Bitmask() { code_.Op(Opcode::I64X2Bitmask); }
    void I64x2Add() { code_.Op(Opcode::I64X2Add); }
    void I64x2Sub() { code_.Op(Opcode::I64X2Sub); }

    void F32x4Abs() { code_.Op(Opcode::F32X4Abs); }
    void F32x4Neg() { code_.Op(Opcode::F32X4Neg); }
    void F32x4Sqrt() { code_.Op(Opcode::F32X4Sqrt); }
    void F32x4Add() { code_.Op(Opcode::F32X4Add); }
    void F32x4Sub() { code_.Op(Opcode::F32X4Sub); }
    void F32x4Mul() { code_.Op(Opcode::F32X4Mul); }
    void F32x4Div() { code_.Op(Opcode::F32X4Div); }
    void F32x4Min() { code_.Op(Opcode::F32X4Min); }
    void F32x4Max() { code_.Op(Opcode::F32X4Max); }
    void F32x4Pmin() { code_.Op(Opcode::F32X4PMin); }  // (b < a) ? b : a
    void F32x4Pmax() { code_.Op(Opcode::F32X4PMax); }  // (a < b) ? b : a

    void F64x2Abs() { code_.Op(Opcode::F64X2Abs); }
    void F64x2Neg() { code_.Op(Opcode::F64X2Neg); }
    void F64x2Sqrt() { code_.Op(Opcode::F64X2Sqrt); }
    void F64x2Add() { code_.Op(Opcode::F64X2Add); }
    void F64x2Sub() { code_.Op(Opcode::F64X2Sub); }
    void F64x2Mul() { code_.Op(Opcode::F64X2Mul); }
    void F64x2Div() { code_.Op(Opcode::F64X2Div); }
    void F64x2Min() { code_.Op(Opcode::F64X2Min); }
    void F64x2Max() { code_.Op(Opcode::F64X2Max); }
    void F64x2Pmin() { code_.Op(Opcode::F64X2PMin); }  // (b < a) ? b : a
    void F64x2Pmax() { code_.Op(Opcode::F64X2PMax); }  // (a < b) ? b : a

    void F64x2ConvertLowI32x4S() { code_.Op(Opcode::F64X2ConvertLowI32X4S); }

    std::vector<uint8_t> BuildModule(std::string_view debug_func_name = {}) const {
        using enum ValType;
        static constexpr std::array<ValType, kIA32HandlerParamCount> handler{I32, I32, I64, I64, I64, I32, I64};
        static constexpr std::array read_slow{I32, I32, I32, I32};
        static constexpr std::array write_slow{I32, I32, I32, I32, I32};
        static constexpr std::array imports{
            FunctionImport{"read_slow", {read_slow, I64}},
            FunctionImport{"write_slow", {write_slow, I32}},
        };
        return SerializeModule(handler, imports, debug_func_name);
    }

    std::vector<uint8_t> BuildArmModule(std::string_view debug_func_name = {}) const {
        using enum ValType;
        static constexpr std::array<ValType, kArmHandlerParamCount> handler{I32, I32, I64, I32};
        return SerializeModule(handler, {}, debug_func_name);
    }

    static std::vector<uint8_t> BuildArmBatch(std::span<const WasmCodeEmitter> bodies) {
        using enum ValType;
        static constexpr std::array<ValType, kArmHandlerParamCount> handler{I32, I32, I64, I32};
        assert(!bodies.empty());
        return bodies.front().SerializeModule(handler, {}, {}, bodies.subspan(1), true);
    }

private:
    struct FunctionType {
        std::span<const ValType> params;
        ValType result;
    };

    struct FunctionImport {
        std::string_view field;
        FunctionType type;
    };

    static void WriteFunctionType(ByteBuf& out, const FunctionType& type) {
        out.Byte(static_cast<uint8_t>(TypeForm::Function));
        out.U32(static_cast<uint32_t>(type.params.size()));
        for (auto param : type.params) out.Byte(static_cast<uint8_t>(param));
        out.U32(1);  // One result.
        out.Byte(static_cast<uint8_t>(type.result));
    }

    static void WriteImport(ByteBuf& out, std::string_view field, ExternalKind kind) {
        out.Str("env");
        out.Str(field);
        out.Byte(static_cast<uint8_t>(kind));
    }

    std::vector<uint8_t> SerializeModule(std::span<const ValType> params,
                                         std::span<const FunctionImport> function_imports,
                                         std::string_view debug_func_name,
                                         std::span<const WasmCodeEmitter> additional = {}, bool batch = false) const {
        ByteBuf out;
        out.Reserve(code_.Size() + 160);

        static constexpr uint8_t kHeader[] = {0, 'a', 's', 'm', 1, 0, 0, 0};
        out.Bytes(kHeader, sizeof(kHeader));

        // The handler type precedes the function import types.
        const auto defined_func = static_cast<uint32_t>(function_imports.size());
        {
            ByteBuf sec;
            sec.U32(1 + defined_func);
            WriteFunctionType(sec, {params, ValType::I64});
            for (const auto& import : function_imports) WriteFunctionType(sec, import.type);
            out.Section(SectionId::Type, sec);
        }

        {
            ByteBuf sec;
            sec.U32(2 + defined_func + batch);
            WriteImport(sec, "memory", ExternalKind::Memory);
#if defined(__EMSCRIPTEN_PTHREADS__)
            // Shared wasm32 imports require a matching shared memory type
            // and a maximum. The owner may have a lower maximum.
            sec.Byte(static_cast<uint8_t>(LimitsFlags::SharedMinMax));
            sec.U32(1);
            sec.U32(65536);
#else
            sec.Byte(static_cast<uint8_t>(LimitsFlags::MinOnly));
            sec.U32(1);
#endif

            WriteImport(sec, "__indirect_function_table", ExternalKind::Table);
            sec.Byte(static_cast<uint8_t>(ValType::FuncRef));
            sec.Byte(static_cast<uint8_t>(LimitsFlags::MinOnly));
            sec.U32(0);

            for (uint32_t i = 0; i < defined_func; ++i) {
                WriteImport(sec, function_imports[i].field, ExternalKind::Function);
                sec.U32(kHandlerTypeIndex + 1 + i);
            }
            if (batch) {
                WriteImport(sec, "batchBase", ExternalKind::Global);
                sec.Byte(static_cast<uint8_t>(ValType::I32));
                sec.Byte(0);  // Immutable, supplied at publication.
            }
            out.Section(SectionId::Import, sec);
        }

        {
            ByteBuf sec;
            sec.U32(1 + static_cast<uint32_t>(additional.size()));
            for (size_t i = 0; i <= additional.size(); ++i) sec.U32(kHandlerTypeIndex);
            out.Section(SectionId::Function, sec);
        }

        if (batch) {
            // The owner instantiates only after checking the ticket. Install
            // the whole batch into its reserved range without JS wrappers.
            ByteBuf sec;
            sec.U32(1);
            sec.U32(0);  // Active element segment, table 0.
            sec.Op(Opcode::GlobalGet);
            sec.U32(0);
            sec.Op(Opcode::End);
            sec.U32(1 + static_cast<uint32_t>(additional.size()));
            for (size_t i = 0; i <= additional.size(); ++i) sec.U32(defined_func + i);
            out.Section(SectionId::Element, sec);
        } else {
            ByteBuf sec;
            sec.U32(1);
            sec.Str("f");
            sec.Byte(static_cast<uint8_t>(ExternalKind::Function));
            sec.U32(defined_func);
            out.Section(SectionId::Export, sec);
        }

        {
            ByteBuf sec;
            sec.U32(1 + static_cast<uint32_t>(additional.size()));
            const auto append_body = [&](const WasmCodeEmitter& emitter) {
                std::vector<std::pair<uint32_t, ValType>> runs;
                for (ValType t : emitter.local_types_) {
                    if (!runs.empty() && runs.back().second == t) {
                        runs.back().first++;
                    } else {
                        runs.emplace_back(1, t);
                    }
                }
                ByteBuf body;
                body.Reserve(emitter.code_.Size() + 16);
                body.U32(static_cast<uint32_t>(runs.size()));
                for (const auto& [count, type] : runs) {
                    body.U32(count);
                    body.Byte(static_cast<uint8_t>(type));
                }
                body.Bytes(emitter.code_.data.data(), emitter.code_.Size());
                body.Op(Opcode::End);
                sec.U32(static_cast<uint32_t>(body.Size()));
                sec.Bytes(body.data.data(), body.Size());
            };
            append_body(*this);
            for (const auto& emitter : additional) append_body(emitter);
            out.Section(SectionId::Code, sec);
        }

        if (!debug_func_name.empty()) {
            ByteBuf func_names;
            func_names.U32(1);
            func_names.U32(defined_func);
            func_names.Str(debug_func_name);

            ByteBuf sec;
            sec.Str("name");
            sec.Byte(static_cast<uint8_t>(NameSubsection::Function));
            sec.U32(static_cast<uint32_t>(func_names.Size()));
            sec.Bytes(func_names.data.data(), func_names.Size());
            out.Section(SectionId::Custom, sec);
        }

        return std::move(out.data);
    }

    void MemOp(Opcode opcode, uint32_t align, uint32_t offset) {
        code_.Op(opcode);
        code_.U32(align);
        code_.U32(offset);
    }

    void LaneOp(Opcode opcode, uint8_t lane) {
        code_.Op(opcode);
        code_.Byte(lane);
    }

    ByteBuf code_;
    std::vector<ValType> local_types_;
    uint32_t num_params_ = 0;
    uint32_t i32_locals_ = 0;
    uint32_t i64_locals_ = 0;
};

}  // namespace fiberish::wasm_jit
