// Included in SingleBlockEmitter, with access to its Wasm locals and memory paths.
class WasmAluBuilder {
    using Operation = i386::builder::AluOperation;
    using Operand = i386::builder::AluOperand;
    using Input = i386::builder::AluInput;
    using FlagKind = i386::builder::AluFlags;

    SingleBlockEmitter& emitter_;
    const JitOp& op_;
    const bool memory_;
    const uint8_t width_;
    const uint8_t rm_;
    const uint32_t immediate_;
    uint32_t left_local_;
    uint32_t right_local_;
    bool need_flags_ = false;

public:
    WasmAluBuilder(SingleBlockEmitter& emitter, const JitOp& op, uint8_t width, uint8_t rm, uint32_t immediate = 0)
        : emitter_(emitter), op_(op), memory_(HasMem(&op.dec)), width_(width), rm_(rm), immediate_(immediate),
          left_local_(emitter.loc_flg_a_), right_local_(emitter.loc_flg_b_) {}

    template <Operation operation, Operand destination, Operand source>
    void Begin() {
        const bool memory_access = memory_ && (source == Operand::Rm || destination == Operand::Rm);
        constexpr bool preserves_carry = operation == Operation::Increment || operation == Operation::Decrement;
        const uint32_t live = op_.live_flags_after;
        need_flags_ = (live & (preserves_carry ? DFE_ALL_FLAGS & ~CF_MASK : DFE_ALL_FLAGS)) != 0;
        const bool prior_carry_live = preserves_carry && (live & CF_MASK) != 0 &&
                                      emitter_.flags_.kind != LazyFlagKind::IncDec;
        if (memory_access || i386::builder::AluConsumesCarry<operation> || prior_carry_live)
            emitter_.FlushFlags();

        if constexpr (preserves_carry || operation == Operation::Test) {
            // INC/DEC and TEST don't need saved operand locals for lazy flag evaluation.
            left_local_ = emitter_.loc_tmp0_;
            right_local_ = emitter_.loc_tmp1_;
        }
    }

    template <Operand operand, Input input>
    std::optional<uint32_t> Read() {
        if constexpr (operand == Operand::Rm) {
            if (memory_) {
                emitter_.EmitComputeLinearAddress(op_.dec);
                emitter_.w_.LocalSet(emitter_.loc_addr_);
                emitter_.EmitGuestRead(emitter_.loc_addr_, width_, op_.start_eip);
            } else {
                emitter_.EmitReadReg(rm_, width_);
            }
        } else if constexpr (operand == Operand::Register || operand == Operand::Accumulator) {
            emitter_.EmitReadReg(operand == Operand::Accumulator ? EAX : (op_.dec.modrm >> 3) & 7, width_);
        } else if constexpr (operand == Operand::Immediate) {
            emitter_.w_.I32ConstU(immediate_ & WidthMask(width_));
        } else {
            static_assert(operand == Operand::One);
            emitter_.w_.I32Const(1);
        }
        const auto local = input == Input::Destination ? left_local_ : right_local_;
        emitter_.w_.LocalSet(local);
        return local;
    }

    template <Operation operation>
    uint32_t Compute(uint32_t left, uint32_t right) {
        auto& wasm = emitter_.w_;
        if constexpr (i386::builder::AluConsumesCarry<operation>) {
            emitter_.EmitCondition(2);  // Carry flag.
            wasm.LocalSet(emitter_.loc_tmp1_);

            wasm.LocalGet(left);
            wasm.I64ExtendI32U();
            wasm.LocalGet(right);
            wasm.I64ExtendI32U();
            if constexpr (operation == Operation::Adc)
                wasm.I64Add();
            else
                wasm.I64Sub();
            wasm.LocalGet(emitter_.loc_tmp1_);
            wasm.I64ExtendI32U();
            if constexpr (operation == Operation::Adc)
                wasm.I64Add();
            else
                wasm.I64Sub();
            wasm.LocalTee(emitter_.loc_tmp64_);
            wasm.I32WrapI64();
        } else {
            wasm.LocalGet(left);
            wasm.LocalGet(right);
            constexpr auto kind = i386::builder::AluFlagKind<operation>;
            if constexpr (kind == FlagKind::Add || kind == FlagKind::Increment)
                wasm.I32Add();
            else if constexpr (kind == FlagKind::Subtract || kind == FlagKind::Decrement)
                wasm.I32Sub();
            else if constexpr (operation == Operation::Or)
                wasm.I32Or();
            else if constexpr (operation == Operation::Xor)
                wasm.I32Xor();
            else
                wasm.I32And();
        }

        emitter_.EmitMaskOnStack(width_);
        constexpr bool needs_result_only = operation == Operation::Test || operation == Operation::Increment ||
                                           operation == Operation::Decrement;
        const uint32_t result = needs_result_only && !need_flags_ ? emitter_.loc_tmp1_ : emitter_.loc_flg_r_;
        wasm.LocalSet(result);
        return result;
    }

