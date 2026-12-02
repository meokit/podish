    unsigned MemoryGroup(const BasicBlock& block, const DecodedOp*& head) {
        using namespace aarch64::detail;
        const auto* current = head;
        const auto* sentinel = block.Sentinel();
        std::array<Instruction, 8> group;
        unsigned count = 0;
        unsigned base = 32;
        unsigned alignment = 1;
        bool write = false;
        int64_t lower = 0, upper = 0;
        uint32_t registers = 0;
        for (; current != sentinel && count < group.size(); current = current->NextOp()) {
            const auto op = DecodeFields(block.Word(current->GuestIndex()));
            const bool pair = op.kind == Kind::LoadStorePair;
            if (!(pair || op.kind == Kind::LoadStoreImmediate) || (op.word & (1 << 26)) ||
                op.operation == Prefetch || op.mode == PostIndex || op.mode == PreIndex)
                break;
            const auto size = op.width / 8;
            const auto displacement = std::bit_cast<int64_t>(op.immediate);
            if (FastArmSharedEnabled() && (displacement & (size - 1))) break;
            if (!count) {
                base = op.rn;
                registers = uint32_t{1} << base;
                write = op.operation == Store;
                lower = upper = displacement;
            } else if (base != op.rn || write != (op.operation == Store)) {
                break;
            }
            auto used = registers;
            if (op.rd != 31) used |= uint32_t{1} << op.rd;
            if (pair && op.ra != 31) used |= uint32_t{1} << op.ra;
            unsigned allocated = next_reg_;
            for (auto bits = used; bits; bits &= bits - 1) allocated += regs_[std::countr_zero(bits)] == 32;
            if (allocated > available_gprs) break;
            registers = used;
            alignment = std::max(alignment, unsigned(size));
            lower = std::min(lower, displacement);
            upper = std::max(upper, displacement + size * (pair ? 2 : 1));
            if (upper - lower > PageBytes) break;
            group[count++] = op;
            if (!write && base != 31 && (op.rd == base || (pair && op.ra == base))) {
                current = current->NextOp();
                break;
            }
        }
        if (count < 2 || upper - lower > PageBytes) return 0;
        const auto offset = unsigned(reinterpret_cast<const char*>(head) -
                                     reinterpret_cast<const char*>(block.FirstOp()));
        const auto guest_base = Register(base, true, true);
        PrepareMemory(offset, write);
        const bool stack_and_range = base == 31 && !checked_sp_ && !(lower & 15);
        if (base == 31 && !stack_and_range) {
            ValidateSp(offset, guest_base);
        } else if (base != 31 && FastArmSharedEnabled() && alignment > 1) {
            LowBits(temp, guest_base, std::countr_zero(alignment));
            Check(offset, Zero(temp, true));
        }
        AddX(address, guest_base, lower);
        if (stack_and_range) {
            ValidateLowAddress(offset, address, 16);
            checked_sp_ = true;
        }
        ValidateSpan(offset, unsigned(upper - lower));
        Translate(offset, write, stack_and_range);
        RememberPage(write, NextMayReuse(block, current, write));
        assembler_.add(X(page), X(guest_base), X(temp));
        for (unsigned i = 0; i < count; ++i) {
            const auto& op = group[i];
            NativeMemoryBuilder<true> builder{*this, op, offset, false};
            if (op.kind == Kind::LoadStorePair)
                BuildMemory<Kind::LoadStorePair>(builder);
            else
                BuildMemory<Kind::LoadStoreImmediate>(builder);
        }
        head = current;
        return count;
    }

    static a64::Vec VectorScalar(unsigned reg, unsigned width) {
        switch (width) {
            case 8: return a64::b(reg);
            case 16: return a64::h(reg);
            case 32: return a64::s(reg);
            case 64: return a64::d(reg);
            default: return a64::q(reg);
        }
    }

    void EmitTransfer(const Instruction& op, a64::Mem host, unsigned first,
                      bool unscaled = false, bool unprivileged = false) {
        using namespace aarch64::detail;
        using namespace a64::Inst;
        const bool write = op.operation == Store;
        if (op.word & (1u << 26)) {
            const auto reg = VectorScalar(first, op.width);
            if (unscaled) assembler_.emit(write ? kIdStur_v : kIdLdur_v, reg, host);
            else if (write) assembler_.str(reg, host);
            else assembler_.ldr(reg, host);
            return;
        }

        struct Transfer {
            asmjit::InstId scaled, unscaled, unprivileged;
        };
        constexpr Transfer stores[] = {{kIdStrb, kIdSturb, kIdSttrb}, {kIdStrh, kIdSturh, kIdSttrh},
                                      {kIdStr, kIdStur, kIdSttr}};
        constexpr Transfer loads[] = {{kIdLdrb, kIdLdurb, kIdLdtrb}, {kIdLdrh, kIdLdurh, kIdLdtrh},
                                     {kIdLdr, kIdLdur, kIdLdtr}};
        constexpr Transfer signed_loads[] = {{kIdLdrsb, kIdLdursb, kIdLdtrsb}, {kIdLdrsh, kIdLdursh, kIdLdtrsh},
                                            {kIdLdrsw, kIdLdursw, kIdLdtrsw}};
        const unsigned size = std::min(2, std::countr_zero(unsigned(op.width / 8)));
        const auto encoding = write ? stores[size] : op.operation == Load ? loads[size] : signed_loads[size];
        const auto reg = Gpr(first, op.width == 64 || op.operation == LoadSigned64 ? 64 : 32);
        assembler_.emit(unprivileged ? encoding.unprivileged : unscaled ? encoding.unscaled : encoding.scaled,
                        reg, host);
    }

    void EmitPair(const Instruction& op, a64::Mem host, unsigned first, unsigned second, bool non_temporal) {
        using namespace aarch64::detail;
        using namespace a64::Inst;
        const bool write = op.operation == Store;
        if (op.word & (1u << 26)) {
            const auto id = non_temporal ? (write ? kIdStnp_v : kIdLdnp_v) : (write ? kIdStp_v : kIdLdp_v);
            assembler_.emit(id, VectorScalar(first, op.width), VectorScalar(second, op.width), host);
        } else if (op.operation == LoadSigned64) {
            assembler_.ldpsw(X(first), X(second), host);
        } else {
            const auto id = non_temporal ? (write ? kIdStnp : kIdLdnp) : (write ? kIdStp : kIdLdp);
            assembler_.emit(id, Gpr(first, op.width), Gpr(second, op.width), host);
        }
    }

    template <Kind kind, bool grouped>
    bool BuildNativeMemory(const Instruction& op, unsigned offset, bool keep_page) {
        using namespace aarch64::detail;
        constexpr bool pair = kind == Kind::LoadStorePair;
        constexpr bool indexed = kind == Kind::LoadStoreRegister;
        constexpr bool literal = kind == Kind::LoadLiteral;
        const bool write = op.operation == Store;
        if constexpr (grouped) {
            const auto reg = [&](unsigned guest) { return write ? Register(guest, true) : Destination(guest); };
            const auto first = reg(op.rd);
            const auto host = Mem(page, int32_t(op.immediate));
            if constexpr (pair) {
                EmitPair(op, host, first, reg(op.ra), op.mode == 0);
            } else {
                EmitTransfer(op, host, first, !(op.word & (1u << 24)), op.mode == Unprivileged);
            }
            return true;
        }
        const bool vector = op.word & (1 << 26);
        if (vector && (!FastArmVectorEnabled() || (pair && op.operation != Store && op.rd == op.ra)))
            return false;
        if (op.operation == Prefetch) {
            if (!literal && op.rn == 31) ValidateSp(offset, Register(31, true, true));
            return true;
        }
        const unsigned element_size = op.width / 8;
        const auto bytes = element_size * (pair ? 2 : 1);
        const auto displacement = std::bit_cast<int64_t>(op.immediate);
        const bool post_index = !literal && !indexed && op.mode == PostIndex;
        const bool writeback = post_index || (!literal && !indexed && op.mode == PreIndex);
        PrepareMemory(offset, write);
        const auto base = literal ? address : Register(op.rn, true, true);
        const auto stack_base = !literal && op.rn == 31;
        const bool stack_and_range = stack_base && !checked_sp_ && !indexed &&
                                     (post_index || !(displacement & 15));
        if (stack_base && !stack_and_range) ValidateSp(offset, base);
        const auto source = !indexed && (post_index || !displacement) ? base : address;
        if (literal) {
            LoadPackedOperands(offset, address);
            assembler_.sbfx(X(address), X(address), asmjit::imm(LiteralTargetShift), asmjit::imm(LiteralTargetBits));
            assembler_.lsl(X(address), X(address), asmjit::imm(2));
        } else if (indexed) {
            const auto index = Register(op.rm, true);
            const auto extend = asmjit::arm::Shift(asmjit::arm::ShiftOp(unsigned(asmjit::arm::ShiftOp::kUXTB) + op.mode),
                                                  op.shift);
            assembler_.add(X(address), X(base), Gpr(index, (op.mode & 3) == 3 ? 64 : 32), extend);
        } else if (source == address) {
            AddX(address, base, post_index ? 0 : displacement);
        }
        if (stack_and_range) {
            ValidateLowAddress(offset, source, 16);
            checked_sp_ = true;
        }
        const auto alignment_proven = [&](unsigned size) {
            return literal ? size <= 4 :
                             stack_base && !indexed && size <= 16 &&
                                 (post_index || !(displacement & (size - 1)));
        };
        const auto reused_page = ReusePage() ? TryRememberedPage(write, bytes, source) : std::optional<asmjit::Label>{};
        const bool aligned_only = FastArmAlignedMemoryEnabled() && bytes > 1 && (op.rn != 31 || !pair);
        const bool require_natural = FastArmSharedEnabled() && element_size > 1;
        bool checked_range = stack_and_range;
        if (!aligned_only && require_natural && !alignment_proven(element_size)) {
            ValidateLowAddress(offset, source, element_size);
            checked_range = true;
        }
        bool checked_page = false;
        if (!literal && !indexed && known_[op.rn]) {
            const auto specific = *known_[op.rn] + (post_index ? 0 : op.immediate);
            checked_range |= specific <= UINT32_MAX;
            checked_page = (specific & PageMask) <= PageBytes - bytes;
        }
        if (aligned_only && !alignment_proven(bytes)) {
            ValidateLowAddress(offset, source, bytes);
            checked_range = true;
        }
        const bool check_span = !aligned_only && (!require_natural || pair) && !alignment_proven(bytes) && !checked_page;
        TranslateTransfer(offset, write, checked_range, check_span, bytes, source);
        RememberPage(write, keep_page, source);
        if (reused_page) assembler_.bind(*reused_page);

        const auto transfer_reg = [&](unsigned guest) {
            return vector ? VectorRegister(guest, write, !write) :
                            write ? Register(guest, true) : Destination(guest);
        };
        const auto first = transfer_reg(op.rd);
        if (pair) {
            const auto second = transfer_reg(op.ra);
            assembler_.add(X(address), X(source), X(temp));
            EmitPair(op, Mem(address), first, second, false);
        } else {
            EmitTransfer(op, a64::ptr(X(source), X(temp)), first);
        }
        if (writeback) {
            const auto old = known_[op.rn];
            const bool preserves_sp_alignment = stack_base && checked_sp_ && !(op.immediate & 15);
            AddX(Destination(op.rn, false, true), base, displacement);
            checked_sp_ |= preserves_sp_alignment;
            if (old) known_[op.rn] = *old + op.immediate;
        }
        return true;
    }

    template <bool grouped = false>
    struct NativeMemoryBuilder {
        FastArmPrefix& emitter;
        const Instruction& op;
        unsigned offset;
        bool keep_page;

        template <Kind kind>
        bool memory() { return emitter.BuildNativeMemory<kind, grouped>(op, offset, keep_page); }
    };
