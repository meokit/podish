#pragma once

#include "i386/exec_utils.h"
#include "i386/ops/builder_data.h"

namespace fiberish::i386::builder {

struct LinearMemoryOperand {
    uint32_t address;
};

template <RmOperandSpec Register>
FORCE_INLINE uint8_t RegisterNumber(uint8_t encoded) {
    if constexpr (Register >= RmOperandSpec::Reg0 && Register <= RmOperandSpec::Reg7)
        return uint8_t(Register) - uint8_t(RmOperandSpec::Reg0);
    return encoded;
}

template <AddrModeSpec Form = AddrModeSpec::Dynamic>
struct NativeDataBuilder {
    EmuState* state;
    GprCache& gpr;
    DecodedOp* op;
    mem::MicroTLB* utlb;

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithValue(RegisterOperand reg, Use use) {
        return use(ReadRegGeneric<T>(state, gpr, reg.number));
    }

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithValue(ImmediateOperand source, Use use) {
        return use(static_cast<T>(source.bits));
    }

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithValue(ModRmOperand rm, Use use) {
        const auto value = ReadModRM<T, OpOnTLBMiss::Restart, 1, Form>(state, gpr, op, rm.encoding, utlb);
        return value ? use(*value) : LogicFlow::RestartMemoryOp;
    }

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithValue(LinearMemoryOperand source, Use use) {
        const auto value = ReadMem<T, OpOnTLBMiss::Restart>(state, gpr, source.address, utlb, op);
        return value ? use(*value) : LogicFlow::RestartMemoryOp;
    }

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithValue(MoffsOperand source, Use use) {
        const auto value = ReadMem<T, OpOnTLBMiss::Restart>(state, gpr, Address(source), utlb, op);
        return value ? use(*value) : LogicFlow::RestartMemoryOp;
    }

    FORCE_INLINE uint32_t EffectiveAddress() { return ComputeEA(state, gpr, op); }

    template <class T, class Value>
    FORCE_INLINE LogicFlow Write(RegisterOperand dst, Value value) {
        WriteRegGeneric<T>(state, gpr, dst.number, static_cast<T>(value));
        return LogicFlow::Continue;
    }

    template <class T>
    FORCE_INLINE LogicFlow Write(ModRmOperand dst, T value) {
        if (!WriteModRM<T, OpOnTLBMiss::RetryRestartable, 1, Form>(state, gpr, op, dst.encoding, value, utlb))
            return LogicFlow::RetryMemoryOp;
        return LogicFlow::Continue;
    }

    template <class T>
    FORCE_INLINE LogicFlow Write(LinearMemoryOperand dst, T value) {
        if (!WriteMem<T, OpOnTLBMiss::RetryRestartable>(state, gpr, dst.address, value, utlb, op))
            return LogicFlow::RetryMemoryOp;
        return LogicFlow::Continue;
    }

    template <class T>
    FORCE_INLINE LogicFlow Write(MoffsOperand dst, T value) {
        if (!WriteMem<T, OpOnTLBMiss::RetryRestartable>(state, gpr, Address(dst), value, utlb, op))
            return LogicFlow::RetryMemoryOp;
        return LogicFlow::Continue;
    }

    template <class Source, class Destination, class Value>
    static FORCE_INLINE Destination Extend(Value value) {
        return static_cast<Destination>(static_cast<Source>(value));
    }

    template <class T>
    FORCE_INLINE LogicFlow PushValue(T value) {
        return Push<T, true>(state, gpr, value, utlb, op) ? LogicFlow::Continue : LogicFlow::RestartMemoryOp;
    }

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithPop(Use use, uint16_t adjustment = 0) {
        const auto value = Pop<T, true>(state, gpr, utlb, op);
        if (!value) return LogicFlow::RestartMemoryOp;
        if (adjustment) gpr.SetReg(state, ESP, gpr.GetReg(state, ESP) + adjustment);
        return use(*value);
    }

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithFramePop(Use use) {
        const uint32_t frame = gpr.GetReg(state, EBP);
        const uint32_t address = state->ctx.seg_base[3] + frame;
        const auto value = ReadMem<T, OpOnTLBMiss::BlockingRestartable>(state, gpr, address, utlb, op);
        if (!value) return LogicFlow::ExitOnCurrentEIP;
        gpr.SetReg(state, ESP, frame + sizeof(T));
        return use(*value);
    }

