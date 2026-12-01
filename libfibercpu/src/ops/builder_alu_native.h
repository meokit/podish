#pragma once

#include <type_traits>

#include "builder_alu.h"
#include "ops_carry_rmw_impl.h"

namespace fiberish::i386::builder {

template <typename T, bool update_flags, AddrModeSpec form, bool rmw, bool blocking_write = false>
class NativeAluBuilder {
    struct NoRmw {};
    using Destination = std::conditional_t<rmw, ModRMRmwOperand<form>, NoRmw>;

    EmuState* state_;
    DecodedOp* op_;
    mem::MicroTLB* tlb_;
    GprCache& gpr_;
    uint64_t& flags_;
    uint64_t updated_flags_;
    uint32_t immediate_;
    uint8_t modrm_;
    [[no_unique_address]] Destination destination_;

    static FORCE_INLINE Destination BindDestination(EmuState* state, GprCache& gpr, DecodedOp* op, uint8_t modrm) {
        if constexpr (rmw)
            return Destination{state, gpr, op, modrm};
        else
            return {};
    }

public:
    FORCE_INLINE NativeAluBuilder(EmuState* state, DecodedOp* op, mem::MicroTLB* tlb, GprCache& gpr, uint64_t& flags,
                                  uint32_t immediate, uint8_t modrm)
        : state_(state),
          op_(op),
          tlb_(tlb),
          gpr_(gpr),
          flags_(flags),
          updated_flags_(flags),
          immediate_(immediate),
          modrm_(modrm),
          destination_(BindDestination(state, gpr, op, modrm)) {}

    FORCE_INLINE NativeAluBuilder(EmuState* state, DecodedOp* op, mem::MicroTLB* tlb, GprCache& gpr, uint64_t& flags,
                                  const Destination& destination)
        requires rmw
        : state_(state),
          op_(op),
          tlb_(tlb),
          gpr_(gpr),
          flags_(flags),
          updated_flags_(flags),
          immediate_(0),
          modrm_(0),
          destination_(destination) {}

    template <AluOperation, AluOperand, AluOperand>
    FORCE_INLINE void Begin() {}

    template <AluOperand operand, AluInput>
    FORCE_INLINE MemResult<T> Read() {
        if constexpr (operand == AluOperand::Rm) {
            if constexpr (rmw) {
                return destination_.template Read<T, OpOnTLBMiss::Restart>(state_, gpr_, op_, tlb_);
            } else {
                return ReadModRM<T, OpOnTLBMiss::Restart, 1, form>(state_, gpr_, op_, modrm_, tlb_);
            }
        } else if constexpr (operand == AluOperand::Register) {
            return ReadRegGeneric<T>(state_, gpr_, (modrm_ >> 3) & 7);
        } else if constexpr (operand == AluOperand::Accumulator) {
            return ReadRegGeneric<T>(state_, gpr_, EAX);
        } else if constexpr (operand == AluOperand::Immediate) {
            return static_cast<T>(immediate_);
        } else {
            static_assert(operand == AluOperand::One);
            return T{1};
        }
    }

    template <AluOperation operation>
    FORCE_INLINE T Compute(T left, T right) {
        if constexpr (operation == AluOperation::Add)
            return AluAdd<T, update_flags>(state_, updated_flags_, left, right);
        if constexpr (operation == AluOperation::Or) return AluOr<T, update_flags>(state_, updated_flags_, left, right);
        if constexpr (operation == AluOperation::Adc)
            return AluAdc<T, update_flags>(state_, updated_flags_, left, right);
        if constexpr (operation == AluOperation::Sbb)
            return AluSbb<T, update_flags>(state_, updated_flags_, left, right);
        if constexpr (operation == AluOperation::And || operation == AluOperation::Test)
            return AluAnd<T, update_flags>(state_, updated_flags_, left, right);
        if constexpr (operation == AluOperation::Subtract || operation == AluOperation::Compare)
            return AluSub<T, update_flags>(state_, updated_flags_, left, right);
        if constexpr (operation == AluOperation::Xor)
            return AluXor<T, update_flags>(state_, updated_flags_, left, right);
        if constexpr (operation == AluOperation::Increment || operation == AluOperation::Decrement)
            return AluIncDec<T, update_flags>(state_, updated_flags_, left, operation == AluOperation::Decrement);
    }

    template <AluOperand operand>
    FORCE_INLINE LogicFlow Write(T result) {
        if constexpr (operand == AluOperand::Rm) {
            static_assert(rmw);
            if constexpr (blocking_write) {
                return destination_.template Write<T, OpOnTLBMiss::BlockingRestartable>(state_, gpr_, op_, result, tlb_)
                           ? LogicFlow::Continue
                           : LogicFlow::ExitOnCurrentEIP;
            }
            return destination_.WriteRmw(state_, gpr_, op_, result, tlb_);
        } else {
            static_assert(operand == AluOperand::Register || operand == AluOperand::Accumulator);
            const auto reg = operand == AluOperand::Accumulator ? EAX : (modrm_ >> 3) & 7;
            WriteRegGeneric<T>(state_, gpr_, reg, result);
            return LogicFlow::Continue;
        }
    }

    template <AluOperation operation>
    FORCE_INLINE LogicFlow CarryRmw(T left, T right)
        requires rmw
    {
        static_assert(AluConsumesCarry<operation>);
        constexpr auto kind = operation == AluOperation::Adc ? CarryRmwKind::Adc : CarryRmwKind::Sbb;
        return ExecuteCarryRmw<kind, T, update_flags>(state_, gpr_, op_, destination_, left, right, tlb_, flags_);
    }

    static constexpr bool Succeeded(LogicFlow flow) { return flow == LogicFlow::Continue; }
    static constexpr LogicFlow ReadFailed() { return LogicFlow::RestartMemoryOp; }

    template <AluOperation>
    FORCE_INLINE LogicFlow CommitFlags() {
        if constexpr (update_flags) flags_ = updated_flags_;
        return LogicFlow::Continue;
    }
};

// The LLVM template compiler must keep symbolic flag producers in the
// operation body. A large dispatch lambda can get outlined at -O1.
template <class Builder, typename T>
struct FinishNativeRmAlu {
    Builder& builder;
    T left;
    T right;

    template <AluOperation operation>
    FORCE_INLINE LogicFlow operator()() const {
        return FinishAlu<operation, AluOperand::Rm>(builder, left, right);
    }
};

template <typename T, AluOperation operation, AluOperand destination, AluOperand source, bool update_flags = true,
          AddrModeSpec form = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow RunNativeAlu(LogicFuncParams) {
    constexpr bool rmw = destination == AluOperand::Rm && AluWrites<operation>;
    NativeAluBuilder<T, update_flags, form, rmw> builder{state, op, utlb, gpr, flags_cache, imm, operand_modrm};
    return BuildAlu<operation, destination, source>(builder);
}

}  // namespace fiberish::i386::builder
