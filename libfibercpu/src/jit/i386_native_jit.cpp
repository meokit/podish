#include "jit/i386_native_jit.h"

#include <algorithm>
#include <array>
#include <cstring>
#include <deque>
#include <optional>
#include <span>
#include <vector>

#if defined(__x86_64__) || defined(_M_X64)
#include <asmjit/x86.h>
#else
#include <asmjit/a64.h>
#endif

#include "dispatch.h"
#include "jit/block_recipe.h"
#include "jit/executable_arena.h"
#include "runtime_options.h"

namespace fiberish {
namespace {

using namespace asmjit;

enum class ScalarOp { Move, Add, Subtract, And, Or, Xor };

struct ScalarStep {
    ScalarOp operation;
    uint8_t destination;
    uint8_t source;
    uint32_t immediate;
    bool immediate_source;
    bool store_result;
    bool write_flags;
};

std::optional<ScalarStep> LowerScalar(uint16_t opcode, const DecodedInstruction& op) {
    if (HasMem(&op) || op.prefixes.flags.opsize || op.prefixes.flags.lock) return std::nullopt;
    const auto rm = uint8_t(op.modrm & 7);
    const auto reg = uint8_t((op.modrm >> 3) & 7);
    const auto immediate = GetImm(&op);
    const bool flags = !op.meta.flags.no_flags;

    if (opcode >= 0xb8 && opcode <= 0xbf) return ScalarStep{ScalarOp::Move, rm, 0, immediate, true, true, false};
    if (opcode == 0xc7 && reg == 0) return ScalarStep{ScalarOp::Move, rm, 0, immediate, true, true, false};
    if (opcode == 0x89 || opcode == 0x8b)
        return ScalarStep{ScalarOp::Move, opcode == 0x89 ? rm : reg, opcode == 0x89 ? reg : rm, 0, false, true, false};
    if (opcode == 0x85 || opcode == 0xa9)
        return ScalarStep{ScalarOp::And, opcode == 0x85 ? rm : uint8_t{0}, reg, immediate, opcode == 0xa9, false,
                          flags};

    constexpr std::array<std::optional<ScalarOp>, 8> group{
        ScalarOp::Add, ScalarOp::Or,       std::nullopt,  std::nullopt,
        ScalarOp::And, ScalarOp::Subtract, ScalarOp::Xor, ScalarOp::Subtract,
    };
    if (opcode == 0x81 || opcode == 0x83) {
        if (!group[reg]) return std::nullopt;
        const auto value = opcode == 0x83 ? uint32_t(int32_t(int8_t(immediate))) : immediate;
        return ScalarStep{*group[reg], rm, 0, value, true, reg != 7, flags};
    }
    if (opcode <= 0x3d && group[opcode >> 3]) {
        const auto group_id = opcode >> 3;
        switch (opcode & 7) {
            case 1:
                return ScalarStep{*group[group_id], rm, reg, 0, false, group_id != 7, flags};
            case 3:
                return ScalarStep{*group[group_id], reg, rm, 0, false, group_id != 7, flags};
            case 5:
                return ScalarStep{*group[group_id], 0, 0, immediate, true, group_id != 7, flags};
        }
    }
    return std::nullopt;
}

constexpr int32_t RegisterOffset(unsigned reg) {
    return int32_t(offsetof(EmuState, ctx) + offsetof(Context, regs) + sizeof(uint32_t) * reg);
}

constexpr bool IsArithmetic(ScalarOp operation) {
    return operation == ScalarOp::Add || operation == ScalarOp::Subtract;
}

struct EmissionError : ErrorHandler {
    bool failed = false;
    void handle_error(Error, const char*, BaseEmitter*) override { failed = true; }
};

#if defined(__x86_64__) || defined(_M_X64)
namespace x = asmjit::x86;
#if defined(_WIN32)
constexpr auto state_arg = x::rcx;
constexpr auto flags_arg = x::rdx;
#else
constexpr auto state_arg = x::rdi;
constexpr auto flags_arg = x::rsi;
#endif

void EmitScalarBody(CodeHolder& code, std::span<const ScalarStep> steps) {
    x::Assembler a(&code);
    a.mov(x::r11, flags_arg);
    for (const auto& step : steps) {
        if (step.immediate_source)
            a.mov(x::r9d, step.immediate);
        else
            a.mov(x::r9d, x::dword_ptr(state_arg, RegisterOffset(step.source)));
        const auto dest = x::dword_ptr(state_arg, RegisterOffset(step.destination));
        if (step.operation == ScalarOp::Move) {
            a.mov(dest, x::r9d);
            continue;
        }

        a.mov(x::r10d, dest);
        switch (step.operation) {
            case ScalarOp::Add:
                a.add(x::r10d, x::r9d);
                break;
            case ScalarOp::Subtract:
                a.sub(x::r10d, x::r9d);
                break;
            case ScalarOp::And:
                a.and_(x::r10d, x::r9d);
                break;
            case ScalarOp::Or:
                a.or_(x::r10d, x::r9d);
                break;
            case ScalarOp::Xor:
                a.xor_(x::r10d, x::r9d);
                break;
            case ScalarOp::Move:
                break;
        }
        if (step.store_result) a.mov(dest, x::r10d);
        if (!step.write_flags) continue;

        // LAHF captures SF/ZF/AF/CF in their guest bit positions. The
        // interpreter retains a byte of the result for deferred parity.
        const bool arithmetic = IsArithmetic(step.operation);
        if (arithmetic) a.seto(x::r8b);
        a.lahf();
        a.movzx(x::eax, x::ah);
        a.and_(x::eax, arithmetic ? SF_MASK | ZF_MASK | AF_MASK | CF_MASK : SF_MASK | ZF_MASK);
        if (arithmetic) {
            a.movzx(x::r8d, x::r8b);
            a.shl(x::r8d, 11);
            a.or_(x::eax, x::r8d);
        }
        a.movzx(x::r9d, x::r10b);
        a.shl(x::r9, FLAGS_CACHE_PF_STATE_SHIFT);
        a.mov(x::r10, imm(~(uint64_t(ARITHMETIC_FLAGS_MASK) | FLAGS_CACHE_PF_STATE_MASK)));
        a.and_(x::r11, x::r10);
        a.or_(x::r11, x::rax);
        a.or_(x::r11, x::r9);
    }
    a.mov(x::rax, x::r11);
    a.ret();
}
#else
namespace arm = asmjit::a64;

void EmitScalarBody(CodeHolder& code, std::span<const ScalarStep> steps) {
    arm::Assembler a(&code);
    for (const auto& step : steps) {
        if (step.immediate_source) {
            a.movz(arm::w9, step.immediate & 0xffff);
            if (step.immediate >> 16) a.movk(arm::w9, step.immediate >> 16, arm::lsl(16));
        } else {
            a.ldr(arm::w9, arm::ptr(arm::x0, RegisterOffset(step.source)));
        }
        const auto dest = arm::ptr(arm::x0, RegisterOffset(step.destination));
        if (step.operation == ScalarOp::Move) {
            a.str(arm::w9, dest);
            continue;
        }

        a.ldr(arm::w8, dest);
        switch (step.operation) {
            case ScalarOp::Add:
                if (step.write_flags)
                    a.adds(arm::w10, arm::w8, arm::w9);
                else
                    a.add(arm::w10, arm::w8, arm::w9);
                break;
            case ScalarOp::Subtract:
                if (step.write_flags)
                    a.subs(arm::w10, arm::w8, arm::w9);
                else
                    a.sub(arm::w10, arm::w8, arm::w9);
                break;
            case ScalarOp::And:
                a.and_(arm::w10, arm::w8, arm::w9);
                break;
            case ScalarOp::Or:
                a.orr(arm::w10, arm::w8, arm::w9);
                break;
            case ScalarOp::Xor:
                a.eor(arm::w10, arm::w8, arm::w9);
                break;
            case ScalarOp::Move:
                break;
        }
        if (step.store_result) a.str(arm::w10, dest);
        if (!step.write_flags) continue;

        const bool arithmetic = IsArithmetic(step.operation);
        if (!arithmetic) a.tst(arm::w10, arm::w10);
        a.cset(arm::w11, arm::CondCode::kEQ);
        a.cset(arm::w12, arm::CondCode::kMI);
        a.lsl(arm::w11, arm::w11, 6);
        a.orr(arm::w11, arm::w11, arm::w12, arm::lsl(7));
        if (arithmetic) {
            const bool subtract = step.operation == ScalarOp::Subtract;
            a.cset(arm::w12, subtract ? arm::CondCode::kCC : arm::CondCode::kCS);
            a.orr(arm::w11, arm::w11, arm::w12);
            a.cset(arm::w12, arm::CondCode::kVS);
            a.orr(arm::w11, arm::w11, arm::w12, arm::lsl(11));
            a.eor(arm::w12, arm::w8, arm::w9);
            a.eor(arm::w12, arm::w12, arm::w10);
            a.and_(arm::w12, arm::w12, AF_MASK);
            a.orr(arm::w11, arm::w11, arm::w12);
        }
        a.movz(arm::x12, ARITHMETIC_FLAGS_MASK);
        a.movk(arm::x12, FLAGS_CACHE_PF_STATE_MASK >> 32, arm::lsl(32));
        a.bic(arm::x1, arm::x1, arm::x12);
        a.orr(arm::x1, arm::x1, arm::x11);
        a.and_(arm::w10, arm::w10, 0xff);
        a.orr(arm::x1, arm::x1, arm::x10, arm::lsl(FLAGS_CACHE_PF_STATE_SHIFT));
    }
    a.mov(arm::x0, arm::x1);
    a.ret(arm::x30);
}
#endif

using NativeBody = uint64_t (*)(EmuState*, uint64_t);

struct NativeBlock {
    NativeBody body;
    DecodedOp* continuation;
};

ATTR_PRESERVE_NONE int64_t EnterNativeBlock(EmuState* RESTRICT state, DecodedOp* RESTRICT op, int64_t instr_limit,
                                            mem::MicroTlbAbiWord utlb_tags, mem::MicroTlbAbiWord utlb_addend,
                                            uint32_t branch, uint64_t flags_cache FIBERCPU_PIN_PARAMS) {
    const auto& block = *static_cast<const NativeBlock*>(state->last_block->NativeJitContext());
    FIBERCPU_PIN_COMMIT(state);
    flags_cache = block.body(state, flags_cache);
    auto* next = block.continuation;
    ATTR_MUSTTAIL return next->handler(state, next, instr_limit, utlb_tags, utlb_addend, branch,
                                       flags_cache FIBERCPU_PIN_RESUME);
}

}  // namespace

struct I386NativeJit {
    std::deque<NativeBlock> entries;
    std::unique_ptr<ExecutableArena::Region> slab;
    std::vector<std::unique_ptr<ExecutableArena::Region>> full_slabs;
    size_t used = 0;

