    template <Kind kind>
    std::optional<ConditionBranch> Condition(const Instruction& op) {
        if constexpr (kind == Kind::BranchCondition) {
            if (op.shift >= 14) return {};
            if (!flags_live_) {
                const bool inverse = op.shift & 1;
                if (op.shift < 8) {
                    // The handler ABI carries packed NZCV.
                    constexpr unsigned flag_bits[] = {30, 29, 31, 28};
                    return Bit(nzcv, flag_bits[op.shift / 2], !inverse);
                }
                if (op.shift < 10) {
                    // HI requires C=1 and Z=0.
                    assembler_.eor(W(page), W(nzcv), asmjit::imm(aarch64::detail::Carry));
                    assembler_.and_(W(page), W(page), asmjit::imm(aarch64::detail::Carry | aarch64::detail::Zero));
                    return Zero(page, inverse, 32);
                }
                // Align V with N. GT additionally requires Z=0.
                assembler_.eor(W(page), W(nzcv), W(nzcv), a64::lsl(3));
                if (op.shift >= 12) assembler_.orr(W(page), W(page), W(nzcv), a64::lsl(1));
                return Bit(page, 31, inverse);
            }
            PrepareFlags();
            return ConditionBranch{ConditionBranch::Kind::Flags, op.shift};
        } else if constexpr (kind == Kind::CompareBranch) {
            return Zero(Register(op.rd, true), op.operation != 0, op.width);
        } else {
            return Bit(Register(op.rd, true), op.shift, op.operation != 0);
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
                            emitter.ToMember(target, current->GuestIndex() + 1, true);
                            return ControlResult::Terminal;
                        }
                    }
                    if (!link || !current->Has(HasBranchLink)) return ControlResult::Unsupported;
                    unsigned target_reg = 32;
                    if constexpr (kind == Kind::BranchRegister) target_reg = emitter.Register(op.rn, true);
                    emitter.Check(offset, {});
                    auto& exit = emitter.exits_.back();
                    exit.link = true;
                    exit.target = pc + op.immediate;
                    exit.target_reg = target_reg;
                    if (op.operation) exit.return_pc = pc + 4;
                    return ControlResult::Terminal;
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
                auto condition = emitter.Condition<kind>(op);
                if (!condition) return ControlResult::Unsupported;
                if constexpr (region) {
                    const auto target_pc = pc + op.immediate;
                    const auto target = emitter.MemberAt(target_pc);
                    const auto local = emitter.LocalForwardTarget(target_pc, current->GuestIndex());
                    if (target == emitter.members_.size() && !local) {
                        emitter.Check(offset, *condition);
                        if (link && current->Has(HasBranchLink)) {
                            auto& exit = emitter.exits_.back();
                            exit.link = true;
                            exit.target = pc + op.immediate;
                            exit.refund = current->BranchSuffix();
                        }
                    } else {
                        if (condition->kind == ConditionBranch::Kind::Flags) condition->operand ^= 1;
                        else condition->nonzero = !condition->nonzero;
                        const auto fallthrough = emitter.Jump(*condition);
                        if (local)
                            emitter.ToLocalTarget(*local, current->GuestIndex());
                        else
                            emitter.ToMember(target, current->GuestIndex() + 1);
                        emitter.assembler_.bind(fallthrough);
                    }
                } else {
                    emitter.Check(offset, *condition);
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
