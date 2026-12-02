#include "i386/dispatch.h"
#include "mem/i386_atomic.h"

namespace fiberish {
namespace {

enum class LockedKind : uint8_t {
    Add,
    Or,
    Adc,
    Sbb,
    And,
    Sub,
    Xor,
    Immediate,
    SignedImmediate,
    NotNeg,
    IncDec,
    Xchg,
    Xadd,
    Cmpxchg,
    Cmpxchg8b,
    Bts,
    Btr,
    Btc,
    BitImmediate,
};

template <typename T>
bool PreflightLockedMemory(EmuState* state, uint32_t address) {
    const uint32_t last = address + sizeof(T) - 1;
    const bool crosses = ((address ^ last) & ~mem::PAGE_MASK) != 0;
    constexpr auto rw = mem::Property::Read | mem::Property::Write;
    if (!state->mmu.resolve_ptr(address, mem::Property::Read) ||
        (crosses && !state->mmu.resolve_ptr(last, mem::Property::Read)) ||
        !state->mmu.resolve_ptr(address, mem::Property::Write) ||
        (crosses && !state->mmu.resolve_ptr(last, mem::Property::Write)))
        return false;

    // A returning callback on either page may have changed the other mapping.
    if (state->status != EmuStatus::Running || state->eip_dirty) return false;
    if (!state->mmu.resolve_safe_for_read(address, rw) || (crosses && !state->mmu.resolve_safe_for_read(last, rw))) {
        state->status = EmuStatus::Yield;
        return false;
    }
    return true;
}

template <typename T>
T LockedArithmetic(EmuState* state, LockedKind kind, uint64_t& flags, T previous, T source) {
    switch (kind) {
        case LockedKind::Add:
            return AluAdd(state, flags, previous, source);
        case LockedKind::Or:
            return AluOr(state, flags, previous, source);
        case LockedKind::Adc:
            return AluAdc(state, flags, previous, source);
        case LockedKind::Sbb:
            return AluSbb(state, flags, previous, source);
        case LockedKind::And:
            return AluAnd(state, flags, previous, source);
        case LockedKind::Sub:
            return AluSub(state, flags, previous, source);
        case LockedKind::Xor:
            return AluXor(state, flags, previous, source);
        default:
            __builtin_unreachable();
    }
}

template <typename T, LockedKind Kind>
LogicFlow ExecuteLocked(LogicFuncParams) {
    const uint8_t reg = (operand_modrm >> 3) & 7;
    auto address = ComputeLinearAddress(state, gpr, op);
    constexpr unsigned bits = sizeof(T) * 8;
    unsigned bit = 0;
    if constexpr (Kind == LockedKind::Bts || Kind == LockedKind::Btr || Kind == LockedKind::Btc) {
        // Register offsets address a signed string of full-width operands.
        const auto index = static_cast<std::make_signed_t<T>>(gpr.GetReg(state, reg));
        const auto word = index >> std::countr_zero(bits);
        address += static_cast<uint32_t>(word * static_cast<int>(sizeof(T)));
        bit = static_cast<unsigned>(index) & (bits - 1);
    } else if constexpr (Kind == LockedKind::BitImmediate) {
        bit = imm & (bits - 1);
    }

    mem::I386AtomicTarget native;
    const uint32_t last = address + sizeof(T) - 1;
    if (((address ^ last) & ~mem::PAGE_MASK) == 0) {
        if (auto* host = state->mmu.resolve_i386_atomic_ptr(address))
            native = mem::PrepareI386AtomicTarget<T>(host, address);
    }
    if (!native && state->i386_parallel_guest) {
        // No per-address lock can exclude a concurrently executing ordinary
        // access, including one through an alias. Replay with all lanes joined.
        state->RequestI386OwnerRetry();
        return LogicFlow::ExitOnCurrentEIP;
    }

    if (!native) {
        CommitFlagsCache(state, flags_cache);
        if (!AccessGuestMemSlow<true>(state, gpr, op, [&] { return PreflightLockedMemory<T>(state, address); }))
            return LogicFlow::ExitOnCurrentEIP;
    }

    T source = 0;
    T expected = 0;
    if constexpr (Kind == LockedKind::Cmpxchg8b) {
        source = (uint64_t{gpr.GetReg(state, ECX)} << 32) | gpr.GetReg(state, EBX);
        expected = (uint64_t{gpr.GetReg(state, EDX)} << 32) | gpr.GetReg(state, EAX);
    } else if constexpr (Kind == LockedKind::Immediate) {
        source = static_cast<T>(imm);
    } else if constexpr (Kind == LockedKind::SignedImmediate) {
        source = static_cast<T>(static_cast<int8_t>(imm));
    } else if constexpr (Kind == LockedKind::Xchg || Kind == LockedKind::Xadd || Kind == LockedKind::Cmpxchg ||
                         Kind <= LockedKind::Xor) {
        source = ReadRegGeneric<T>(state, gpr, reg);
        if constexpr (Kind == LockedKind::Cmpxchg) expected = ReadRegGeneric<T>(state, gpr, EAX);
    }

    uint64_t output_flags = flags_cache;
    const auto transform = [&](T previous) -> T {
        output_flags = flags_cache;
        if constexpr (Kind == LockedKind::Cmpxchg8b || Kind == LockedKind::Cmpxchg) {
            const bool equal = previous == expected;
            if constexpr (Kind == LockedKind::Cmpxchg8b)
                AssignZF(output_flags, equal);
            else
                AluSub(state, output_flags, expected, previous);
            // Comparison failure still performs a locked write cycle.
            return equal ? source : previous;
        } else if constexpr (Kind == LockedKind::Xchg) {
            return source;
        } else if constexpr (Kind == LockedKind::Xadd) {
            return AluAdd(state, output_flags, previous, source);
        } else if constexpr (Kind == LockedKind::NotNeg) {
            return reg == 2 ? static_cast<T>(~previous) : AluSub(state, output_flags, T{0}, previous);
        } else if constexpr (Kind == LockedKind::IncDec) {
            return AluIncDec(state, output_flags, previous, reg == 1);
        } else if constexpr (Kind == LockedKind::Bts || Kind == LockedKind::Btr || Kind == LockedKind::Btc ||
                             Kind == LockedKind::BitImmediate) {
            const auto mask = static_cast<T>(uint32_t{1} << bit);
            AssignCF(output_flags, (previous & mask) != 0);
            if (Kind == LockedKind::Bts || (Kind == LockedKind::BitImmediate && reg == 5)) return previous | mask;
            if (Kind == LockedKind::Btr || (Kind == LockedKind::BitImmediate && reg == 6)) return previous & ~mask;
            return previous ^ mask;
        } else if constexpr (Kind == LockedKind::Immediate || Kind == LockedKind::SignedImmediate) {
            return LockedArithmetic(state, static_cast<LockedKind>(reg), output_flags, previous, source);
        } else {
            return LockedArithmetic(state, Kind, output_flags, previous, source);
        }
    };

    T previous;
    if (native) {
        if constexpr (Kind == LockedKind::Xchg) {
            previous = mem::I386NativeLockedExchange<T, false>(native, source);
        } else if constexpr (Kind == LockedKind::Xadd || Kind == LockedKind::Add || Kind == LockedKind::IncDec) {
            const auto delta = Kind == LockedKind::IncDec ? (reg == 1 ? static_cast<T>(-1) : T{1}) : source;
            previous = mem::I386NativeLockedExchange<T, true>(native, delta);
            transform(previous);
        } else if constexpr (Kind == LockedKind::Cmpxchg || Kind == LockedKind::Cmpxchg8b) {
            previous = mem::I386NativeLockedCompareExchange(native, expected, source);
            transform(previous);
        } else {
            previous = mem::I386NativeLockedRmw<T>(native, transform);
        }
    } else {
        const auto result = AccessGuestMemSlow<true>(state, gpr, op, [&] { return state->mmu.read_slow<T>(address); });
        if (!result || state->status != EmuStatus::Running || state->eip_dirty) return LogicFlow::ExitOnCurrentEIP;
        previous = *result;
        const auto replacement = transform(previous);
        if (!AccessGuestMemSlow<true>(state, gpr, op, [&] { return state->mmu.write_slow<T>(address, replacement); }))
            return LogicFlow::ExitOnCurrentEIP;
    }

    flags_cache = output_flags;
    if constexpr (Kind == LockedKind::Xchg || Kind == LockedKind::Xadd) {
        WriteRegGeneric<T>(state, gpr, reg, previous);
    } else if constexpr (Kind == LockedKind::Cmpxchg) {
        if (expected != previous) WriteRegGeneric<T>(state, gpr, EAX, previous);
    } else if constexpr (Kind == LockedKind::Cmpxchg8b) {
        if (expected != previous) {
            gpr.SetReg(state, EAX, static_cast<uint32_t>(previous));
            gpr.SetReg(state, EDX, static_cast<uint32_t>(previous >> 32));
        }
    }
    return LogicFlow::Continue;
}

template <LockedKind Kind, bool Byte = false>
LogicFlow LockedLogic(LogicFuncParams) {
    if constexpr (Kind == LockedKind::Cmpxchg8b)
        return ExecuteLocked<uint64_t, Kind>(LogicPassParams);
    else if constexpr (Byte)
        return ExecuteLocked<uint8_t, Kind>(LogicPassParams);
    else if (op->GetPrefixes().flags.opsize)
        return ExecuteLocked<uint16_t, Kind>(LogicPassParams);
    else
        return ExecuteLocked<uint32_t, Kind>(LogicPassParams);
}

template <LockedKind Kind, bool Byte = false>
HandlerFunc LockedHandler(bool extra_slot) {
    return extra_slot ? DispatchWrapper<LockedLogic<Kind, Byte>, OperandSpec::SlotBound<2>>
                      : DispatchWrapper<LockedLogic<Kind, Byte>, OperandSpec::SlotBound<1>>;
}

}  // namespace

HandlerFunc GetI386AtomicHandler(uint16_t opcode, bool extra_slot) {
    if (opcode <= 0x31) {
        constexpr std::array<HandlerFunc (*)(bool), 7> byte{
            LockedHandler<LockedKind::Add, true>, LockedHandler<LockedKind::Or, true>,
            LockedHandler<LockedKind::Adc, true>, LockedHandler<LockedKind::Sbb, true>,
            LockedHandler<LockedKind::And, true>, LockedHandler<LockedKind::Sub, true>,
            LockedHandler<LockedKind::Xor, true>};
        constexpr std::array<HandlerFunc (*)(bool), 7> wide{
            LockedHandler<LockedKind::Add>, LockedHandler<LockedKind::Or>,  LockedHandler<LockedKind::Adc>,
            LockedHandler<LockedKind::Sbb>, LockedHandler<LockedKind::And>, LockedHandler<LockedKind::Sub>,
            LockedHandler<LockedKind::Xor>};
        return ((opcode & 1) ? wide : byte)[opcode >> 3](extra_slot);
    }
    switch (opcode) {
        case 0x80:
        case 0x82:
            return LockedHandler<LockedKind::Immediate, true>(extra_slot);
        case 0x81:
            return LockedHandler<LockedKind::Immediate>(extra_slot);
        case 0x83:
            return LockedHandler<LockedKind::SignedImmediate>(extra_slot);
        case 0x86:
            return LockedHandler<LockedKind::Xchg, true>(extra_slot);
        case 0x87:
            return LockedHandler<LockedKind::Xchg>(extra_slot);
        case 0xf6:
            return LockedHandler<LockedKind::NotNeg, true>(extra_slot);
        case 0xf7:
            return LockedHandler<LockedKind::NotNeg>(extra_slot);
        case 0xfe:
            return LockedHandler<LockedKind::IncDec, true>(extra_slot);
        case 0xff:
            return LockedHandler<LockedKind::IncDec>(extra_slot);
        case 0x1ab:
            return LockedHandler<LockedKind::Bts>(extra_slot);
        case 0x1b3:
            return LockedHandler<LockedKind::Btr>(extra_slot);
        case 0x1bb:
            return LockedHandler<LockedKind::Btc>(extra_slot);
        case 0x1ba:
            return LockedHandler<LockedKind::BitImmediate>(extra_slot);
        case 0x1c0:
            return LockedHandler<LockedKind::Xadd, true>(extra_slot);
        case 0x1c1:
            return LockedHandler<LockedKind::Xadd>(extra_slot);
        case 0x1b0:
            return LockedHandler<LockedKind::Cmpxchg, true>(extra_slot);
        case 0x1b1:
            return LockedHandler<LockedKind::Cmpxchg>(extra_slot);
        case 0x1c7:
            return LockedHandler<LockedKind::Cmpxchg8b>(extra_slot);
        default:
            __builtin_unreachable();
    }
}

bool IsI386AtomicInstruction(const DecodedInstruction& op) {
    return op.prefixes.flags.lock || op.handler == LockedHandler<LockedKind::Xchg, true>(false) ||
           op.handler == LockedHandler<LockedKind::Xchg>(false);
}

}  // namespace fiberish
