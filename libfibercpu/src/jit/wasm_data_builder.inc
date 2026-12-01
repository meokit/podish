// Included by SingleBlockEmitter. The data recipes use an empty value token
// because all scalar results here have a single consumer on the Wasm stack.
struct WasmDataBuilder {
    struct StackValue {};
    struct SavedExchangeValue {
        bool wide;
    };
    struct SavedBranchTarget {};

    SingleBlockEmitter& emitter;
    const JitOp& instruction;
    bool& terminated;

    template <class T>
    static constexpr uint8_t Width = 8 * sizeof(T);

    template <class T, class Use>
    bool WithValue(i386::builder::RegisterOperand src, Use use) {
        emitter.EmitReadReg(src.number, Width<T>);
        return use(StackValue{});
    }

    template <class T, class Use>
    bool WithValue(i386::builder::ImmediateOperand src, Use use) {
        emitter.w_.I32ConstU(src.bits & WidthMask(Width<T>));
        return use(StackValue{});
    }

    template <class T, class Use>
    bool WithValue(i386::builder::ModRmOperand src, Use use) {
        if (!HasMem(&instruction.dec)) {
            return WithValue<T>(i386::builder::RegisterOperand{uint8_t(src.encoding & 7)}, use);
        }
        emitter.EmitComputeLinearAddress(instruction.dec);
        return ReadMemory<T>(use);
    }

    template <class T, class Use>
    bool WithValue(i386::builder::MoffsOperand src, Use use) {
        EmitMoffsAddress(src);
        return ReadMemory<T>(use);
    }

    StackValue EffectiveAddress() {
        emitter.EmitComputeEA(instruction.dec);
        return {};
    }

    template <class T>
    bool Write(i386::builder::RegisterOperand dst, StackValue) {
        emitter.EmitWriteRegFromStack(dst.number, Width<T>);
        return true;
    }

    template <class T>
    bool Write(i386::builder::ModRmOperand dst, StackValue value) {
        if (!HasMem(&instruction.dec)) {
            return Write<T>(i386::builder::RegisterOperand{uint8_t(dst.encoding & 7)}, value);
        }
        emitter.w_.LocalSet(emitter.loc_tmp1_);
        emitter.EmitComputeLinearAddress(instruction.dec);
        return WriteMemory<T>();
    }

    template <class T>
    bool Write(i386::builder::MoffsOperand dst, StackValue) {
        emitter.w_.LocalSet(emitter.loc_tmp1_);
        EmitMoffsAddress(dst);
        return WriteMemory<T>();
    }

    template <class Source, class Destination>
    StackValue Extend(StackValue value) {
        if constexpr (std::is_signed_v<Source>) emitter.EmitSignExtendOnStack(Width<Source>);
        return value;
    }

    template <class T>
    bool PushValue(StackValue) {
        emitter.w_.LocalSet(emitter.loc_tmp1_);
        EmitStackAddress(ESP, -int32_t{sizeof(T)});
        emitter.EmitAddSegment(3);
        WriteMemory<T>();
        SetStackPointer(ESP, -int32_t{sizeof(T)});
        return true;
    }

    template <class T, class Use>
    bool WithPop(Use use, uint16_t adjustment = 0) {
        EmitStackAddress(ESP, 0);
        emitter.EmitAddSegment(3);
        return ReadMemory<T>([&](StackValue value) {
            SetStackPointer(ESP, int32_t{sizeof(T)} + adjustment);
            return use(value);
        });
    }

    template <class T, class Use>
    bool WithFramePop(Use use) {
        EmitStackAddress(EBP, 0);
        emitter.EmitAddSegment(3);
        return ReadMemory<T>([&](StackValue value) {
            SetStackPointer(EBP, sizeof(T));
            return use(value);
        });
    }

    template <class T>
    StackValue SignMask(StackValue value) {
        emitter.EmitSignExtendOnStack(Width<T>);
        emitter.w_.I32Const(31);
        emitter.w_.I32ShrS();
        return value;
    }

