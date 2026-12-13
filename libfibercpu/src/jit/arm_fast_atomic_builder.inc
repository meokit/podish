    static constexpr std::array<std::array<a64::Inst::Id, 4>, 4> kCasIds{{
        {a64::Inst::kIdCasb, a64::Inst::kIdCash, a64::Inst::kIdCas, a64::Inst::kIdCas},
        {a64::Inst::kIdCaslb, a64::Inst::kIdCaslh, a64::Inst::kIdCasl, a64::Inst::kIdCasl},
        {a64::Inst::kIdCasab, a64::Inst::kIdCasah, a64::Inst::kIdCasa, a64::Inst::kIdCasa},
        {a64::Inst::kIdCasalb, a64::Inst::kIdCasalh, a64::Inst::kIdCasal, a64::Inst::kIdCasal},
    }};

    static constexpr std::array<std::array<std::array<a64::Inst::Id, 4>, 4>, 9> kAtomicIds{{
        // 0: LDADD
        {{
            {a64::Inst::kIdLdaddb, a64::Inst::kIdLdaddh, a64::Inst::kIdLdadd, a64::Inst::kIdLdadd},
            {a64::Inst::kIdLdaddlb, a64::Inst::kIdLdaddlh, a64::Inst::kIdLdaddl, a64::Inst::kIdLdaddl},
            {a64::Inst::kIdLdaddab, a64::Inst::kIdLdaddah, a64::Inst::kIdLdadda, a64::Inst::kIdLdadda},
            {a64::Inst::kIdLdaddalb, a64::Inst::kIdLdaddalh, a64::Inst::kIdLdaddal, a64::Inst::kIdLdaddal},
        }},
        // 1: LDCLR
        {{
            {a64::Inst::kIdLdclrb, a64::Inst::kIdLdclrh, a64::Inst::kIdLdclr, a64::Inst::kIdLdclr},
            {a64::Inst::kIdLdclrlb, a64::Inst::kIdLdclrlh, a64::Inst::kIdLdclrl, a64::Inst::kIdLdclrl},
            {a64::Inst::kIdLdclrab, a64::Inst::kIdLdclrah, a64::Inst::kIdLdclra, a64::Inst::kIdLdclra},
            {a64::Inst::kIdLdclralb, a64::Inst::kIdLdclralh, a64::Inst::kIdLdclral, a64::Inst::kIdLdclral},
        }},
        // 2: LDEOR
        {{
            {a64::Inst::kIdLdeorb, a64::Inst::kIdLdeorh, a64::Inst::kIdLdeor, a64::Inst::kIdLdeor},
            {a64::Inst::kIdLdeorlb, a64::Inst::kIdLdeorlh, a64::Inst::kIdLdeorl, a64::Inst::kIdLdeorl},
            {a64::Inst::kIdLdeorab, a64::Inst::kIdLdeorah, a64::Inst::kIdLdeora, a64::Inst::kIdLdeora},
            {a64::Inst::kIdLdeoralb, a64::Inst::kIdLdeoralh, a64::Inst::kIdLdeoral, a64::Inst::kIdLdeoral},
        }},
        // 3: LDSET
        {{
            {a64::Inst::kIdLdsetb, a64::Inst::kIdLdseth, a64::Inst::kIdLdset, a64::Inst::kIdLdset},
            {a64::Inst::kIdLdsetlb, a64::Inst::kIdLdsetlh, a64::Inst::kIdLdsetl, a64::Inst::kIdLdsetl},
            {a64::Inst::kIdLdsetab, a64::Inst::kIdLdsetah, a64::Inst::kIdLdseta, a64::Inst::kIdLdseta},
            {a64::Inst::kIdLdsetalb, a64::Inst::kIdLdsetalh, a64::Inst::kIdLdsetal, a64::Inst::kIdLdsetal},
        }},
        // 4: LDSMAX
        {{
            {a64::Inst::kIdLdsmaxb, a64::Inst::kIdLdsmaxh, a64::Inst::kIdLdsmax, a64::Inst::kIdLdsmax},
            {a64::Inst::kIdLdsmaxlb, a64::Inst::kIdLdsmaxlh, a64::Inst::kIdLdsmaxl, a64::Inst::kIdLdsmaxl},
            {a64::Inst::kIdLdsmaxab, a64::Inst::kIdLdsmaxah, a64::Inst::kIdLdsmaxa, a64::Inst::kIdLdsmaxa},
            {a64::Inst::kIdLdsmaxalb, a64::Inst::kIdLdsmaxalh, a64::Inst::kIdLdsmaxal, a64::Inst::kIdLdsmaxal},
        }},
        // 5: LDSMIN
        {{
            {a64::Inst::kIdLdsminb, a64::Inst::kIdLdsminh, a64::Inst::kIdLdsmin, a64::Inst::kIdLdsmin},
            {a64::Inst::kIdLdsminlb, a64::Inst::kIdLdsminlh, a64::Inst::kIdLdsminl, a64::Inst::kIdLdsminl},
            {a64::Inst::kIdLdsminab, a64::Inst::kIdLdsminah, a64::Inst::kIdLdsmina, a64::Inst::kIdLdsmina},
            {a64::Inst::kIdLdsminalb, a64::Inst::kIdLdsminalh, a64::Inst::kIdLdsminal, a64::Inst::kIdLdsminal},
        }},
        // 6: LDUMAX
        {{
            {a64::Inst::kIdLdumaxb, a64::Inst::kIdLdumaxh, a64::Inst::kIdLdumax, a64::Inst::kIdLdumax},
            {a64::Inst::kIdLdumaxlb, a64::Inst::kIdLdumaxlh, a64::Inst::kIdLdumaxl, a64::Inst::kIdLdumaxl},
            {a64::Inst::kIdLdumaxab, a64::Inst::kIdLdumaxah, a64::Inst::kIdLdumaxa, a64::Inst::kIdLdumaxa},
            {a64::Inst::kIdLdumaxalb, a64::Inst::kIdLdumaxalh, a64::Inst::kIdLdumaxal, a64::Inst::kIdLdumaxal},
        }},
        // 7: LDUMIN
        {{
            {a64::Inst::kIdLduminb, a64::Inst::kIdLduminh, a64::Inst::kIdLdumin, a64::Inst::kIdLdumin},
            {a64::Inst::kIdLduminlb, a64::Inst::kIdLduminlh, a64::Inst::kIdLduminl, a64::Inst::kIdLduminl},
            {a64::Inst::kIdLduminab, a64::Inst::kIdLduminah, a64::Inst::kIdLdumina, a64::Inst::kIdLdumina},
            {a64::Inst::kIdLduminalb, a64::Inst::kIdLduminalh, a64::Inst::kIdLduminal, a64::Inst::kIdLduminal},
        }},
        // 8: SWP
        {{
            {a64::Inst::kIdSwpb, a64::Inst::kIdSwph, a64::Inst::kIdSwp, a64::Inst::kIdSwp},
            {a64::Inst::kIdSwplb, a64::Inst::kIdSwplh, a64::Inst::kIdSwpl, a64::Inst::kIdSwpl},
            {a64::Inst::kIdSwpab, a64::Inst::kIdSwpah, a64::Inst::kIdSwpa, a64::Inst::kIdSwpa},
            {a64::Inst::kIdSwpalb, a64::Inst::kIdSwpalh, a64::Inst::kIdSwpal, a64::Inst::kIdSwpal},
        }},
    }};

    static constexpr std::array<a64::Inst::Id, 4> kLdarIds{
        a64::Inst::kIdLdarb, a64::Inst::kIdLdarh, a64::Inst::kIdLdar, a64::Inst::kIdLdar,
    };

    // Use explicit Inst::Id values because asmjit's stlr*() helpers alias kIdStllr.
    static constexpr std::array<a64::Inst::Id, 4> kStlrIds{
        a64::Inst::kIdStlrb, a64::Inst::kIdStlrh, a64::Inst::kIdStlr, a64::Inst::kIdStlr,
    };

    void TranslateAtomicReadWrite(unsigned offset, unsigned source) {
        ShiftPage(page, source, 12);
        assembler_.ldr(X(temp), a64::ptr(X(flat), X(page), a64::lsl(3)));
        Check(offset, Zero(temp));
        uses_store_table_ = true;
        if (!store_table_loaded_) {
            AddX(store_table, flat, mem::ArmFlatTlb::PageCount * sizeof(uintptr_t));
            store_table_loaded_ = true;
        }
        assembler_.ldr(X(temp), a64::ptr(X(store_table), X(page), a64::lsl(3)));
        Check(offset, Zero(temp));
    }

    void TranslateAtomicAddress(unsigned offset, unsigned base, unsigned base_guest, unsigned size, bool need_read,
                                bool need_write) {
        translated_write_.reset();
        const unsigned align = base_guest == 31 ? 16u : size;
        ValidateLowAddress(offset, base, align);
        if (base_guest == 31) checked_sp_ = true;
        if (need_read && need_write)
            TranslateAtomicReadWrite(offset, base);
        else
            Translate(offset, need_write, true, base);
        assembler_.add(X(address), X(base), X(temp));
    }

    bool BuildNativeSystem(const Instruction& op) {
        using namespace aarch64::detail;
        if (!FastArmAtomicsEnabled()) return false;
        switch (DecodeSystemOp(op.word)) {
            case SystemOp::Hint:
                return true;
            case SystemOp::ClearExclusive:
                assembler_.strb(a64::wzr, Mem(state, offsetof(aarch64::State, exclusive_size)));
                checked_monitor_ = true;
                return true;
            case SystemOp::DataBarrier: {
                const unsigned crm = Field(op.word, 8, 4);
                if ((op.word & 0xfffff0ffu) == 0xd503309fu)
                    assembler_.dsb(asmjit::imm(crm));
                else
                    assembler_.dmb(asmjit::imm(crm));
                return true;
            }
            default:
                return false;
        }
    }

    bool BuildNativeExclusive(const Instruction& op, unsigned offset) {
        using namespace aarch64::detail;
        if (!FastArmAtomicsEnabled()) return false;
        const unsigned size = op.width / 8;
        const unsigned size_idx = std::countr_zero(size);
        const unsigned reg_width = op.width == 64 ? 64u : 32u;

        if (op.mode == Ordered || op.mode == Acquire) {
            const bool load = op.operation == Load;
            PrepareMemory(offset, !load);
            const auto base = Register(op.rn, true, true);
            TranslateAtomicAddress(offset, base, op.rn, size, load, !load);
            if (load) {
                const auto dest = Destination(op.rd);
                assembler_.emit(kLdarIds[size_idx], Gpr(dest, reg_width), Mem(address));
            } else {
                const auto src = Register(op.rd, true);
                assembler_.emit(kStlrIds[size_idx], Gpr(src, reg_width), Mem(address));
            }
            return true;
        }

        if (op.mode == CompareSwap) {
            if (!HostArmLseSupported()) return false;
            const unsigned order = (Field(op.word, 22, 1) << 1) | Field(op.word, 15, 1);
            PrepareMemory(offset, true);
            const auto base = Register(op.rn, true, true);
            TranslateAtomicAddress(offset, base, op.rn, size, true, true);
            const auto desired = Register(op.rd, true);
            const auto expected = Destination(op.rm, true);
            assembler_.emit(kCasIds[order][size_idx], Gpr(expected, reg_width), Gpr(desired, reg_width), Mem(address));
            return true;
        }

        if (op.mode == Exclusive) {
            static_assert(offsetof(aarch64::State, exclusive_value) % 8 == 0);
            const bool ordered = Field(op.word, 15, 1) != 0;
            if (op.operation == Load) {
                PrepareMemory(offset, false);
                const auto base = Register(op.rn, true, true);
                TranslateAtomicAddress(offset, base, op.rn, size, true, false);
                if (ordered) {
                    assembler_.emit(kLdarIds[size_idx], Gpr(temp, reg_width), Mem(address));
                } else {
                    switch (size) {
                        case 1:
                            assembler_.ldrb(W(temp), Mem(address));
                            break;
                        case 2:
                            assembler_.ldrh(W(temp), Mem(address));
                            break;
                        case 4:
                            assembler_.ldr(W(temp), Mem(address));
                            break;
                        default:
                            LoadX(temp, address, 0);
                            break;
                    }
                }
                StoreX(base, state, offsetof(aarch64::State, exclusive_address));
                StoreX(temp, state, offsetof(aarch64::State, exclusive_value));
                assembler_.movz(W(page), asmjit::imm(size));
                assembler_.strb(W(page), Mem(state, offsetof(aarch64::State, exclusive_size)));
                checked_monitor_ = false;
                if (op.rd != 31) {
                    const auto dest = Destination(op.rd);
                    assembler_.mov(X(dest), X(temp));
                }
                return true;
            }

            if (!HostArmLseSupported()) return false;
            if ((op.rm != 31 && op.rm == op.rd) || (op.rn != 31 && op.rm == op.rn)) return false;
            PrepareMemory(offset, false);
            const auto base = Register(op.rn, true, true);
            translated_write_.reset();
            ValidateLowAddress(offset, base, op.rn == 31 ? 16u : size);
            if (op.rn == 31) checked_sp_ = true;
            // Bail out to the slow handler when the monitor does not match so
            // unmatched stores keep returning 1 without faulting on bad pages.
            assembler_.ldrb(W(temp), Mem(state, offsetof(aarch64::State, exclusive_size)));
            assembler_.sub(W(temp), W(temp), asmjit::imm(size));
            Check(offset, Zero(temp, true, 32));
            LoadX(temp, state, offsetof(aarch64::State, exclusive_address));
            assembler_.eor(X(temp), X(temp), X(base));
            Check(offset, Zero(temp, true));
            TranslateAtomicReadWrite(offset, base);
            assembler_.add(X(address), X(base), X(temp));
            assembler_.strb(a64::wzr, Mem(state, offsetof(aarch64::State, exclusive_size)));
            checked_monitor_ = true;
            switch (size) {
                case 1:
                    assembler_.ldrb(W(temp), Mem(state, offsetof(aarch64::State, exclusive_value)));
                    break;
                case 2:
                    assembler_.ldrh(W(temp), Mem(state, offsetof(aarch64::State, exclusive_value)));
                    break;
                case 4:
                    assembler_.ldr(W(temp), Mem(state, offsetof(aarch64::State, exclusive_value)));
                    break;
                default:
                    LoadX(temp, state, offsetof(aarch64::State, exclusive_value));
                    break;
            }
            assembler_.mov(X(page), X(temp));
            const auto desired = Register(op.rd, true);
            // Upgrade to acquire / acq_rel CAS so an ABA match cannot bypass
            // acquire ordering from a preceding LDAXR before a critical section.
            const unsigned cas_order = ordered ? 3u : 2u;
            assembler_.emit(kCasIds[cas_order][size_idx], Gpr(temp, reg_width), Gpr(desired, reg_width), Mem(address));
            if (op.rm != 31) {
                const auto status = Destination(op.rm);
                assembler_.eor(X(temp), X(temp), X(page));
                const auto failed = Jump(Zero(temp, true));
                assembler_.movz(W(status), asmjit::imm(0));
                const auto done = Jump({});
                assembler_.bind(failed);
                assembler_.movz(W(status), asmjit::imm(1));
                assembler_.bind(done);
            }
            return true;
        }

        return false;
    }

    bool BuildNativeAtomic(const Instruction& op, unsigned offset) {
        using namespace aarch64::detail;
        if (!FastArmAtomicsEnabled() || !HostArmLseSupported() || op.operation > 8) return false;
        const unsigned size = op.width / 8;
        const unsigned size_idx = std::countr_zero(size);
        const unsigned reg_width = op.width == 64 ? 64u : 32u;
        const unsigned order = (Field(op.word, 23, 1) << 1) | Field(op.word, 22, 1);
        PrepareMemory(offset, true);
        const auto base = Register(op.rn, true, true);
        TranslateAtomicAddress(offset, base, op.rn, size, true, true);
        const auto operand = Register(op.rm, true);
        const auto dest = Destination(op.rd);
        assembler_.emit(kAtomicIds[op.operation][order][size_idx], Gpr(operand, reg_width), Gpr(dest, reg_width),
                        Mem(address));
        return true;
    }
