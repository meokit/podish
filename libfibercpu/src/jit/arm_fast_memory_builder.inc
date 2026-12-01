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
            Check(offset, 0xb5000000 | temp);
        }
        AddX(address, guest_base, lower);
        if (stack_and_range) {
            ValidateLowAddress(offset, address, 16);
            checked_sp_ = true;
        }
        ValidateSpan(offset, unsigned(upper - lower));
        Translate(offset, write, stack_and_range);
        RememberPage(write, NextMayReuse(block, current, write));
        Emit(0x8b000000 | (temp << 16) | (guest_base << 5) | page);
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

    template <Kind kind, bool grouped>
    bool BuildNativeMemory(const Instruction& op, unsigned offset, bool keep_page) {
        using namespace aarch64::detail;
        constexpr bool pair = kind == Kind::LoadStorePair;
        constexpr bool indexed = kind == Kind::LoadStoreRegister;
        constexpr bool literal = kind == Kind::LoadLiteral;
        const bool write = op.operation == Store;
        if constexpr (grouped) {
            auto word = Operand(op.word, 5, page);
            word = Operand(word, 0, write ? Register(op.rd, true) : Destination(op.rd));
            if constexpr (pair)
                word = Operand(word, 10, write ? Register(op.ra, true) : Destination(op.ra));
            Emit(word);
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
            Emit(0x93400000 | (LiteralTargetShift << 16) | ((LiteralTargetShift + LiteralTargetBits - 1) << 10) |
                 (address << 5) | address);
            Emit(0xd3400000 | (62 << 16) | (61 << 10) | (address << 5) | address);
        } else if (indexed) {
            const auto index = Register(op.rm, true);
            Emit(0x8b200000 | (index << 16) | (op.mode << 13) | (op.shift << 10) | (base << 5) | address);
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
        const auto reused_page = ReusePage() ? TryRememberedPage(write, bytes, source) : std::optional<size_t>{};
        const bool aligned_only = FastArmAlignedMemoryEnabled() && bytes > 1 && (op.rn != 31 || !pair);
        const bool require_natural = FastArmSharedEnabled() && element_size > 1;
        if (!aligned_only && require_natural && !alignment_proven(element_size)) {
            LowBits(temp, source, std::countr_zero(element_size));
            Check(offset, 0xb5000000 | temp);
        }
        bool checked_range = stack_and_range;
        bool checked_page = false;
        if (!literal && !indexed && known_[op.rn]) {
            const auto specific = *known_[op.rn] + (post_index ? 0 : op.immediate);
            checked_range |= specific <= UINT32_MAX;
            checked_page = (specific & PageMask) <= PageBytes - bytes;
        }
        if (aligned_only && !alignment_proven(bytes)) {
            ValidateLowAddress(offset, source, bytes);
            checked_range = true;
        } else if ((!require_natural || pair) && !alignment_proven(bytes) && !checked_page) {
            ValidateSpan(offset, bytes, source);
        }
        Translate(offset, write, checked_range, source);
        RememberPage(write, keep_page, source);
        if (reused_page) PatchForward(*reused_page);

        const auto transfer_reg = [&](unsigned guest) {
            return vector ? VectorRegister(guest, write, !write) :
                            write ? Register(guest, true) : Destination(guest);
        };
        const auto first = transfer_reg(op.rd);
        if (pair) {
            const auto second = transfer_reg(op.ra);
            Emit(0x8b000000 | (temp << 16) | (source << 5) | address);
            Emit(0x29000000 | (op.word & 0xc4400000) | (second << 10) | (address << 5) | first);
        } else {
            uint32_t shape = op.word & 0xc4c00000;
            if (literal) {
                const auto size = element_size == 16 ? 0 : std::countr_zero(element_size);
                const auto operation = element_size == 16 ? 3 : op.operation;
                shape = (uint32_t(size) << 30) | (uint32_t(operation) << 22) | (vector ? 1 << 26 : 0);
            }
            Emit(0x38206800 | shape | (temp << 16) | (source << 5) | first);
        }
        if (writeback) {
            const auto old = known_[op.rn];
            AddX(Destination(op.rn, false, true), base, displacement);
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
