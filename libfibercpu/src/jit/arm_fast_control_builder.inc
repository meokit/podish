// Included in FastArmPrefix. The native primitive preserves the original
// machine encodings while BuildControl selects the instruction statically.
    template <Kind kind>
    uint32_t Condition(const Instruction& op) {
        switch (kind) {
            case Kind::BranchCondition:
                if (op.shift >= 14) return 0;
                if (!flags_live_) {
                    const bool inverse = op.shift & 1;
                    if (op.shift < 8) {
                        // The handler ABI already carries the guest's packed NZCV.
                        constexpr unsigned flag_bits[] = {30, 29, 31, 28};
                        const auto bit = flag_bits[op.shift / 2];
                        return (inverse ? 0x36000000 : 0x37000000) | (bit << 19) | nzcv;
                    }
                    if (op.shift < 10) {
                        // HI requires C=1 and Z=0. Invert C, then test both.
                        Emit(0x52000000 | (3 << 16) | (nzcv << 5) | page);
                        Emit(0x12000000 | (3 << 16) | (1 << 10) | (page << 5) | page);
                        return (inverse ? 0x35000000 : 0x34000000) | page;
                    }
                    // Align V with N. GT additionally requires Z=0.
                    Emit(0x4a000000 | (nzcv << 16) | (3 << 10) | (nzcv << 5) | page);
                    if (op.shift >= 12)
                        Emit(0x2a000000 | (nzcv << 16) | (1 << 10) | (page << 5) | page);
                    return (inverse ? 0x37000000 : 0x36000000) | (31 << 19) | page;
                }
                PrepareFlags();
                return 0x54000000 | op.shift;
            case Kind::CompareBranch:
                return (op.word & 0xff000000) | Register(op.rd, true);
            case Kind::TestBranch:
                return (op.word & 0xfff80000) | Register(op.rd, true);
            default:
                return 0;
        }
    }

    enum class ControlResult { Unsupported, Continue, Terminal };
    struct ControlPlan {
        bool terminal_link = false;
        uint64_t terminal_target = 0;
        unsigned terminal_reg = 32;
        uint64_t return_pc = 0;
        const BasicBlock* terminal_bound = nullptr;
    };

    template <bool region>
    struct NativeControlBuilder {
        FastArmPrefix& emitter;
        const Instruction& op;
        const DecodedOp* current;
        uint64_t pc;
        unsigned offset;
        bool link;
        ControlPlan& plan;

        template <Kind kind>
        ControlResult native_control() {
            using namespace aarch64::detail;
            if constexpr (kind == Kind::BranchImmediate || kind == Kind::BranchRegister) {
                if constexpr (region) {
                    if constexpr (kind == Kind::BranchImmediate) {
                        const auto target = emitter.MemberAt(pc + op.immediate);
                        if (target != emitter.members_.size()) {
                            if (op.operation) emitter.RegionPc(emitter.Destination(30), (pc & PageMask) + 4);
                            emitter.ToMember(target, current->GuestIndex() + 1);
                            return ControlResult::Terminal;
                        }
                    }
                    return ControlResult::Unsupported;
                } else {
                    if (!link || !current->Has(HasBranchLink)) return ControlResult::Unsupported;
                    plan.terminal_link = true;
                    plan.terminal_target = pc + op.immediate;
                    if constexpr (kind == Kind::BranchRegister)
                        plan.terminal_reg = emitter.Register(op.rn, true);
                    else
                        plan.terminal_bound = emitter.BoundTarget(current, plan.terminal_target);
                    if (op.operation) plan.return_pc = pc + 4;
                    return ControlResult::Terminal;
                }
            } else {
                const auto condition = emitter.Condition<kind>(op);
                if (!condition) return ControlResult::Unsupported;
                if constexpr (region) {
                    const auto target = emitter.MemberAt(pc + op.immediate);
                    if (target == emitter.members_.size()) {
                        emitter.Check(offset, condition);
                    } else {
                        const auto inverse = condition ^ (kind == Kind::BranchCondition ? 1 : 1 << 24);
                        emitter.Emit(inverse | (3 << 5));
                        emitter.ToMember(target, current->GuestIndex() + 1);
                    }
                } else {
                    emitter.Check(offset, condition);
                    if (link && current->Has(HasBranchLink)) {
                        auto& exit = emitter.exits_.back();
                        exit.link = true;
                        exit.target = pc + op.immediate;
                        exit.refund = current->BranchSuffix();
                        exit.bound = emitter.BoundTarget(current, exit.target);
                    }
                }
                return ControlResult::Continue;
            }
        }
    };