    template <class T>
    static FORCE_INLINE T SignMask(T value) {
        return static_cast<std::make_signed_t<T>>(value) < 0 ? static_cast<T>(-1) : T{0};
    }

    template <class T>
    static FORCE_INLINE T SaveExchangeValue(T value) {
        return value;
    }
    template <class T>
    static FORCE_INLINE T RestoreExchangeValue(T value) {
        return value;
    }

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithExchangeValue(RegisterOperand reg, Use use) {
        return WithValue<T>(reg, use);
    }

    template <class T>
    FORCE_INLINE LogicFlow WriteExchange(RegisterOperand reg, T value) {
        return Write<T>(reg, value);
    }

    template <class Use>
    static FORCE_INLINE LogicFlow Then(LogicFlow flow, Use use) {
        return flow == LogicFlow::Continue ? use() : flow;
    }

    template <class Use>
    static FORCE_INLINE LogicFlow When(bool condition, Use use) {
        return condition ? use() : LogicFlow::Continue;
    }

    template <class T>
    FORCE_INLINE LogicFlow WriteIf(bool condition, RegisterOperand dst, T value) {
        return condition ? Write<T>(dst, value) : LogicFlow::Continue;
    }

    static FORCE_INLINE uint8_t ConditionValue(bool condition) { return condition; }

private:
    FORCE_INLINE uint32_t Address(MoffsOperand mem) { return mem.displacement + state->ctx.seg_base[mem.segment]; }
};

template <AddrModeSpec Form>
struct NativeExchangeBuilder : NativeDataBuilder<Form> {
    ModRMRmwOperand<Form> operand;

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithExchangeValue(ModRmOperand, Use use) {
        constexpr auto policy = sizeof(T) == 1 ? OpOnTLBMiss::Restart : OpOnTLBMiss::BlockingRestartable;
        const auto value = operand.template Read<T, policy>(this->state, this->gpr, this->op, this->utlb);
        if (!value) {
            if constexpr (policy == OpOnTLBMiss::Restart) return LogicFlow::RestartMemoryOp;
            return LogicFlow::ExitOnCurrentEIP;
        }
        return use(*value);
    }

    template <class T>
    FORCE_INLINE LogicFlow WriteExchange(ModRmOperand, T value) {
        return operand.template Write<T, OpOnTLBMiss::BlockingRestartable>(this->state, this->gpr, this->op, value,
                                                                           this->utlb)
                   ? LogicFlow::Continue
                   : LogicFlow::ExitOnCurrentEIP;
    }
};

struct NativeIndirectControlBuilder : NativeDataBuilder<> {
    uint32_t* branch;

    using NativeDataBuilder<>::WithValue;

    template <class T, class Use>
    FORCE_INLINE LogicFlow WithValue(ModRmOperand rm, Use use) {
        const auto value = ReadModRM<T, OpOnTLBMiss::BlockingRestartable>(state, gpr, op, rm.encoding, utlb);
        return value ? use(*value) : LogicFlow::ExitOnCurrentEIP;
    }

    template <class T>
    FORCE_INLINE LogicFlow PushValue(T value) {
        return Push<T>(state, gpr, value, utlb, op) ? LogicFlow::Continue : LogicFlow::ExitOnCurrentEIP;
    }

    template <class T>
    static FORCE_INLINE T SaveBranchTarget(T target) {
        return target;
    }

    FORCE_INLINE LogicFlow JumpIndirect(uint32_t target) {
        *branch = target;
        return LogicFlow::Continue;
    }
};

template <AddrModeSpec Form = AddrModeSpec::Dynamic>
struct NativeControlBuilder : NativeDataBuilder<Form> {
    uint32_t* branch;

    FORCE_INLINE LogicFlow JumpRelative(uint32_t target) {
        *branch = target;
        return LogicFlow::ExitToBranch;
    }

    template <bool AdjustStack>
    FORCE_INLINE LogicFlow ReturnTo(uint32_t target) {
        *branch = target;
        if constexpr (AdjustStack) return LogicFlow::ExitToIndirectBranchWithDataSlot;
        return LogicFlow::ExitToIndirectBranch;
    }
};

}  // namespace fiberish::i386::builder