    template <class T, class Use>
    bool WithExchangeValue(i386::builder::RegisterOperand src, Use use) {
        return WithValue<T>(src, use);
    }

    template <class T, class Use>
    bool WithExchangeValue(i386::builder::ModRmOperand src, Use use) {
        return WithValue<T>(src, use);
    }

    SavedExchangeValue SaveExchangeValue(StackValue) {
        if (HasMem(&instruction.dec)) {
            emitter.w_.I64ExtendI32U();
            emitter.w_.LocalSet(emitter.loc_tmp64_);
            return {true};
        }
        emitter.w_.LocalSet(emitter.loc_tmp1_);
        return {false};
    }

    StackValue RestoreExchangeValue(SavedExchangeValue saved) {
        if (saved.wide) {
            emitter.w_.LocalGet(emitter.loc_tmp64_);
            emitter.w_.I32WrapI64();
        } else {
            emitter.w_.LocalGet(emitter.loc_tmp1_);
        }
        return {};
    }

    template <class T>
    bool WriteExchange(i386::builder::RegisterOperand dst, StackValue value) {
        return Write<T>(dst, value);
    }

    template <class T>
    bool WriteExchange(i386::builder::ModRmOperand dst, StackValue value) {
        if (!HasMem(&instruction.dec)) return Write<T>(dst, value);
        // Reuse the linear address captured by the load.
        emitter.w_.LocalSet(emitter.loc_tmp1_);
        emitter.EmitGuestWrite(emitter.loc_addr_, emitter.loc_tmp1_, Width<T>, instruction.start_eip);
        return true;
    }

    template <class Use>
    static bool Then(bool success, Use use) {
        return success && use();
    }

    template <class Use>
    bool When(uint8_t condition, Use use) {
        emitter.EmitCondition(condition);
        const auto saved_flags = emitter.flags_;
        const auto saved_dirty = emitter.dirty_mask_;
        const auto saved_xmm_dirty = emitter.xmm_dirty_mask_;
        const bool saved_terminated = terminated;
        emitter.PushIf();
        const bool result = use();
        emitter.PopStructured();
        emitter.flags_ = saved_flags;
        emitter.dirty_mask_ = saved_dirty;
        emitter.xmm_dirty_mask_ = saved_xmm_dirty;
        terminated = saved_terminated;
        return result;
    }

    template <class T>
    bool WriteIf(uint8_t condition, i386::builder::RegisterOperand dst, StackValue value) {
        // The true value is already on the stack. Supply the old destination
        // as the false value and select after the source read has succeeded.
        emitter.EmitReadReg(dst.number, Width<T>);
        emitter.EmitCondition(condition);
        emitter.w_.Select();
        return Write<T>(dst, value);
    }

    StackValue ConditionValue(uint8_t condition) {
        emitter.EmitCondition(condition);
        return {};
    }

    bool JumpRelative(uint32_t target) {
        emitter.EmitBlockExitConst(target, instruction.phys, 1, BranchSuffix(), Retired());
        terminated = true;
        return true;
    }

    SavedBranchTarget SaveBranchTarget(StackValue) {
        emitter.w_.I64ExtendI32U();
        emitter.w_.LocalSet(emitter.loc_tmp64_);
        return {};
    }

    bool JumpIndirect(StackValue) {
        emitter.w_.LocalSet(emitter.loc_tmp1_);
        emitter.EmitBlockExitDynamic(emitter.loc_tmp1_, emitter.block_->Sentinel(), 0, 0, Retired());
        terminated = true;
        return true;
    }

    bool JumpIndirect(SavedBranchTarget) {
        emitter.w_.LocalGet(emitter.loc_tmp64_);
        emitter.w_.I32WrapI64();
        return JumpIndirect(StackValue{});
    }

