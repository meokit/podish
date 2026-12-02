#pragma once

#include "jit/block_cache_format.h"

#include "i386/ops.h"
#include "i386/ops/ops_alu_impl.h"
#include "i386/ops/ops_compare_impl.h"
#include "i386/ops/ops_control_impl.h"
#include "i386/ops/ops_data_mov_impl.h"
#include "i386/ops/ops_double_shift_impl.h"
#include "i386/ops/ops_fpu_impl.h"
#include "i386/ops/ops_groups_impl.h"
#include "i386/ops/ops_mmx_impl.h"
#include "i386/ops/ops_muldiv_impl.h"
#include "i386/ops/ops_shift_bit_impl.h"
#include "i386/ops/ops_sse_cvt_impl.h"
#include "i386/ops/ops_sse_fp_impl.h"
#include "i386/ops/ops_sse_int_impl.h"
#include "i386/ops/ops_sse_mov_impl.h"

#include "i386/baked_operand_kernels.h"
#include "i386/superopcodes.h"

namespace fiberish::block_recipe {

template <OpId>
struct CachedKernel;

#define FIBERCPU_BLOCK_CACHE_OP(Id, Name, Exact, Requirements, Extensions) \
    template <>                                                            \
    struct CachedKernel<OpId{Id}> {                                        \
        template <class Policy>                                            \
        static FORCE_INLINE LogicFlow Run(LogicFuncParams) {               \
            return baked_operand::Name<Policy>(LogicPassParams);           \
        }                                                                  \
    };
#include "block_cache_operations.inc"
#undef FIBERCPU_BLOCK_CACHE_OP

template <OpId Id, DecodedOperandShape Shape, RelativeBranchWidth BranchWidth>
FORCE_INLINE LogicFlow RunCachedStep(LogicFuncParams) {
    using Policy = OperandSpec::Profile<Shape>;
    operand_modrm = Policy::modrm;
    imm = BranchWidth == RelativeBranchWidth::None ? Policy::Immediate(op) : GetControlTargetEip(op);
    gpr.baked_address = Policy::baked_address;
    return CachedKernel<Id>::template Run<Policy>(LogicPassParams);
}

}  // namespace fiberish::block_recipe

#define FIBERCPU_CACHED_STEP(Id, Encoding, Address, Displacement, Immediate, BranchWidth)                            \
    do {                                                                                                             \
        constexpr auto shape = DecodedOperandShape{Encoding, Address, Displacement, Immediate};                      \
        const auto flow =                                                                                            \
            block_recipe::RunCachedStep<block_recipe::OpId{Id}, shape, RelativeBranchWidth(BranchWidth)>(            \
                state, op, &utlb, 0, 0, &branch, flags_cache, FIBERCPU_GPR_CACHE);                                   \
        if (flow != LogicFlow::Continue) [[unlikely]] {                                                              \
            HANDLE_SUPEROPCODE_FLOW(flow, state, op, instr_limit, utlb, utlb_tags, utlb_addend, branch, flags_cache, \
                                    0);                                                                              \
        }                                                                                                            \
        op += shape.SlotCount();                                                                                     \
    } while (false)
