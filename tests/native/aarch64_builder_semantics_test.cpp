#include "aarch64/builder_control.h"
#include "aarch64/builder_integer.h"
#include "aarch64/integer.h"

#include <bit>
#include <cstdio>
#include <limits>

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
    uint64_t umulh(uint64_t a, uint64_t b) {
        return uint64_t((__uint128_t(a) * b) >> 64);
    }
    uint64_t smulh(uint64_t a, uint64_t b) {
        return uint64_t(__uint128_t(__int128_t(std::bit_cast<int64_t>(a)) * std::bit_cast<int64_t>(b)) >> 64);
    }
};

bool Match(const DecodedInstruction& op, bool dead, const char* path, const State& initial, const State& expected,
           const State& actual, StepResult reference, StepResult result) {
    if (actual.x == expected.x && actual.sp == expected.sp && actual.nzcv == expected.nzcv &&
        result.reason == reference.reason && result.access == reference.access &&
        result.immediate == reference.immediate && result.address == reference.address)
        return true;

    std::fprintf(stderr,
                 "%s mismatch word=%08x kind=%u width=%u op=%u mode=%u shift=%u rd=%u rn=%u rm=%u dead=%d "
                 "flags=%08x/%08x/%08x stop=%u/%u target=%llx/%llx\n",
                 path, op.word, unsigned(op.kind), op.width, op.operation, op.mode, op.shift, op.rd, op.rn, op.rm, dead,
                 initial.nzcv, expected.nzcv, actual.nzcv, unsigned(reference.reason), unsigned(result.reason),
                 (unsigned long long)reference.address, (unsigned long long)result.address);
    for (unsigned i = 0; i < 31; ++i) {
        if (actual.x[i] != expected.x[i])
            std::fprintf(stderr, "x%u input=%llx expected=%llx actual=%llx\n", i, (unsigned long long)initial.x[i],
                         (unsigned long long)expected.x[i], (unsigned long long)actual.x[i]);
    }
    if (actual.sp != expected.sp)
        std::fprintf(stderr, "sp input=%llx expected=%llx actual=%llx\n", (unsigned long long)initial.sp,
                     (unsigned long long)expected.sp, (unsigned long long)actual.sp);
    return false;
}

template <Kind kind, bool dead, unsigned width = 0, int operation = -1, int shift = -1,
          IntegerForm form = IntegerForm::Default>
bool Run(const DecodedInstruction& op, const State& initial, uint64_t pc) {
    auto expected = initial;
    ConcreteBuilder oracle{expected, op, pc};
    if constexpr (HasBuilderControl(kind))
        BuildControl<kind>(oracle);
    else
        BuildInteger<kind, dead>(oracle);

    auto operands = op;
    if constexpr (form == IntegerForm::BitfieldShifts)
        operands.immediate = PackBitfieldShifts(op.width, op.shift, op.rm);
    auto actual = initial;
    const auto scalar = IntegerKernel<kind, width, operation, shift, !dead, false, form>(ScalarRegisters{actual},
                                                                                         operands, pc, actual.nzcv);
    if (!Match(op, dead, "scalar", initial, expected, actual, oracle.result, scalar))
        return false;

    actual = initial;
    BindBlockOperands(operands, pc);
    // Keep the hot register values distinct from the backing state.
#define TEST_PIN(reg, slot)                                                                                            \
    uint64_t pin_##slot = PinSlot<reg>(actual);                                                                        \
    PinSlot<reg>(actual) = ~pin_##slot;
    FIBERCPU_AARCH64_FOR_EACH_PIN(TEST_PIN)
#undef TEST_PIN
    const auto hot = HotInteger<kind, width, operation, shift, !dead, form>(
        actual, operands, pc, BlockTarget<kind>(operands), actual.nzcv A64_HANDLER_PIN_ARGS);
#define TEST_PIN(reg, slot) PinSlot<reg>(actual) = pin_##slot;
    FIBERCPU_AARCH64_FOR_EACH_PIN(TEST_PIN)
#undef TEST_PIN
    return Match(op, dead, "hot", initial, expected, actual, oracle.result, hot);
}

