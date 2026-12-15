// Original differential harness under the repository license in LICENSE.md.

#include "aarch64/aarch64.h"
#include "aarch64/baked.h"
#include "aarch64/lowering.h"

#include <array>
#include <bit>
#include <cerrno>
#include <cinttypes>
#include <cmath>
#include <csignal>
#include <cstdio>
#include <limits>
#if defined(__APPLE__) && !defined(INFINITY)
// The macOS 27 SDK can omit INFINITY with a non-Apple Clang's libc++ headers.
#define INFINITY HUGE_VALF
#include <random>
#undef INFINITY
#else
#include <random>
#endif
#include <sys/wait.h>
#include <unistd.h>

#ifdef FIBERCPU_TEST_ARM_JIT
#include "bindings.h"
#include "state.h"

#include "../native/tlb_bootstrap.h"

#include <memory>
#include <string_view>
#endif

using namespace fiberish::aarch64;

namespace {

struct TestCase {
    uint32_t word;
    const char* mnemonic;
    void (*reference)(State&);
    detail::HandlerFunc handler;
    bool supports_dead_nzcv;
};

// Run one instruction directly on the AArch64 host with the same register
// inputs as the interpreter. Save and restore the host FP environment.
#define A64_CASE(word, mnemonic)                                                                                       \
    void Native_##word(State& state) {                                                                                 \
        asm volatile(                                                                                                  \
            "mrs x14, fpcr\n\tmrs x15, fpsr\n\t"                                                                       \
            "msr fpcr, %x[fpcr]\n\tmsr fpsr, xzr\n\tmsr nzcv, %x[nzcv]\n\t"                                            \
            "ldp x0, x1, [%[x]]\n\tldp x2, x3, [%[x], #16]\n\tldp x4, x5, [%[x], #32]\n\t"                             \
            "ldp q0, q1, [%[v]]\n\tldp q2, q3, [%[v], #32]\n\tldp q4, q5, [%[v], #64]\n\t"                             \
            "ldr q21, [%[v], #336]\n\t"                                                                                \
            ".inst 0x" #word "\n\t"                                                                                    \
            "stp x0, x1, [%[x]]\n\tstp x2, x3, [%[x], #16]\n\tstp x4, x5, [%[x], #32]\n\t"                             \
            "stp q0, q1, [%[v]]\n\tstp q2, q3, [%[v], #32]\n\tstp q4, q5, [%[v], #64]\n\t"                             \
            "str q21, [%[v], #336]\n\t"                                                                                \
            "mrs %x[new_nzcv], nzcv\n\tmrs %x[new_fpsr], fpsr\n\t"                                                     \
            "mov %x[host_sp], sp\n\t"                                                                                  \
            "msr fpcr, x14\n\tmsr fpsr, x15\n\t"                                                                       \
            : [new_nzcv] "=r"(state.nzcv), [new_fpsr] "=r"(state.fpsr), [host_sp] "=r"(state.sp)                       \
            : [x] "r"(state.x.data()), [v] "r"(state.v.data()), [fpcr] "r"(state.fpcr), [nzcv] "r"(state.nzcv)         \
            : "x0", "x1", "x2", "x3", "x4", "x5", "x14", "x15", "v0", "v1", "v2", "v3", "v4", "v5", "v21", "cc",       \
              "memory");                                                                                               \
    }
#define A64_FLAG_CASE A64_CASE
#include "native-differential-cases.inc"
#undef A64_FLAG_CASE
#undef A64_CASE