    NativeBody Install(std::span<const ScalarStep> steps) {
#if defined(__x86_64__) || defined(_M_X64)
        if (!CpuInfo::host().features().x86().has_lahfsahf() && std::ranges::any_of(steps, &ScalarStep::write_flags))
            return nullptr;
#endif
        EmissionError error;
        CodeHolder code;
        if (code.init(Environment::host()) != Error::kOk) return nullptr;
        code.set_error_handler(&error);
        EmitScalarBody(code, steps);
        if (error.failed || code.has_unresolved_fixups() || code.has_reloc_entries()) return nullptr;

        const auto& buffer = code.text_section()->buffer();
        constexpr size_t slab_bytes = 64 * 1024;
        const size_t size = buffer.size();
        if (!size || size > slab_bytes) return nullptr;
        if (!slab || used + size > slab->Size()) {
            auto arena = ExecutableArena::Shared();
            if (!arena) return nullptr;
            auto replacement = arena->Reserve(slab_bytes);
            if (!replacement) return nullptr;
            if (slab) full_slabs.push_back(std::move(slab));
            slab = std::move(replacement);
            used = 0;
        }
        auto* executable = slab->Data() + used;
        auto* writable = slab->WritableData() + used;
        {
            const ScopedJitWrite write;
            std::memcpy(writable, buffer.data(), size);
        }
        FlushJitInstructions(writable, executable, size);
        used += (size + 15) & ~size_t{15};
        return reinterpret_cast<NativeBody>(executable);
    }
};

uint16_t I386NativeJitHotThreshold(const EmuState& state) {
    const auto& options = state.mmu.code_cache().run_options;
    if (!options || (options->jit_mode != JitMode::Exact && options->jit_mode != JitMode::Region)) return 0;
    return options->hot_threshold.value_or(8);
}

void CompileHotI386NativeBlock(EmuState& state, BasicBlock& block) {
    if (!block.chain.has_native_jit_context || !block.is_valid()) return;
    if (state.mmu.code_cache_flush_pending()) {
        block.chain.llvm_hot_count = 1;
        return;
    }
    if (!block_recipe::CanPromoteBlock(state, block)) return;
    auto& cache = state.mmu.code_cache();
    const auto generation = cache.generation;
    const auto revision = block.invalidation_revision;

    std::array<ScalarStep, BlockMax> steps;
    std::array<HandlerFunc, BlockMax> replay;
    size_t count = 0;
    for (; count < block.inst_count(); ++count) {
        if (!block.UnfusedTrainingId(count)) break;
        DecodedInstruction decoded;
        uint16_t opcode;
        if (!RedecodeGenericInstruction(&state, block.ReadOp(count), decoded, &opcode)) return;
        const auto step = LowerScalar(opcode, decoded);
        if (!step) break;
        steps[count] = *step;
        replay[count] = BindScalarHandler(decoded).handler;
        if (!replay[count]) break;
    }
    if (count < 2 || &state.mmu.code_cache() != &cache || cache.generation != generation ||
        block.invalidation_revision != revision || !block_recipe::CanPromoteBlock(state, block))
        return;
    auto& jit = cache.i386_native_jit;
    if (!jit) jit = std::make_shared<I386NativeJit>();
    const auto body = jit->Install(std::span(steps).first(count));
    if (!body) return;
    const auto& entry = jit->entries.emplace_back(body, block.LogicalOp(count));
    block.SetNativeJitContext(&entry);
    block_recipe::InstallBlockHandler(block, std::span(replay).first(count), &EnterNativeBlock);
}

}  // namespace fiberish