bool CheckSpecializations() {
    State state{};
    state.x[0] = 0xfedcba9876543281;
    state.x[1] = 0x9753102468abcdef;
    state.sp = 0x8000000080000000;
    state.nzcv = FlagMask;
    const auto uxtb = DecodeFields(0x8b2103e0);    // ADD X0, SP, W1, UXTB
    const auto uxtw = DecodeFields(0xab2143ff);    // CMN SP, W1, UXTW
    const auto ror = DecodeFields(0x13807c01);     // ROR W1, W0, #31
    const auto bfm = DecodeFields(0xb3781c20);     // BFM X0, X1, #56, #7
    const auto logical = DecodeFields(0xf2401c3f); // TST X1, #255
    return uxtb.kind == Kind::AddSubExtended && uxtb.mode == 0 && uxtw.kind == Kind::AddSubExtended && uxtw.mode == 2 &&
           IsRotateImmediate(ror) && bfm.kind == Kind::Bitfield && logical.kind == Kind::LogicalImmediate &&
           Run<Kind::AddSubExtended, false, 64, 0, 0, IntegerForm::Uxtb>(uxtb, state, 0) &&
           Run<Kind::AddSubExtended, false, 64, 1, 0, IntegerForm::Uxtw>(uxtw, state, 0) &&
           Run<Kind::AddSubExtended, true, 64, 1, 0, IntegerForm::Uxtw>(uxtw, state, 0) &&
           Run<Kind::Extract, false, 32, 0, -1, IntegerForm::RotateRight>(ror, state, 0) &&
           Run<Kind::Bitfield, false, 64, 1, -1, IntegerForm::BitfieldShifts>(bfm, state, 0) &&
           Run<Kind::LogicalImmediate, false, 64, 3, -1, IntegerForm::InlineLogical64>(logical, state, 0) &&
           Run<Kind::LogicalImmediate, true, 64, 3, -1, IntegerForm::InlineLogical64>(logical, state, 0);
}

template <unsigned width, int operation>
bool CheckDataTwoSourceCase(uint64_t left, uint64_t right, uint64_t value) {
    // Construct the instruction with Rn=0, Rm=1, Rd=2; check the generic
    // builder against a known result, then the fixed-width/opcode scalar and
    // threaded interpreter paths against that same builder.
    const auto word = uint32_t{0x1ac10002} | (uint32_t(operation) << 10) | (width == 64 ? 0x80000000u : 0);
    const auto op = DecodeFields(word);
    if (op.kind != Kind::DataTwoSource || op.width != width || op.operation != operation)
        return false;
    State initial{};
    initial.x[0] = left;
    initial.x[1] = right;
    initial.x[2] = ~uint64_t{0};
    initial.sp = 0x12345678;
    initial.nzcv = FlagMask;
    auto expected = initial;
    expected.x[2] = value;
    auto actual = initial;
    ConcreteBuilder oracle{actual, op, 0x1000};
    BuildInteger<Kind::DataTwoSource, false>(oracle);
    return Match(op, false, "data-two-source oracle", initial, expected, actual, StepResult{}, oracle.result) &&
           Run<Kind::DataTwoSource, false, width, operation>(op, initial, 0x1000);
}