    template <bool AdjustStack>
    bool ReturnTo(StackValue) {
        emitter.w_.LocalSet(emitter.loc_tmp1_);
        emitter.EmitBlockExitDynamic(emitter.loc_tmp1_, instruction.phys, AdjustStack ? 1u : 0u, BranchSuffix(),
                                     Retired());
        terminated = true;
        return true;
    }

private:
    template <class T, class Use>
    bool ReadMemory(Use use) {
        emitter.w_.LocalSet(emitter.loc_addr_);
        emitter.EmitGuestRead(emitter.loc_addr_, Width<T>, instruction.start_eip);
        return use(StackValue{});
    }

    template <class T>
    bool WriteMemory() {
        emitter.w_.LocalSet(emitter.loc_addr_);
        emitter.EmitGuestWrite(emitter.loc_addr_, emitter.loc_tmp1_, Width<T>, instruction.start_eip);
        return true;
    }

    void EmitMoffsAddress(i386::builder::MoffsOperand operand) {
        emitter.w_.I32ConstU(operand.displacement);
        emitter.EmitAddSegment(operand.segment);
    }

    void EmitStackAddress(uint8_t reg, int32_t displacement) {
        emitter.w_.LocalGet(emitter.gpr_local_[reg]);
        if (displacement == 0) return;
        emitter.w_.I32Const(displacement);
        emitter.w_.I32Add();
    }

    void SetStackPointer(uint8_t base, int32_t displacement) {
        EmitStackAddress(base, displacement);
        emitter.w_.LocalSet(emitter.gpr_local_[ESP]);
        emitter.MarkDirty(ESP);
    }

    uint32_t Retired() const { return static_cast<uint32_t>(&instruction - emitter.ops_.data() + 1); }
    uint32_t BranchSuffix() const { return static_cast<uint32_t>(emitter.block_->inst_count() - Retired()); }
};