constexpr TestCase Cases[] = {
#define A64_ENTRY(word, mnemonic, dead_nzcv)                                                                           \
    {0x##word##u, mnemonic, Native_##word, GetBakedHandler<0x##word##u>(), dead_nzcv},
#define A64_CASE(word, mnemonic) A64_ENTRY(word, mnemonic, false)
#define A64_FLAG_CASE(word, mnemonic) A64_ENTRY(word, mnemonic, true)
#include "native-differential-cases.inc"
#undef A64_FLAG_CASE
#undef A64_CASE
#undef A64_ENTRY
};

constexpr unsigned Seed = 194629;
constexpr unsigned TrialsPerCase = 80;
constexpr uint64_t CodeAddress = 0x1000;
using CodePage = std::array<uint8_t, 4096>;

const TestCase* FindCase(uint32_t word) {
    for (const auto& test : Cases)
        if (test.word == word)
            return &test;
    return nullptr;
}

struct InvalidCase {
    uint32_t word;
    void (*reference)();
};

template <uint32_t Word>
void NativeInvalid() {
    asm volatile(".inst %c0" ::"i"(Word) : "memory");
}

constexpr InvalidCase InvalidCases[] = {
    {0x000000ff, NativeInvalid<0x000000ff>}, // UDF #255
    {0xffffffff, NativeInvalid<0xffffffff>}, // unallocated
    {0x12c00000, NativeInvalid<0x12c00000>}, // MOVN W with invalid halfword
    {0x32400000, NativeInvalid<0x32400000>}, // logical immediate W with N=1
    {0x0a008000, NativeInvalid<0x0a008000>}, // AND W with shift #32
    {0x0bc00000, NativeInvalid<0x0bc00000>}, // ADD (shifted register) with ROR
    {0x13808000, NativeInvalid<0x13808000>}, // EXTR W with bit index #32
    {0x2e024020, NativeInvalid<0x2e024020>}, // EXT.8B with byte index #8
    {0x1ea00800, NativeInvalid<0x1ea00800>}, // FMUL with reserved precision
    {0x0fc29000, NativeInvalid<0x0fc29000>}, // FMUL by element with reserved 1D arrangement
    {0x4fe29000, NativeInvalid<0x4fe29000>}, // FMUL double precision by element with L=1
    {0x0f069ea0, NativeInvalid<0x0f069ea0>}, // SQRSHRN with immh=0 (reserved modified immediate)
    {0x2f008c20, NativeInvalid<0x2f008c20>}, // SQRSHRUN with immh=0
    {0x5f009420, NativeInvalid<0x5f009420>}, // scalar SQSHRN with immh=0
    {0x0f409420, NativeInvalid<0x0f409420>}, // SQSHRN with immh=1000
    {0x7f409c20, NativeInvalid<0x7f409c20>}, // scalar UQRSHRN with immh=1000

};

bool NativeTraps(const InvalidCase& test) {
    const auto child = fork();
    if (child < 0)
        return false;
    if (!child) {
        std::signal(SIGILL, [](int) { _exit(100); });
        test.reference();
        _exit(0);
    }
    int status;
    pid_t result;
    do {
        result = waitpid(child, &status, 0);
    } while (result < 0 && errno == EINTR);
    return result == child && WIFEXITED(status) && WEXITSTATUS(status) == 100;
}

State MakeState(std::mt19937_64& random, unsigned trial) {
    State state;
    for (auto& x : state.x)
        x = random();
    for (auto& v : state.v)
        v = {random(), random()};
    state.nzcv = uint32_t(random()) & 0xf0000000;
    state.fpcr = uint32_t(random()) & 0x07c00000;
    if (trial % 4 != 0)
        return state;

    constexpr uint64_t Integers[] = {
        0, 1, UINT64_MAX, 0x8000000000000000, 0x7fffffffffffffff, 0x7fffffff, 0x80000000, 0xffffffff,
    };
    for (auto& x : state.x)
        x = Integers[random() % std::size(Integers)];
    constexpr double Floats[] = {
        -0.0,
        0.0,
        2.2,
        -4.3,
        1.5,
        1e-310,
        1e-40,
        1e50,
        std::numeric_limits<double>::infinity(),
        std::numeric_limits<double>::quiet_NaN(),
    };
    for (auto& v : state.v) {
        const auto value = Floats[random() % std::size(Floats)];
        const auto bits = trial % 8 == 0 ? std::bit_cast<uint64_t>(value)
                                         : uint64_t(std::bit_cast<uint32_t>(float(value))) * 0x100000001;
        v = {bits, bits};
    }
    return state;
}

bool LastStateMatches(const TestCase& test, unsigned trial, const State& got, const State& expected) {
    for (unsigned i = 0; i < got.x.size(); ++i) {
        if (got.x[i] == expected.x[i])
            continue;
        std::fprintf(stderr, "%08" PRIx32 " %s trial %u x%u expected %016" PRIx64 " got %016" PRIx64 "\n", test.word,
                     test.mnemonic, trial, i, expected.x[i], got.x[i]);
        return false;
    }
    for (unsigned i = 0; i < got.v.size(); ++i) {
        if (got.v[i].lo == expected.v[i].lo && got.v[i].hi == expected.v[i].hi)
            continue;
        std::fprintf(stderr,
                     "%08" PRIx32 " %s trial %u v%u expected %016" PRIx64 ":%016" PRIx64 " got %016" PRIx64
                     ":%016" PRIx64 "\n",
                     test.word, test.mnemonic, trial, i, expected.v[i].hi, expected.v[i].lo, got.v[i].hi, got.v[i].lo);
        return false;
    }
    if (got.sp != expected.sp) {
        std::fprintf(stderr, "%08" PRIx32 " %s trial %u SP expected %016" PRIx64 " got %016" PRIx64 "\n", test.word,
                     test.mnemonic, trial, expected.sp, got.sp);
        return false;
    }
    if (got.nzcv == expected.nzcv && got.fpsr == expected.fpsr)
        return true;
    std::fprintf(stderr,
                 "%08" PRIx32 " %s trial %u NZCV/FPSR expected %08" PRIx32 "/%08" PRIx32 " got %08" PRIx32 "/%08" PRIx32
                 " FPCR %08" PRIx32 "\n",
                 test.word, test.mnemonic, trial, expected.nzcv, expected.fpsr, got.nzcv, got.fpsr, got.fpcr);
    return false;
}

#ifdef FIBERCPU_TEST_ARM_JIT
class JitCorpus {
    static constexpr uint64_t Address(size_t index) {
        return CodeAddress + index * 12;
    }

    alignas(4096) CodePage page_{};
    std::unique_ptr<X86_RunContext, decltype(&X86_DestroyRun)> run_{nullptr, X86_DestroyRun};
    std::unique_ptr<EmuState, decltype(&X86_Destroy)> cpu_{nullptr, X86_Destroy};

public:
    bool Initialize() {
        static_assert(std::size(Cases) * 12 <= sizeof(page_));
        for (size_t i = 0; i < std::size(Cases); ++i) {
            detail::WriteLittle(page_.data() + i * 12, Cases[i].word);
            detail::WriteLittle(page_.data() + i * 12 + 4, 0x91000252u); // add x18, x18, #0
            detail::WriteLittle(page_.data() + i * 12 + 8, 0x17fffffeu); // b to the instruction under test
        }
        using namespace std::string_view_literals;
        constexpr auto options = "JitMode=exact\0JitHotThreshold=1\0JitWorkers=0\0"sv;
        char error[256]{};
        run_.reset(X86_CreateRun(options.data(), options.size(), error, sizeof(error)));
        if (!run_) {
            std::fprintf(stderr, "Cannot create AArch64 JIT: %s\n", error);
            return false;
        }
        cpu_.reset(X86_CreateForRun(run_.get()));
        if (!cpu_)
            return false;
        AArch64_Reset(cpu_.get());
        return AArch64_MemMapHostPage(cpu_.get(), CodeAddress, page_.data(), 5);
    }

    bool RunCase(const TestCase& test, unsigned trial, const State& initial, const State& expected, bool& installed) {
        const auto pc = Address(size_t(&test - Cases));
        const auto run = [&] {
            *cpu_->arm = initial;
            AArch64_RegWrite(cpu_.get(), 32, pc);
            return AArch64_Run(cpu_.get(), 0, 3, 0) && cpu_->arm->pc == pc;
        };
        if (!trial) {
            if (!run())
                return false;
            const auto* block = cpu_->mmu.lookup_arm_block(pc, page_.data());
            installed = block && block->header.entry != block->FirstOp()->handler;
        }
        return run() && LastStateMatches(test, trial, *cpu_->arm, expected);
    }
};
#endif

bool RelocatedBlockOperands() {
    constexpr uint32_t adr = 0x10000000;
    constexpr uint32_t adrp = 0x90000001;
    constexpr uint32_t literal = 0x18000002;
    constexpr uint32_t call = 0x94000000;
    static bool call_matched = false;
    static bool sequence_matched = false;
    struct Mapping {
        CodePage page{};
        uint64_t base = 0;
    } mapping;
    Memory memory{&mapping};
    memory.executable_page = [](void* opaque, uint64_t pc) -> const uint8_t* {
        const auto& m = *static_cast<Mapping*>(opaque);
        return pc == m.base ? m.page.data() : nullptr;
    };
    memory.read = [](void* opaque, uint64_t address, void* bytes, size_t size, Access) {
        const auto& m = *static_cast<Mapping*>(opaque);
        const auto offset = address - m.base;
        if (size > m.page.size() || offset > m.page.size() - size)
            return false;
        std::memcpy(bytes, m.page.data() + offset, size);
        return true;
    };
    Profile baked{};
    baked.resolve = [](const DecodedInstruction& op, bool dead) -> detail::HandlerFunc {
        switch (detail::CanonicalizeBakedWord(op)) {
        case adr:
            return BakedBinding<adr>(dead);
        case adrp:
            return BakedBinding<adrp>(dead);
        case literal:
            return BakedBinding<literal>(dead);
        case call:
            call_matched = true;
            return BakedBinding<call>(dead);
        default:
            return nullptr;
        }
    };
    baked.resolve_sequence = [](const uint32_t* words, unsigned count, unsigned* matched,
                                uint32_t dead) -> detail::HandlerFunc {
        if (count < 3 || words[0] != adr || words[1] != adrp || words[2] != literal)
            return nullptr;
        *matched = 3;
        sequence_matched = true;
        return BindBakedFusion<adr, adrp, literal>(dead);
    };
    constexpr struct {
        std::array<uint32_t, 4> program;
        int adr_bytes, adrp_bytes, literal_bytes, call_bytes;
    } cases[]{
        {{0x10000060, 0xb0000001, 0x18000102, 0x94000003}, 12, 4096, 32, 12},
        {{0x70ffffa0, 0xf0ffffe1, 0x18ffff42, 0x94000005}, -9, -4096, -24, 20},
    };
    constexpr auto HighPc = fiberish::mem::ArmTaskSize - 4096 + 0x84;
    for (auto pc : std::array<uint64_t, 3>{0x20040, HighPc, 0x20040}) {
        mapping.base = pc & ~uint64_t{4095};
        const auto offset = pc - mapping.base;
        for (const auto& test : cases) {
            mapping.page.fill(0);
            const auto target = offset + 12 + test.call_bytes;
            constexpr uint32_t Value = 0xe1234567;
            for (unsigned i = 0; i < test.program.size(); ++i)
                detail::WriteLittle(mapping.page.data() + offset + i * 4, test.program[i]);
            detail::WriteLittle(mapping.page.data() + target, 0xaa1e03e3u);     // mov x3, x30
            detail::WriteLittle(mapping.page.data() + target + 4, 0xd4000001u); // svc #0
            detail::WriteLittle(mapping.page.data() + offset + 8 + test.literal_bytes, Value);
            for (const auto& profile : {Profile{}, baked}) {
                call_matched = sequence_matched = false;
                State state{};
                state.pc = pc;
                const auto result = Run(state, memory, 10, profile);
                if (result.reason != Stop::Syscall || result.executed != 6 || state.pc != mapping.base + target + 8 ||
                    state.x[0] != pc + test.adr_bytes || state.x[1] != mapping.base + test.adrp_bytes ||
                    state.x[2] != Value || state.x[30] != pc + 16 || state.x[3] != pc + 16)
                    return false;
                if (profile.resolve && (!call_matched || !sequence_matched))
                    return false;
            }
        }
    }
    return true;
}

} // namespace