bool CheckDataTwoSourceSpecializations() {
    // Variable shifts mask the shift count to 5 or 6 bits. A 32-bit result
    // must clear the high half of Rd, even when the inputs have high bits set.
    constexpr uint64_t w = 0xdeadbeef80000001, x = 0x8000000000000001;
    constexpr uint64_t wshift = 0xfedcba9800000021;
    if (!CheckDataTwoSourceCase<32, 8>(w, wshift, 2) ||           // LSLV
        !CheckDataTwoSourceCase<32, 9>(w, wshift, 0x40000000) ||  // LSRV
        !CheckDataTwoSourceCase<32, 10>(w, wshift, 0xc0000000) || // ASRV
        !CheckDataTwoSourceCase<32, 11>(w, wshift, 0xc0000000) || // RORV
        !CheckDataTwoSourceCase<32, 11>(w, 32, 0x80000001) || !CheckDataTwoSourceCase<64, 8>(x, 65, 2) ||
        !CheckDataTwoSourceCase<64, 9>(x, 65, 0x4000000000000000) ||
        !CheckDataTwoSourceCase<64, 10>(x, 65, 0xc000000000000000) ||
        !CheckDataTwoSourceCase<64, 11>(x, 65, 0xc000000000000000) || !CheckDataTwoSourceCase<64, 11>(x, 64, x))
        return false;

    // AArch64 division by zero returns zero; signed INT_MIN / -1 returns
    // INT_MIN without trapping. Include normal divisions at both widths.
    if (!CheckDataTwoSourceCase<32, 2>(w, 3, 0x2aaaaaab) || !CheckDataTwoSourceCase<32, 2>(w, 0x100000000, 0) ||
        !CheckDataTwoSourceCase<32, 3>(0x80000000, 0xffffffff, 0x80000000) ||
        !CheckDataTwoSourceCase<32, 3>(0xfffffff9, 3, 0xfffffffe) || !CheckDataTwoSourceCase<32, 3>(w, 0, 0) ||
        !CheckDataTwoSourceCase<64, 2>(x, 3, 0x2aaaaaaaaaaaaaab) || !CheckDataTwoSourceCase<64, 2>(x, 0, 0) ||
        !CheckDataTwoSourceCase<64, 3>(0x8000000000000000, ~uint64_t{0}, 0x8000000000000000) ||
        !CheckDataTwoSourceCase<64, 3>(~uint64_t{6}, 3, ~uint64_t{1}) || !CheckDataTwoSourceCase<64, 3>(x, 0, 0))
        return false;

    // Independent CRC-32/CRC-32C reflected-polynomial vectors for the first
    // 1, 2, 4 and 8 bytes of "12345678", seeded with all ones, no final XOR.
    // The accumulator and result are 32-bit even for the X (64-bit data) form.
    constexpr uint64_t accum = 0xdeadbeefffffffff, data = 0x3837363534333231;
    return CheckDataTwoSourceCase<32, 16>(accum, data, 0x7c231048) &&
           CheckDataTwoSourceCase<32, 17>(accum, data, 0xb0acbb32) &&
           CheckDataTwoSourceCase<32, 18>(accum, data, 0x641c1f5c) &&
           CheckDataTwoSourceCase<64, 19>(accum, data, 0x651f2550) &&
           CheckDataTwoSourceCase<32, 20>(accum, data, 0x6f0a661c) &&
           CheckDataTwoSourceCase<32, 21>(accum, data, 0x8caa3b9f) &&
           CheckDataTwoSourceCase<32, 22>(accum, data, 0x09c50b11) &&
           CheckDataTwoSourceCase<64, 23>(accum, data, 0x9f787f65);
}

bool Dispatch(const DecodedInstruction& op, const State& state, uint64_t pc) {
    switch (op.kind) {
#define ARM_INTEGER(name)                                                                                              \
    case Kind::name:                                                                                                   \
        return Run<Kind::name, false>(op, state, pc) && Run<Kind::name, true>(op, state, pc);
#define ARM_BRANCH(name, form) ARM_INTEGER(name)
#define ARM_MEMORY(name, width)
#define ARM_EXTRA(name)
#include "aarch64/operation_catalog.def"
#undef ARM_EXTRA
#undef ARM_MEMORY
#undef ARM_BRANCH
#undef ARM_INTEGER
    default:
        return true;
    }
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
    if (!CheckSpecializations()) {
        std::fputs("AArch64 builder specialization test failed\n", stderr);
        return 1;
    }
    if (!CheckDataTwoSourceSpecializations()) {
        std::fputs("AArch64 DataTwoSource specialization test failed\n", stderr);
        return 1;
    }
    std::puts("AArch64 builder differential test passed");
    return 0;
}
