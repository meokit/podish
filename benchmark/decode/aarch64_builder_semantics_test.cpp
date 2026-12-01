#include "aarch64/builder_control.h"
#include "aarch64/builder_integer.h"
#include "aarch64/integer.h"

#include <bit>
#include <cstdio>
#include <limits>

namespace fiberish::aarch64::detail {
#define A64_INTEGER_INLINE inline
#include "aarch64_builder_handlers.generated.h"
#undef A64_INTEGER_INLINE
} // namespace fiberish::aarch64::detail

using namespace fiberish::aarch64;
using namespace fiberish::aarch64::detail;

namespace {
struct SplitMix64 {
    uint64_t state;
    uint64_t operator()() {
        uint64_t value = (state += 0x9e3779b97f4a7c15ULL);
        value = (value ^ (value >> 30)) * 0xbf58476d1ce4e5b9ULL;
        value = (value ^ (value >> 27)) * 0x94d049bb133111ebULL;
        return value ^ (value >> 31);
    }
};

struct ConcreteBuilder {
    State& state;
    const DecodedInstruction& op;
    uint64_t pc_value;
    StepResult result{};

    uint64_t constant(uint64_t v) {
        return v;
    }
    uint64_t operand(BuilderOperand field) {
        switch (field) {
        case BuilderOperand::Word:
            return op.word;
        case BuilderOperand::Immediate:
            return op.immediate;
        case BuilderOperand::Mask:
            return op.mask;
        case BuilderOperand::Width:
            return op.width;
        case BuilderOperand::Operation:
            return op.operation;
        case BuilderOperand::Mode:
            return op.mode;
        case BuilderOperand::Shift:
            return op.shift;
        case BuilderOperand::Rd:
            return op.rd;
        case BuilderOperand::Rn:
            return op.rn;
        case BuilderOperand::Rm:
            return op.rm;
        case BuilderOperand::Ra:
            return op.ra;
        }
        return 0;
    }
    uint64_t pc() {
        return pc_value;
    }
    uint64_t bound_target() {
        return (op.kind == Kind::Address && op.operation ? pc_value & ~uint64_t{4095} : pc_value) + op.immediate;
    }
    uint64_t read_gpr(uint64_t r, uint64_t sp) {
        return ReadRegister(state, unsigned(r), 64, sp);
    }
    void write_gpr(uint64_t r, uint64_t sp, uint64_t v) {
        WriteRegister(state, unsigned(r), 64, v, sp);
    }
    uint64_t read_nzcv() {
        return state.nzcv;
    }
    void write_nzcv(uint64_t v) {
        state.nzcv = uint32_t(v);
    }
    void branch(uint64_t take, uint64_t target) {
        if (take)
            result = Branch(target);
    }
    uint64_t add(uint64_t a, uint64_t b) {
        return a + b;
    }
    uint64_t sub(uint64_t a, uint64_t b) {
        return a - b;
    }
    uint64_t mul(uint64_t a, uint64_t b) {
        return a * b;
    }
    uint64_t bit_and(uint64_t a, uint64_t b) {
        return a & b;
    }
    uint64_t bit_or(uint64_t a, uint64_t b) {
        return a | b;
    }
    uint64_t bit_xor(uint64_t a, uint64_t b) {
        return a ^ b;
    }
    uint64_t bit_not(uint64_t a) {
        return ~a;
    }
    uint64_t shl(uint64_t a, uint64_t b) {
        return a << (b & 63);
    }
    uint64_t lsr(uint64_t a, uint64_t b) {
        return a >> (b & 63);
    }
    uint64_t asr(uint64_t a, uint64_t b) {
        return uint64_t(std::bit_cast<int64_t>(a) >> (b & 63));
    }
    uint64_t eq(uint64_t a, uint64_t b) {
        return a == b;
    }
    uint64_t ne(uint64_t a, uint64_t b) {
        return a != b;
    }
    uint64_t ult(uint64_t a, uint64_t b) {
        return a < b;
    }
    uint64_t ule(uint64_t a, uint64_t b) {
        return a <= b;
    }
    uint64_t slt(uint64_t a, uint64_t b) {
        return std::bit_cast<int64_t>(a) < std::bit_cast<int64_t>(b);
    }
    uint64_t select(uint64_t c, uint64_t a, uint64_t b) {
        return c ? a : b;
    }
    uint64_t udiv(uint64_t a, uint64_t b) {
        return b ? a / b : 0;
    }
    uint64_t sdiv(uint64_t a, uint64_t b) {
        const auto x = std::bit_cast<int64_t>(a), y = std::bit_cast<int64_t>(b);
        if (!y)
            return 0;
        if (x == std::numeric_limits<int64_t>::min() && y == -1)
            return a;
        return uint64_t(x / y);
    }
    uint64_t clz(uint64_t a) {
        return std::countl_zero(a);
    }
    uint64_t ctz(uint64_t a) {
        return std::countr_zero(a);
    }
    uint64_t umulh(uint64_t a, uint64_t b) {
        return uint64_t((__uint128_t(a) * b) >> 64);
    }
    uint64_t smulh(uint64_t a, uint64_t b) {
        return uint64_t(__uint128_t(__int128_t(std::bit_cast<int64_t>(a)) * std::bit_cast<int64_t>(b)) >> 64);
    }
};

template <Kind kind, bool dead>
bool Run(const DecodedInstruction& op, State initial, uint64_t pc) {
    auto expected = initial, actual = initial, generated = initial;
    ScalarRegisters regs{expected};
    const auto reference = IntegerKernel<kind, 0, -1, -1, !dead>(regs, op, pc, expected.nzcv);
    ConcreteBuilder builder{actual, op, pc};
    if constexpr (HasBuilderControl(kind))
        BuildControl<kind>(builder);
    else
        BuildInteger<kind, dead>(builder);
    if (actual.x != expected.x || actual.sp != expected.sp || actual.nzcv != expected.nzcv ||
        builder.result.reason != reference.reason ||
        (reference.reason == Stop::Branch && builder.result.address != reference.address)) {
        std::fprintf(stderr,
                     "mismatch word=%08x kind=%u width=%u op=%u mode=%u shift=%u rd=%u rn=%u rm=%u dead=%d flags=%08x "
                     "expected=%08x actual=%08x branch=%llx/%llx\n",
                     op.word, unsigned(kind), op.width, op.operation, op.mode, op.shift, op.rd, op.rn, op.rm, dead,
                     initial.nzcv, expected.nzcv, actual.nzcv, (unsigned long long)reference.address,
                     (unsigned long long)builder.result.address);
        for (unsigned i = 0; i < 31; ++i)
            if (actual.x[i] != expected.x[i])
                std::fprintf(stderr, "x%u input=%llx expected=%llx actual=%llx\n", i, (unsigned long long)initial.x[i],
                             (unsigned long long)expected.x[i], (unsigned long long)actual.x[i]);
        if (actual.sp != expected.sp)
            std::fprintf(stderr, "sp input=%llx expected=%llx actual=%llx\n", (unsigned long long)initial.sp,
                         (unsigned long long)expected.sp, (unsigned long long)actual.sp);
        return false;
    }
    const auto aot = GeneratedArmHandler<kind>::template Run<0, -1, -1, !dead>(ScalarRegisters{generated}, op, pc,
                                                                               generated.nzcv, builder.bound_target());
    if (generated.x != expected.x || generated.sp != expected.sp || generated.nzcv != expected.nzcv ||
        aot.reason != reference.reason || (reference.reason == Stop::Branch && aot.address != reference.address)) {
        std::fprintf(stderr, "generated handler mismatch word=%08x kind=%u dead=%d flags=%08x/%08x\n", op.word,
                     unsigned(kind), dead, generated.nzcv, expected.nzcv);
        return false;
    }
    return true;
}

bool Dispatch(const DecodedInstruction& op, const State& state, uint64_t pc) {
#define TEST_KIND(k)                                                                                                   \
    case Kind::k:                                                                                                      \
        return Run<Kind::k, false>(op, state, pc) && Run<Kind::k, true>(op, state, pc);
    switch (op.kind) {
        TEST_KIND(Address)
        TEST_KIND(AddSubImmediate) TEST_KIND(AddSubShifted) TEST_KIND(AddSubExtended) TEST_KIND(AddSubCarry)
            TEST_KIND(LogicalImmediate) TEST_KIND(LogicalShifted) TEST_KIND(MoveWide) TEST_KIND(Bitfield)
                TEST_KIND(Extract) TEST_KIND(ConditionalCompare) TEST_KIND(ConditionalSelect) TEST_KIND(DataOneSource)
                    TEST_KIND(DataTwoSource) TEST_KIND(Multiply) TEST_KIND(BranchImmediate) TEST_KIND(BranchRegister)
                        TEST_KIND(BranchCondition) TEST_KIND(CompareBranch) TEST_KIND(TestBranch) default : return true;
    }
#undef TEST_KIND
}
} // namespace