std::optional<bool> EmitBuilderDataControl(const JitOp& instruction, bool& terminated) {
    namespace b = i386::builder;

    const auto opcode = instruction.raw_opcode;
    const auto modrm = instruction.dec.modrm;
    const b::RegisterOperand reg{uint8_t((modrm >> 3) & 7)};
    const b::RegisterOperand opcode_reg{uint8_t(opcode & 7)};
    const b::ModRmOperand rm{modrm};
    const auto condition = uint8_t(opcode & 15);
    const bool is_word = instruction.dec.prefixes.flags.opsize;
    WasmDataBuilder builder{*this, instruction, terminated};
    const auto width = [is_word]<class Use>(bool byte, Use use) {
        if (byte) return use.template operator()<uint8_t>();
        if (is_word) return use.template operator()<uint16_t>();
        return use.template operator()<uint32_t>();
    };

    if (opcode >= 0x50 && opcode <= 0x57) {
        return width(false, [&]<class T> { return b::BuildPush<T>(builder, opcode_reg); });
    }
    if (opcode >= 0x58 && opcode <= 0x5f) {
        return width(false, [&]<class T> { return b::BuildPop<T>(builder, opcode_reg); });
    }
    if ((opcode >= 0x70 && opcode <= 0x7f) || (opcode >= 0x180 && opcode <= 0x18f)) {
        return b::BuildConditionalBranch(builder, condition, [&] { return instruction.pub.ext.control.target_eip; });
    }
    if (opcode >= 0x88 && opcode <= 0x8b) {
        return width((opcode & 1) == 0, [&]<class T> {
            if (opcode < 0x8a) return b::BuildMove<T>(builder, reg, rm);
            return b::BuildMove<T>(builder, rm, reg);
        });
    }
    if (opcode > 0x90 && opcode <= 0x97) {
        return width(false, [&]<class T> { return b::BuildExchange<T>(builder, b::RegisterOperand{EAX}, opcode_reg); });
    }
    if (opcode >= 0xa0 && opcode <= 0xa3) {
        const auto segment = instruction.dec.prefixes.flags.segment;
        const b::MoffsOperand mem{GetImm(&instruction.dec), uint8_t(segment ? segment : 4)};
        return width((opcode & 1) == 0, [&]<class T> {
            if (opcode < 0xa2) return b::BuildMove<T>(builder, mem, b::RegisterOperand{EAX});
            return b::BuildMove<T>(builder, b::RegisterOperand{EAX}, mem);
        });
    }
    if (opcode >= 0xb0 && opcode <= 0xbf) {
        const b::ImmediateOperand imm{GetImm(&instruction.dec)};
        return width(opcode < 0xb8, [&]<class T> { return b::BuildMove<T>(builder, imm, opcode_reg); });
    }
    if (opcode >= 0x140 && opcode <= 0x14f) {
        return width(false, [&]<class T> { return b::BuildConditionalMove<T>(builder, condition, rm, reg); });
    }
    if (opcode >= 0x190 && opcode <= 0x19f) return b::BuildSetCondition(builder, condition, rm);

    switch (opcode) {
        case 0x68:
            return width(false,
                         [&]<class T> { return b::BuildPushImmediate<T, false>(builder, GetImm(&instruction.dec)); });
        case 0x6a:
            return width(false,
                         [&]<class T> { return b::BuildPushImmediate<T, true>(builder, GetImm(&instruction.dec)); });
        case 0x86:
        case 0x87:
            if (!HasMem(&instruction.dec) && (modrm & 7) == reg.number) return true;
            return width(opcode == 0x86, [&]<class T> { return b::BuildExchange<T>(builder, rm, reg); });
        case 0x8d:
            return width(false, [&]<class T> { return b::BuildLea<T>(builder, reg); });
        case 0x8f:
            return width(false, [&]<class T> { return b::BuildPop<T>(builder, {uint8_t(modrm & 7)}); });
        case 0x98:
            if (is_word) return b::BuildSignExtendAccumulator<int8_t, uint16_t>(builder);
            return b::BuildSignExtendAccumulator<int16_t, uint32_t>(builder);
        case 0x99:
            return width(false, [&]<class T> { return b::BuildSignFillAccumulator<T>(builder); });
        case 0xc2:
            return width(false, [&]<class T> { return b::BuildReturn<T, true>(builder, GetImm(&instruction.dec)); });
        case 0xc3:
            return width(false, [&]<class T> { return b::BuildReturn<T, false>(builder, 0); });
        case 0xc6:
        case 0xc7:
            return width(opcode == 0xc6, [&]<class T> {
                return b::BuildMove<T>(builder, b::ImmediateOperand{GetImm(&instruction.dec)}, rm);
            });
        case 0xc9:
            return width(false, [&]<class T> { return b::BuildLeave<T>(builder); });
        case 0xe8:
            return width(false, [&]<class T> {
                return b::BuildCallRelative<T>(builder, block_->sentinel_eip,
                                               [&] { return instruction.pub.ext.control.target_eip; });
            });
        case 0xe9:
        case 0xeb:
            return builder.JumpRelative(instruction.pub.ext.control.target_eip);
        case 0xff:
            switch (reg.number) {
                case 2:
                    return width(false, [&]<class T> {
                        return b::BuildCallIndirect<T>(builder, rm, [&] { return block_->sentinel_eip; });
                    });
                case 4:
                    return width(false, [&]<class T> { return b::BuildJumpIndirect<T>(builder, rm); });
                case 6:
                    return width(false, [&]<class T> { return b::BuildPush<T>(builder, rm); });
                default:
                    return std::nullopt;
            }
        case 0x1b6:
            return width(false, [&]<class T> { return b::BuildMoveExtend<uint8_t, T>(builder, rm, reg); });
        case 0x1b7:
            return width(false, [&]<class T> { return b::BuildMoveExtend<uint16_t, T>(builder, rm, reg); });
        case 0x1be:
            return width(false, [&]<class T> { return b::BuildMoveExtend<int8_t, T>(builder, rm, reg); });
        case 0x1bf:
            return width(false, [&]<class T> { return b::BuildMoveExtend<int16_t, T>(builder, rm, reg); });
        default:
            return std::nullopt;
    }
}
