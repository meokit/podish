    template <Kind kind>
    bool NativeInteger(const Instruction& op) {
        using enum Kind;
        if constexpr (kind == ConditionalCompare) {
            auto word = Operand(op.word, 5, Register(op.rn, true));
            if (!op.mode) word = Operand(word, 16, Register(op.rm, true));
            PrepareFlags();
            Emit(word);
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
        uint32_t word = op.word;
        if (read_rn) word = Operand(word, 5, Register(op.rn, true, rn_sp));
        if (read_rm) word = Operand(word, 16, Register(op.rm, true));
        if (read_ra) word = Operand(word, 10, Register(op.ra, true));
        word = Operand(word, 0, Destination(op.rd, read_rd, rd_sp));
        if (read_flags) PrepareFlags();
        Emit(word);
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
