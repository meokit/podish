    template <Kind kind>
    bool NativeInteger(const Instruction& op) {
        using enum Kind;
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
        bool read_rn = true, read_rm = false, read_ra = false, read_rd = false;
        bool read_flags = false, write_flags = false, rn_sp = false, rd_sp = false;
        switch (kind) {
            case AddSubExtended:
            case AddSubImmediate:
                read_rm = kind == AddSubExtended;
                rn_sp = true;
                write_flags = op.operation & 1;
                rd_sp = !write_flags;
                break;
            case AddSubCarry:
            case AddSubShifted:
                read_rm = true;
                read_flags = kind == AddSubCarry;
                write_flags = op.operation & 1;
                break;
            case LogicalImmediate:
            case LogicalShifted:
                read_rm = kind == LogicalShifted;
                write_flags = (op.operation & 3) == 3;
                rd_sp = kind == LogicalImmediate && !write_flags;
                break;
            case MoveWide:
                read_rn = false;
                read_rd = op.operation == 3;
                break;
            case Bitfield:
                read_rd = op.operation == 1;
                break;
            case Extract:
                read_rm = true;
                break;
            case DataOneSource:
                break;
            case DataTwoSource:
                if (op.operation > 11) return false;
                read_rm = true;
                break;
            case Multiply:
                read_rm = read_ra = true;
                break;
            case ConditionalSelect:
                read_rm = read_flags = true;
                break;
            default:
                return false;
        }
        auto immediate_address = kind == AddSubImmediate && members_.empty() && FastArmKnownAddressesEnabled()
                                     ? known_[op.rn] : std::optional<uint64_t>{};
        const auto rn = read_rn ? Gpr(Register(op.rn, true, rn_sp), op.width) : a64::Gp{};
        const auto rm = read_rm ? Gpr(Register(op.rm, true), op.width) : a64::Gp{};
        const auto ra = read_ra ? Gpr(Register(op.ra, true), op.width) : a64::Gp{};
        const auto rd = Gpr(Destination(op.rd, read_rd, rd_sp), op.width);
        if (read_flags) PrepareFlags();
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
        if (write_flags) flags_live_ = flags_dirty_ = updates_flags_ = true;
        if (immediate_address && (op.rd != 31 || rd_sp)) {
            auto value = (op.operation & 2) ? *immediate_address - op.immediate : *immediate_address + op.immediate;
            known_[op.rd] = op.width == 32 ? uint32_t(value) : value;
        }
        return true;
    }

    struct NativeIntegerBuilder {
        FastArmPrefix& emitter;
        const Instruction& op;

        template <Kind kind>
        bool native_integer() { return emitter.NativeInteger<kind>(op); }
    };