    template <Operand destination>
    bool Write(uint32_t result) {
        if constexpr (destination == Operand::Rm) {
            if (memory_) {
                emitter_.EmitGuestWrite(emitter_.loc_addr_, result, width_, op_.start_eip);
                return true;
            }
        }
        const uint8_t reg = destination == Operand::Rm ? rm_
                            : destination == Operand::Accumulator ? EAX
                                                                  : (op_.dec.modrm >> 3) & 7;
        emitter_.w_.LocalGet(result);
        emitter_.EmitWriteRegFromStack(reg, width_);
        return true;
    }

    static constexpr bool Succeeded(bool status) { return status; }
    static constexpr bool ReadFailed() { return false; }

    template <Operation operation>
    bool CommitFlags() {
        if (!need_flags_) return true;
        constexpr auto kind = i386::builder::AluFlagKind<operation>;
        if constexpr (kind == FlagKind::Add) {
            emitter_.flags_ = {LazyFlagKind::Add, width_, false};
        } else if constexpr (kind == FlagKind::Subtract) {
            emitter_.flags_ = {LazyFlagKind::Sub, width_, false};
        } else if constexpr (kind == FlagKind::Logic) {
            emitter_.flags_ = {LazyFlagKind::Logic, width_, false};
        } else if constexpr (kind == FlagKind::CarryAdd || kind == FlagKind::CarrySubtract) {
            emitter_.EmitCommitAdcSbbFlags(kind == FlagKind::CarrySubtract, width_);
        } else {
            emitter_.flags_ = {LazyFlagKind::IncDec, width_, kind == FlagKind::Decrement};
        }
        return true;
    }
};

std::optional<bool> EmitBuilderAlu(const JitOp& jop) {
    using namespace i386::builder;
    const uint16_t opcode = jop.raw_opcode;
    const uint8_t rm = jop.dec.modrm & 7;
    const uint8_t extension = (jop.dec.modrm >> 3) & 7;
    if (opcode <= 0x3d && (opcode & 7) <= 5) {
        const auto form = opcode & 7;
        WasmAluBuilder builder{*this, jop, OpWidth(jop, (form & 1) == 0), rm, GetImm(&jop.dec)};
        return VisitBinaryAlu(static_cast<uint8_t>(opcode >> 3), [&]<AluOperation operation> {
            if (form <= 1) return BuildAlu<operation, AluOperand::Rm, AluOperand::Register>(builder);
            if (form <= 3) return BuildAlu<operation, AluOperand::Register, AluOperand::Rm>(builder);
            return BuildAlu<operation, AluOperand::Accumulator, AluOperand::Immediate>(builder);
        }, false);
    }
    if (opcode >= 0x80 && opcode <= 0x83) {
        const auto immediate = GetImm(&jop.dec);
        const auto extended = opcode == 0x83 ? static_cast<uint32_t>(static_cast<int8_t>(immediate)) : immediate;
        WasmAluBuilder builder{*this, jop, OpWidth(jop, (opcode & 1) == 0), rm, extended};
        return VisitBinaryAlu(extension, [&]<AluOperation operation> {
            return BuildAlu<operation, AluOperand::Rm, AluOperand::Immediate>(builder);
        }, false);
    }
    const bool register_incdec = opcode >= 0x40 && opcode <= 0x4f;
    if (register_incdec || ((opcode == 0xfe || opcode == 0xff) && extension <= 1)) {
        const bool decrement = register_incdec ? opcode >= 0x48 : extension == 1;
        const uint8_t reg = register_incdec ? opcode & 7 : rm;
        WasmAluBuilder builder{*this, jop, OpWidth(jop, opcode == 0xfe), reg};
        return decrement ? BuildAlu<AluOperation::Decrement, AluOperand::Rm, AluOperand::One>(builder)
                         : BuildAlu<AluOperation::Increment, AluOperand::Rm, AluOperand::One>(builder);
    }
    if (opcode == 0x84 || opcode == 0x85 || opcode == 0xa8 || opcode == 0xa9) {
        WasmAluBuilder builder{*this, jop, OpWidth(jop, (opcode & 1) == 0), rm, GetImm(&jop.dec)};
        if (opcode >= 0xa8) return BuildAlu<AluOperation::Test, AluOperand::Accumulator, AluOperand::Immediate>(builder);
        return BuildAlu<AluOperation::Test, AluOperand::Rm, AluOperand::Register>(builder);
    }
    return std::nullopt;
}