int main() {
    SplitMix64 random{0x564624618aeULL};
    uint64_t counts[unsigned(Kind::Count)]{};
    for (unsigned rule = 0; rule < 20; ++rule) {
        const auto encoding = EncodingRules[rule];
        for (unsigned iteration = 0; iteration < 20000; ++iteration) {
            const uint32_t word = (uint32_t(random()) & ~encoding.mask) | encoding.value;
            auto op = DecodeFields(word);
            if (!HasBuilderInteger(op.kind) && !HasBuilderControl(op.kind))
                continue;
            ++counts[unsigned(op.kind)];
            State state{};
            for (auto& x : state.x)
                x = random();
            state.sp = random();
            state.nzcv = uint32_t(random()) & FlagMask;
            // Repeated edge values exercise carry, overflow, division, and zero registers.
            constexpr uint64_t edges[] = {0,          1,          ~uint64_t{0},       0x7fffffff,
                                          0x80000000, 0xffffffff, 0x7fffffffffffffff, 0x8000000000000000};
            if ((iteration & 3) == 0) {
                for (auto& x : state.x)
                    x = edges[random() % std::size(edges)];
                state.sp = edges[random() % std::size(edges)];
            }
            const uint64_t pc = random() & ~uint64_t{3};
            if (!Dispatch(op, state, pc))
                return 1;
        }
    }
    // This explicit BLR X30 covers the input/output alias regardless of the seed.
    State state{};
    state.x[30] = 0x12345678;
    const auto blr = DecodeFields(0xd63f03c0);
    if (blr.kind != Kind::BranchRegister || !Dispatch(blr, state, 0x1000))
        return 1;
    for (unsigned kind = unsigned(Kind::Address); kind <= unsigned(Kind::TestBranch); ++kind) {
        if (!counts[kind]) {
            std::fprintf(stderr, "missing coverage for kind %u\n", kind);
            return 1;
        }
    }
    std::puts("AArch64 builder differential test passed");
    return 0;
}