int main() {
#ifdef FIBERCPU_TEST_ARM_JIT
    FkTlbBootstrap();
#endif
    if (!RelocatedBlockOperands()) {
        std::fprintf(stderr, "PC-relative operands or LR changed after relocating the block\n");
        return 1;
    }
    std::mt19937_64 random(Seed);
    CodePage executable_page{};
    detail::WriteLittle(executable_page.data() + 4, 0xd503201fu); // NOP
    Memory uncached{&executable_page};
    uncached.read = [](void* context, uint64_t address, void* bytes, size_t size, Access access) {
        if (access != Access::Execute || address < CodeAddress || address - CodeAddress + size > sizeof(CodePage))
            return false;
        std::memcpy(bytes, static_cast<const CodePage*>(context)->data() + (address - CodeAddress), size);
        return true;
    };
    Memory mapped = uncached;
    mapped.executable_page = [](void* context, uint64_t address) -> const uint8_t* {
        return address == CodeAddress ? static_cast<const CodePage*>(context)->data() : nullptr;
    };
    Profile profile{};
    profile.resolve = [](const DecodedInstruction& op, bool omit_nzcv) -> detail::HandlerFunc {
        const auto* test = FindCase(op.word);
        if (!test || omit_nzcv)
            return nullptr;
        return test->handler;
    };
    unsigned failing = 0;
    unsigned baked_cases = 0;
    unsigned dead_nzcv_cases = 0;
#ifdef FIBERCPU_TEST_ARM_JIT
    JitCorpus jit;
    if (!jit.Initialize())
        return 1;
    unsigned jit_cases = 0;
#endif
    for (const auto& test : Cases) {
        const auto op = Decode(test.word);
        const auto binding = detail::Lower(op);
        if (!binding.handler) {
            std::fprintf(stderr, "%08" PRIx32 " %s lacks a direct handler\n", test.word, test.mnemonic);
            ++failing;
            continue;
        }
        const auto dead_nzcv = detail::LowerDeadNZCV(op);
        if ((dead_nzcv.handler != nullptr) != test.supports_dead_nzcv) {
            std::fprintf(stderr, "%08" PRIx32 " %s has the wrong dead-NZCV binding\n", test.word, test.mnemonic);
            ++failing;
            continue;
        }
        baked_cases += test.handler != nullptr;
        dead_nzcv_cases += dead_nzcv.handler != nullptr;
#ifdef FIBERCPU_TEST_ARM_JIT
        bool jit_installed = false;
#endif
        detail::WriteLittle(executable_page.data(), test.word);
        for (unsigned trial = 0; trial < TrialsPerCase; ++trial) {
            auto expected = MakeState(random, trial);
            auto got = expected;
            test.reference(expected);
            got.sp = expected.sp; // The corpus reads SP without modifying it.
            auto baked = got;
            auto block = got;
            const auto initial = got;
            got.pc = CodeAddress;
            const auto step = Run(got, uncached, 1);
            if (step.reason != Stop::Budget || step.executed != 1 || got.pc != CodeAddress + 4) {
                std::fprintf(stderr, "%08" PRIx32 " %s trial %u stopped with %u\n", test.word, test.mnemonic, trial,
                             unsigned(step.reason));
                ++failing;
                break;
            }
            if (!LastStateMatches(test, trial, got, expected)) {
                ++failing;
                break;
            }
#ifdef FIBERCPU_TEST_ARM_JIT
            if (!jit.RunCase(test, trial, initial, expected, jit_installed)) {
                std::fprintf(stderr, "%08" PRIx32 " %s trial %u failed through direct JIT\n", test.word, test.mnemonic,
                             trial);
                ++failing;
                break;
            }
#endif
            if (test.handler) {
                baked.pc = CodeAddress;
                const auto baked_step = Run(baked, uncached, 1, profile);
                if (baked_step.reason != Stop::Budget || baked_step.executed != 1 || baked.pc != CodeAddress + 4 ||
                    !LastStateMatches(test, trial, baked, expected)) {
                    std::fprintf(stderr, "%08" PRIx32 " %s trial %u failed in the baked handler\n", test.word,
                                 test.mnemonic, trial);
                    ++failing;
                    break;
                }
            }
            block.pc = CodeAddress;
            const auto outcome = Run(block, mapped, 2, profile);
            if (outcome.reason != Stop::Budget || outcome.executed != 2 || block.pc != CodeAddress + 8 ||
                !LastStateMatches(test, trial, block, expected)) {
                std::fprintf(stderr, "%08" PRIx32 " %s trial %u failed through block dispatch\n", test.word,
                             test.mnemonic, trial);
                ++failing;
                break;
            }
            if (dead_nzcv.handler) {
                auto elided_expected = expected;
                elided_expected.nzcv = initial.nzcv;
                Profile dead_profile{};
                dead_profile.resolve = [](const DecodedInstruction& instruction, bool) {
                    return detail::LowerDeadNZCV(instruction).handler;
                };
                auto threaded = initial;
                threaded.pc = CodeAddress;
                const auto result = Run(threaded, mapped, 2, dead_profile);
                if (result.reason != Stop::Budget || result.executed != 2 || threaded.pc != CodeAddress + 8 ||
                    !LastStateMatches(test, trial, threaded, elided_expected)) {
                    std::fprintf(stderr, "%08" PRIx32 " %s trial %u failed through dead-NZCV dispatch\n", test.word,
                                 test.mnemonic, trial);
                    ++failing;
                    break;
                }
            }
        }
#ifdef FIBERCPU_TEST_ARM_JIT
        jit_cases += jit_installed;
#endif
    }
    for (const auto& test : InvalidCases) {
        detail::WriteLittle(executable_page.data(), test.word);
        State state;
        state.pc = CodeAddress;
        if (Run(state, uncached, 1).reason == Stop::Undefined && NativeTraps(test))
            continue;
        std::fprintf(stderr, "Undefined instruction mismatch at %08" PRIx32 "\n", test.word);
        ++failing;
    }
    if (failing)
        return 1;
    std::printf("%zu AArch64 instructions matched native hardware directly and through block dispatch\n"
                "using %u states per encoding (seed %u).\n"
                "%u baked instructions matched the same reference. %zu invalid encodings trapped in both.\n"
                "%u dead-NZCV handlers preserved the input flags and matched all other native outputs.\n",
                std::size(Cases), TrialsPerCase, Seed, baked_cases, std::size(InvalidCases), dead_nzcv_cases);
#ifdef FIBERCPU_TEST_ARM_JIT
    if (!jit_cases)
        return 1;
    std::printf("%u encodings matched through installed direct JIT entries and %zu used interpreter handlers.\n",
                jit_cases, std::size(Cases) - jit_cases);
#endif
    return 0;
}
