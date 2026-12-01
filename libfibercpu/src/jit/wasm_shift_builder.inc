// Included in SingleBlockEmitter, which owns the guest state and replay exits.
template <i386::builder::Shift operation, class Count>
void EmitBuilderShift(const JitOp& jop, uint8_t width, uint8_t reg, bool memory, bool update_flags,
                      Count count, unsigned constant_count) {
    using namespace i386::builder;
    constexpr WasmScalarBuilder b;
    const auto value = b.Local(loc_tmp1_);
    const auto result = b.Local(loc_flg_r_);
    const auto carry = b.Local(loc_flg_a_);

    BuildShiftResult<operation>(b, width, value, count)(w_);
    w_.LocalSet(loc_flg_r_);
    if (memory) {
        EmitGuestWrite(loc_addr_, loc_flg_r_, width, jop.start_eip);
    } else {
        result(w_);
        EmitWriteRegFromStack(reg, width);
    }
    if (!update_flags) return;

    const auto emit_carry = BuildShiftCarry<operation>(b, width, value, count, result);
    const auto emit_overflow = [&] {
        BuildShiftOverflow<operation>(b, width, value, result, carry)(w_);
        w_.I32Const(11);
        w_.I32Shl();
    };
    const auto begin_runtime_count_one = [&] {
        count(w_);
        w_.I32Const(1);
        w_.I32Eq();
    };

    if constexpr (Rotate<operation>) {
        emit_carry(w_);
        w_.LocalSet(loc_flg_a_);
        w_.LocalGet(kParamFlags);
        w_.I64ConstU(~uint64_t{CF_MASK});
        w_.I64And();
        carry(w_);
        w_.I64ExtendI32U();
        w_.I64Or();
        w_.LocalSet(kParamFlags);
        if (constant_count == 0) {
            begin_runtime_count_one();
            PushIf();
        }
        if (constant_count <= 1) {
            w_.LocalGet(kParamFlags);
            w_.I64ConstU(~uint64_t{OF_MASK});
            w_.I64And();
            emit_overflow();
            w_.I64ExtendI32U();
            w_.I64Or();
            w_.LocalSet(kParamFlags);
        }
        if (constant_count == 0) PopStructured();
    } else {
        w_.I32Const(ZF_MASK);
        w_.I32Const(0);
        result(w_);
        w_.I32Eqz();
        w_.Select();
        EmitSfBitFromLocal(loc_flg_r_, width);
        w_.I32Or();

        emit_carry(w_);
        w_.LocalTee(loc_flg_a_);
        w_.I32Or();
        if constexpr (operation != Shift::Sar) {
            if (constant_count == 0) {
                begin_runtime_count_one();
                PushIf(ValType::I32);
                emit_overflow();
                w_.Else();
                w_.I32Const(0);
                PopStructured();
                w_.I32Or();
            } else if (constant_count == 1) {
                emit_overflow();
                w_.I32Or();
            }
        }
        EmitPackFlagsCache(ARITHMETIC_FLAGS_MASK, loc_flg_r_);
    }
    flags_.kind = LazyFlagKind::Clean;
}

bool EmitShiftRotate(const JitOp& jop, uint16_t opcode, uint8_t extension, uint8_t reg, bool memory,
                     uint32_t live, uint32_t inst_eip) {
    using namespace i386::builder;
    constexpr WasmScalarBuilder b;
    const auto width = OpWidth(jop, opcode == 0xC0 || opcode == 0xD0 || opcode == 0xD2);
    const bool variable_count = opcode == 0xD2 || opcode == 0xD3;
    const unsigned count = opcode == 0xD0 || opcode == 0xD1 ? 1u : GetImm(&jop.dec) & 31u;
    const bool update_flags = (live & DFE_ALL_FLAGS) != 0;
    return SelectShift(extension, [&]<Shift operation> {
        if constexpr (operation == Shift::Rcl || operation == Shift::Rcr) {
            return false;
        } else {
            // Memory, zero counts and rotates can expose the prior flags.
            if (flags_.kind != LazyFlagKind::Clean && (memory || variable_count || Rotate<operation> || count == 0))
                FlushFlags();

            if (memory) {
                EmitComputeLinearAddress(jop.dec);
                w_.LocalSet(loc_addr_);
                EmitGuestRead(loc_addr_, width, inst_eip);
            } else {
                EmitReadReg(reg, width);
            }
            if (!variable_count && count == 0) {
                w_.Drop();
                return true;
            }
            w_.LocalSet(loc_tmp1_);
            if (variable_count) {
                MaskShiftCount(b, b.Local(gpr_local_[ECX]))(w_);
                w_.LocalTee(loc_flg_b_);
                PushIf();
                EmitBuilderShift<operation>(jop, width, reg, memory, update_flags, b.Local(loc_flg_b_), 0);
                PopStructured();
            } else {
                EmitBuilderShift<operation>(jop, width, reg, memory, update_flags, b.U32(count), count);
            }
            return true;
        }
    });
}


std::optional<bool> EmitBuilderBitOperations(const JitOp& jop) {
    const auto opcode = jop.raw_opcode;
    const uint8_t rm = jop.dec.modrm & 7;
    if (opcode == 0xc0 || opcode == 0xc1 || (opcode >= 0xd0 && opcode <= 0xd3)) {
        return EmitShiftRotate(jop, opcode, (jop.dec.modrm >> 3) & 7, rm, HasMem(&jop.dec), jop.live_flags_after,
                               jop.start_eip);
    }
    if (opcode >= 0x1c8 && opcode <= 0x1cf) {
        const uint8_t reg = opcode & 7;
        constexpr WasmScalarBuilder builder;
        i386::builder::BuildByteSwap(builder, builder.Local(gpr_local_[reg]))(w_);
        w_.LocalSet(gpr_local_[reg]);
        MarkDirty(reg);
        return true;
    }
    return std::nullopt;
}
