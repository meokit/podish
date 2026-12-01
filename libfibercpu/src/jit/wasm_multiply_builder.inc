// Included in SingleBlockEmitter, with access to register and replay paths.
struct WasmMultiplyBuilder {
    SingleBlockEmitter& emitter;
    uint8_t destination;

    struct Product {
        uint32_t local;
        bool wide;
    };

    template <bool sign>
    Product MultiplyWide(auto left, auto right, unsigned width, bool full) {
        constexpr WasmScalarBuilder builder;
        const bool wide = width == 32 && full;
        auto& w = emitter.w_;
        const auto emit_operand = [&](auto operand) {
            if constexpr (sign) {
                builder.SignExtend(operand, full ? width : 32)(w);
            } else {
                operand(w);
            }
            if (wide) {
                if constexpr (sign)
                    w.I64ExtendI32S();
                else
                    w.I64ExtendI32U();
            }
        };
        emit_operand(left);
        emit_operand(right);
        if (wide)
            w.I64Mul();
        else
            w.I32Mul();
        const auto slot = wide ? emitter.loc_tmp64_ : emitter.loc_tmp1_;
        w.LocalSet(slot);
        return {slot, wide};
    }

    static auto MultiplyLow(Product product) {
        return [=](WasmCodeEmitter& w) {
            w.LocalGet(product.local);
            if (product.wide) w.I32WrapI64();
        };
    }

    static auto MultiplyHigh(Product product, unsigned width) {
        return [=](WasmCodeEmitter& w) {
            w.LocalGet(product.local);
            if (product.wide) {
                w.I64ConstU(width);
                w.I64ShrU();
                w.I32WrapI64();
            } else {
                w.I32ConstU(width);
                w.I32ShrU();
            }
        };
    }

    void WriteProductLow(unsigned width, auto value) {
        value(emitter.w_);
        emitter.EmitWriteRegFromStack(destination, width);
    }

    void WriteProductHigh(unsigned width, auto value) {
        value(emitter.w_);
        emitter.EmitWriteRegFromStack(EDX, width);
    }

    template <bool sign>
    void SetMultiplyOverflow(Product product, auto low, unsigned width) {
        constexpr WasmScalarBuilder builder;
        auto& w = emitter.w_;
        if constexpr (sign) {
            w.LocalGet(product.local);
            builder.SignExtend(low, width)(w);
            if (product.wide) {
                w.I64ExtendI32S();
                w.I64Ne();
            } else {
                w.I32Ne();
            }
        } else {
            MultiplyHigh(product, width)(w);
            w.I32Const(0);
            w.I32Ne();
        }
        emitter.EmitSetCfOfFromStack();
    }
};

struct WasmGroup3UnaryBuilder {
    SingleBlockEmitter& emitter;
    const JitOp& instruction;
    unsigned width;
    uint8_t rm;
    bool memory;

    template <i386::builder::UnaryArithmetic operation>
    uint32_t UnaryResult(uint32_t value) {
        using i386::builder::UnaryArithmetic;
        auto& w = emitter.w_;
        const bool set_flags = operation == UnaryArithmetic::Negate &&
                               (instruction.live_flags_after & DFE_ALL_FLAGS);
        if constexpr (operation == UnaryArithmetic::Negate) {
            if (set_flags) {
                w.LocalGet(value);
                w.LocalSet(emitter.loc_flg_b_);
                w.I32Const(0);
                w.LocalSet(emitter.loc_flg_a_);
            }
            w.I32Const(0);
            w.LocalGet(value);
            w.I32Sub();
        } else {
            w.LocalGet(value);
            w.I32Const(-1);
            w.I32Xor();
        }
        emitter.EmitMaskOnStack(width);
        const auto result = set_flags ? emitter.loc_flg_r_ : emitter.loc_tmp1_;
        w.LocalSet(result);
        return result;
    }

