    struct IntegerOperands {
        bool read_rn = true;
        bool read_rm = false;
        bool read_ra = false;
        bool read_rd = false;
        bool read_flags = false;
        bool write_flags = false;
        bool rn_sp = false;
        bool rd_sp = false;
        bool write_rd = true;
        bool supported = true;

        uint32_t Gprs(const Instruction& op) const {
            return (write_rd ? GprBit(op.rd, rd_sp) : 0) | (read_rn ? GprBit(op.rn, rn_sp) : 0) |
                   (read_rm ? GprBit(op.rm) : 0) | (read_ra ? GprBit(op.ra) : 0);
        }
    };

    template <Kind kind = Kind::Count>
    static IntegerOperands DescribeInteger(const Instruction& op) {
        using enum Kind;
        IntegerOperands operands;
        const auto opcode = kind == Kind::Count ? op.kind : kind;
        switch (opcode) {
            case AddSubExtended:
            case AddSubImmediate:
                operands.read_rm = opcode == AddSubExtended;
                operands.rn_sp = true;
                operands.write_flags = op.operation & 1;
                operands.rd_sp = !operands.write_flags;
                break;
            case AddSubCarry:
            case AddSubShifted:
                operands.read_rm = true;
                operands.read_flags = opcode == AddSubCarry;
                operands.write_flags = op.operation & 1;
                break;
            case LogicalImmediate:
            case LogicalShifted:
                operands.read_rm = opcode == LogicalShifted;
                operands.write_flags = (op.operation & 3) == 3;
                operands.rd_sp = opcode == LogicalImmediate && !operands.write_flags;
                break;
            case MoveWide:
                operands.read_rn = false;
                operands.read_rd = op.operation == 3;
                break;
            case Bitfield:
                operands.read_rd = op.operation == 1;
                break;
            case Extract:
                operands.read_rm = true;
                break;
            case DataOneSource:
                break;
            case DataTwoSource:
                operands.supported = op.operation <= 11;
                operands.read_rm = true;
                break;
            case Multiply:
                operands.read_rm = operands.read_ra = true;
                break;
            case ConditionalCompare:
                operands.read_rm = !op.mode;
                operands.write_rd = false;
                break;
            case ConditionalSelect:
                operands.read_rm = operands.read_flags = true;
                break;
            default:
                operands.supported = false;
                break;
        }
        return operands;
    }

    template <Kind kind>
    bool NativeInteger(const Instruction& op) {
        using enum Kind;
        const auto operands = DescribeInteger<kind>(op);
        if (!operands.supported || (!HasRegisterHeadroom() && !ReserveRegisters(operands.Gprs(op)))) return false;
        const auto condition = asmjit::imm((op.shift + 2) & 15);
        if constexpr (kind == ConditionalCompare) {
            const auto rn = Gpr(Register(op.rn, true), op.width);
            const asmjit::Operand rhs = op.mode ? asmjit::Operand(asmjit::imm(op.rm))
                                                : asmjit::Operand(Gpr(Register(op.rm, true), op.width));
            PrepareFlags();
            assembler_.emit(op.operation ? a64::Inst::kIdCcmp : a64::Inst::kIdCcmn, rn, rhs,
                            asmjit::imm(op.immediate), condition);
            flags_dirty_ = true;
            updates_flags_ = true;
            return true;
        }
        auto immediate_address = kind == AddSubImmediate && members_.empty() && FastArmKnownAddressesEnabled()
                                     ? known_[op.rn] : std::optional<uint64_t>{};
        const auto rn = operands.read_rn ? Gpr(Register(op.rn, true, operands.rn_sp), op.width) : a64::Gp{};
        const auto rm = operands.read_rm ? Gpr(Register(op.rm, true), op.width) : a64::Gp{};
        const auto ra = operands.read_ra ? Gpr(Register(op.ra, true), op.width) : a64::Gp{};
        const bool preserves_sp_alignment = kind == AddSubImmediate && operands.rd_sp && op.rd == 31 && op.rn == 31 &&
                                            checked_sp_ && !(op.immediate & 15);
        const auto rd = Gpr(Destination(op.rd, operands.read_rd, operands.rd_sp), op.width);
        checked_sp_ |= preserves_sp_alignment;
        if (operands.read_flags) PrepareFlags();
        const auto shifted = asmjit::arm::Shift(asmjit::arm::ShiftOp(op.mode), op.shift);
        using namespace a64::Inst;
        if constexpr (kind == AddSubImmediate || kind == AddSubShifted || kind == AddSubExtended) {
            constexpr std::array ids{kIdAdd, kIdAdds, kIdSub, kIdSubs};
            const auto id = ids[op.operation];
            if constexpr (kind == AddSubImmediate) {
                const unsigned shift = (op.word & (1u << 22)) ? 12 : 0;
                assembler_.emit(id, rd, rn, asmjit::imm(op.immediate >> shift), asmjit::imm(a64::lsl(shift)));
            } else if constexpr (kind == AddSubShifted) {
                assembler_.emit(id, rd, rn, rm, asmjit::imm(shifted));
            } else {
                // A W destination truncates the extend to 32 bits. Use the
                // corresponding W extend for the two X extend encodings.
                const unsigned extend = op.width == 32 && (op.mode & 3) == 3 ? op.mode - 1 : op.mode;
                const auto mode = asmjit::arm::ShiftOp(unsigned(asmjit::arm::ShiftOp::kUXTB) + extend);
                assembler_.emit(id, rd, rn, (extend & 3) == 3 ? rm.x() : rm.w(),
                                asmjit::imm(asmjit::arm::Shift(mode, op.shift)));
            }
        } else if constexpr (kind == AddSubCarry) {
            constexpr std::array ids{kIdAdc, kIdAdcs, kIdSbc, kIdSbcs};
            assembler_.emit(ids[op.operation], rd, rn, rm);
        } else if constexpr (kind == LogicalImmediate) {
            constexpr std::array ids{kIdAnd, kIdOrr, kIdEor, kIdAnds};
            assembler_.emit(ids[op.operation], rd, rn, asmjit::imm(op.immediate));
        } else if constexpr (kind == LogicalShifted) {
            constexpr std::array ids{kIdAnd, kIdOrr, kIdEor, kIdAnds, kIdBic, kIdOrn, kIdEon, kIdBics};
            assembler_.emit(ids[op.operation], rd, rn, rm, asmjit::imm(shifted));
        } else if constexpr (kind == MoveWide) {
            const auto value = asmjit::imm(op.immediate >> op.shift);
            if (op.operation == 3) assembler_.movk(rd, value, a64::lsl(op.shift));
            else if (op.operation == 2) assembler_.movz(rd, value, a64::lsl(op.shift));
            else assembler_.movn(rd, value, a64::lsl(op.shift));
        } else if constexpr (kind == Bitfield) {
            constexpr std::array ids{kIdSbfm, kIdBfm, kIdUbfm};
            assembler_.emit(ids[op.operation], rd, rn, asmjit::imm(op.shift), asmjit::imm(op.rm));
        } else if constexpr (kind == Extract) {
            assembler_.extr(rd, rn, rm, asmjit::imm(op.shift));
        } else if constexpr (kind == DataOneSource) {
            constexpr std::array ids{kIdRbit, kIdRev16, kIdRev32, kIdRev, kIdClz, kIdCls};
            const auto id = op.operation == 2 && op.width == 32 ? kIdRev : ids[op.operation];
            assembler_.emit(id, rd, rn);
        } else if constexpr (kind == DataTwoSource) {
            constexpr std::array shifts{kIdLslv, kIdLsrv, kIdAsrv, kIdRorv};
            const auto id = op.operation < 8 ? (op.operation == 2 ? kIdUdiv : kIdSdiv) : shifts[op.operation - 8];
            assembler_.emit(id, rd, rn, rm);
        } else if constexpr (kind == Multiply) {
            switch (op.operation) {
                case 0: assembler_.emit(op.mode ? kIdMsub : kIdMadd, rd, rn, rm, ra); break;
                case 1: assembler_.emit(op.mode ? kIdSmsubl : kIdSmaddl, rd, rn.w(), rm.w(), ra); break;
                case 2: assembler_.smulh(rd, rn, rm); break;
                case 5: assembler_.emit(op.mode ? kIdUmsubl : kIdUmaddl, rd, rn.w(), rm.w(), ra); break;
                case 6: assembler_.umulh(rd, rn, rm); break;
            }
        } else if constexpr (kind == ConditionalSelect) {
            constexpr std::array ids{kIdCsel, kIdCsinc, kIdCsinv, kIdCsneg};
            assembler_.emit(ids[op.operation], rd, rn, rm, condition);
        }
        if (operands.write_flags) {
            flags_live_ = flags_dirty_ = updates_flags_ = true;
            if (entry_initialization_ && !entry_initialization_->reads_entry_flags)
                entry_initialization_->overwrites_entry_flags = true;
        }
        if (immediate_address && (op.rd != 31 || operands.rd_sp)) {
            auto value = (op.operation & 2) ? *immediate_address - op.immediate : *immediate_address + op.immediate;
            known_[op.rd] = op.width == 32 ? uint32_t(value) : value;
        }
        return true;
    }

    bool FuseIntegerPair(const BasicBlock& block, const DecodedOp* current, const Instruction& first,
                         unsigned limit) {
        using namespace aarch64::detail;
        const bool multiply = first.kind == Kind::Multiply && first.operation == 0 && !first.mode && first.ra == 31;
        if (first.rd == 31 || (!multiply && first.kind != Kind::Bitfield)) return false;
        const auto* next = current->NextOp();
        if (next == block.Sentinel() || next->GuestIndex() >= limit ||
            next->GuestIndex() != current->GuestIndex() + 1) return false;
        auto second = DecodeFields(block.Word(next->GuestIndex()));
        const bool add_sub = second.kind == Kind::AddSubShifted;
        if ((!add_sub && (multiply || second.kind != Kind::LogicalShifted)) ||
            second.width != first.width || second.rd != first.rd ||
            second.shift || second.rm == second.rn)
            return false;
        const bool commutes = add_sub ? !(second.operation & 2) : second.operation < 4;
        if (second.rn == first.rd && commutes) std::swap(second.rn, second.rm);
        if (second.rm != first.rd) return false;

        // The first result is overwritten by the second instruction. Inputs
        // must be read before allocating the shared destination.
        if (multiply && !(second.operation & 1)) {
            auto fused = first;
            fused.ra = second.rn;
            fused.mode = second.operation >> 1;
            return NativeInteger<Kind::Multiply>(fused);
        }
        if (multiply) return false;
        const auto last_bit = first.width - 1;
        if (first.operation == 2 && first.rm == last_bit) {             // LSR
            second.mode = 1;
            second.shift = first.shift;
        } else if (first.operation == 0 && first.rm == last_bit) {      // ASR
            second.mode = 2;
            second.shift = first.shift;
        } else if (first.operation == 2 && first.shift &&
                   first.shift == first.rm + 1) {                      // LSL
            second.mode = 0;
            second.shift = first.width - first.shift;
        } else {
            return false;
        }
        second.rm = first.rn;
        return add_sub ? NativeInteger<Kind::AddSubShifted>(second) : NativeInteger<Kind::LogicalShifted>(second);
    }

    struct NativeIntegerBuilder {
        FastArmPrefix& emitter;
        const Instruction& op;

        template <Kind kind>
        bool native_integer() { return emitter.NativeInteger<kind>(op); }
    };