    bool StoreUnaryResult(uint32_t result) {
        if (memory) {
            emitter.EmitGuestWrite(emitter.loc_addr_, result, width, instruction.start_eip);
        } else {
            emitter.w_.LocalGet(result);
            emitter.EmitWriteRegFromStack(rm, width);
        }
        return true;
    }

    static bool UnaryStoreSucceeded(bool stored) { return stored; }
    void CommitNegateFlags(uint32_t, uint32_t) {
        if (instruction.live_flags_after & DFE_ALL_FLAGS)
            emitter.flags_ = {LazyFlagKind::Sub, static_cast<uint8_t>(width), false};
    }
};

void EmitProductOperand(const JitOp& instruction, uint8_t width, uint8_t rm, bool memory) {
    if (memory) {
        FlushFlags();
        EmitComputeLinearAddress(instruction.dec);
        w_.LocalSet(loc_addr_);
        EmitGuestRead(loc_addr_, width, instruction.start_eip);
    } else {
        EmitReadReg(rm, width);
    }
}

std::optional<bool> EmitBuilderProducts(const JitOp& instruction) {
    using namespace i386::builder;
    const auto opcode = instruction.raw_opcode;
    const uint8_t reg = (instruction.dec.modrm >> 3) & 7;
    const uint8_t rm = instruction.dec.modrm & 7;
    const bool memory = HasMem(&instruction.dec);
    const auto live = instruction.live_flags_after;
    const bool update_flags = (live & (CF_MASK | OF_MASK)) != 0;

    const bool group3 = opcode == 0xf6 || opcode == 0xf7;
    const bool explicit_imul = opcode == 0x69 || opcode == 0x6b || opcode == 0x1af;
    if (!group3 && !explicit_imul) return std::nullopt;
    if (group3 && reg >= 6) return false;

    const auto width = OpWidth(instruction, opcode == 0xf6);
    constexpr WasmScalarBuilder wasm;
    if (group3 && reg <= 1) {
        WasmAluBuilder builder{*this, instruction, width, rm, GetImm(&instruction.dec)};
        return BuildAlu<AluOperation::Test, AluOperand::Rm, AluOperand::Immediate>(builder);
    }

    // Multiply updates only CF/OF and can expose a previous lazy flag result.
    if (update_flags && (live & ~(CF_MASK | OF_MASK))) FlushFlags();
    EmitProductOperand(instruction, width, rm, memory);
    w_.LocalSet(loc_tmp0_);
    const auto right = wasm.Local(loc_tmp0_);
    WasmMultiplyBuilder builder{*this, group3 ? uint8_t{EAX} : reg};

    if (explicit_imul && opcode != 0x1af) {
        auto immediate = GetImm(&instruction.dec);
        if (opcode == 0x6b) immediate = static_cast<uint32_t>(static_cast<int8_t>(immediate));
        BuildMultiply<true, ProductTarget::Register>(builder, wasm.U32(immediate), right, width, update_flags);
        return true;
    }
    if (group3 && reg <= 3) {
        WasmGroup3UnaryBuilder unary{*this, instruction, width, rm, memory};
        return reg == 2 ? BuildUnaryArithmetic<UnaryArithmetic::Complement>(unary, loc_tmp0_)
                        : BuildUnaryArithmetic<UnaryArithmetic::Negate>(unary, loc_tmp0_);
    }

    EmitReadReg(group3 ? EAX : reg, width);
    w_.LocalSet(loc_tmp1_);
    const auto left = wasm.Local(loc_tmp1_);
    if (!group3)
        BuildMultiply<true, ProductTarget::Register>(builder, left, right, width, update_flags);
    else if (reg == 4)
        BuildMultiply<false, ProductTarget::AccumulatorPair>(builder, left, right, width, update_flags);
    else
        BuildMultiply<true, ProductTarget::AccumulatorPair>(builder, left, right, width, update_flags);
    return true;
}
