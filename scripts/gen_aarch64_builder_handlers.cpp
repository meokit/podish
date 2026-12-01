#include <cstdlib>
#include <fstream>
#include <ostream>
#include <string>
#include <string_view>

#include "aarch64/builder_control.h"
#include "aarch64/builder_integer.h"
#include "aarch64/builder_memory.h"

namespace {
using fiberish::aarch64::Kind;
using namespace fiberish::aarch64::detail;

class CppBuilder {
    using Value = std::string;
    std::ostream& out_;
    unsigned next_ = 0;

    Value local(std::string expression) {
        auto name = "v" + std::to_string(next_++);
        out_ << "        [[maybe_unused]] const uint64_t " << name << " = " << expression << ";\n";
        return name;
    }

public:
    explicit CppBuilder(std::ostream& out)
        : out_(out) {}

    static Value constant(uint64_t n) {
        return "uint64_t{" + std::to_string(n) + "ULL}";
    }

    static Value operand(BuilderOperand operand) {
        switch (operand) {
        case BuilderOperand::Width:
            return "width";
        case BuilderOperand::Operation:
            return "operation";
        case BuilderOperand::Shift:
            return "shift";
        case BuilderOperand::Word:
            return "uint64_t(op.word)";
        case BuilderOperand::Immediate:
            return "uint64_t(op.immediate)";
        case BuilderOperand::Mask:
            return "uint64_t(op.mask)";
        case BuilderOperand::Mode:
            return "uint64_t(op.mode)";
        case BuilderOperand::Rd:
            return "uint64_t(op.rd)";
        case BuilderOperand::Rn:
            return "uint64_t(op.rn)";
        case BuilderOperand::Rm:
            return "uint64_t(op.rm)";
        case BuilderOperand::Ra:
            return "uint64_t(op.ra)";
        }
        std::abort();
    }

    static Value pc() {
        return "pc";
    }
    static Value bound_target() {
        return "target";
    }

    Value read_gpr(const Value& reg, const Value& sp) {
        return local("registers.Read(unsigned(" + reg + "), 64, bool(" + sp + "))");
    }

    void write_gpr(const Value& reg, const Value& sp, const Value& value) {
        out_ << "        registers.Write(unsigned(" << reg << "), 64, " << value << ", bool(" << sp << "));\n";
    }

    Value read_nzcv() {
        return local("nzcv");
    }
    void write_nzcv(const Value& flags) {
        out_ << "        nzcv = uint32_t(" << flags << ");\n";
    }

    Value test_condition(const Value& flags, const Value& condition) {
        return local("TestCondition(uint32_t(" + flags + "), unsigned(" + condition + "))");
    }

    Value shift(const Value& value, const Value& mode, const Value& amount, const Value& width) {
        return local("Shift(" + value + ", unsigned(" + mode + "), unsigned(" + amount + "), unsigned(" + width + "))");
    }

    Value data_two_source(const Value& left, const Value& right, const Value& operation, const Value& width) {
        // The C++ handler decodes the operation at runtime. Preserve the
        // switch so a variable shift does not execute either division.
        return local("DataTwoSource(" + left + ", " + right + ", unsigned(" + operation + "), unsigned(" + width +
                     "))");
    }

    template <bool UseCarry, bool WriteFlags>
    Value add_sub(const Value& left, const Value& right, const Value& width, const Value& subtract,
                  const Value& set_flags) {
        const auto cpp_bool = [](bool value) { return value ? "true" : "false"; };
        return local(std::string("AddSub<") + cpp_bool(UseCarry) + ", " + cpp_bool(WriteFlags) + ">(nzcv, " + left +
                     ", " + right + ", unsigned(" + width + "), bool(" + subtract + "), bool(" + set_flags + "))");
    }

    void branch(const Value& condition, const Value& target) {
        out_ << "        if (" << condition << ") return Branch(" << target << ");\n";
    }

#define CPP_BINARY(name, token)                                                                                        \
    Value name(const Value& a, const Value& b) {                                                                       \
        return local(a + " " token " " + b);                                                                           \
    }
    CPP_BINARY(add, "+")
    CPP_BINARY(sub, "-")
    CPP_BINARY(mul, "*")
    CPP_BINARY(bit_and, "&")
    CPP_BINARY(bit_or, "|")
    CPP_BINARY(bit_xor, "^")
    CPP_BINARY(eq, "==")
    CPP_BINARY(ne, "!=")
    CPP_BINARY(ult, "<")
    CPP_BINARY(ule, "<=")
#undef CPP_BINARY

    Value bit_not(const Value& a) {
        return local("~" + a);
    }
    Value shl(const Value& a, const Value& b) {
        return local(a + " << (" + b + " & 63)");
    }
    Value lsr(const Value& a, const Value& b) {
        return local(a + " >> (" + b + " & 63)");
    }
    Value asr(const Value& a, const Value& b) {
        return local("uint64_t(std::bit_cast<int64_t>(uint64_t(" + a + ")) >> (" + b + " & 63))");
    }
    Value slt(const Value& a, const Value& b) {
        return local("std::bit_cast<int64_t>(uint64_t(" + a + ")) < std::bit_cast<int64_t>(uint64_t(" + b + "))");
    }
    Value select(const Value& condition, const Value& yes, const Value& no) {
        return local(condition + " ? uint64_t(" + yes + ") : uint64_t(" + no + ")");
    }
    Value clz(const Value& a) {
        return local("uint64_t(std::countl_zero(uint64_t(" + a + ")))");
    }
    Value ctz(const Value& a) {
        return local("uint64_t(std::countr_zero(uint64_t(" + a + ")))");
    }

#define CPP_HELPER(name, helper)                                                                                       \
    Value name(const Value& a, const Value& b) {                                                                       \
        return local(#helper "(" + a + ", " + b + ")");                                                                \
    }
    CPP_HELPER(udiv, BuilderUDiv)
    CPP_HELPER(sdiv, BuilderSDiv)
    CPP_HELPER(umulh, BuilderUMulHigh)
    CPP_HELPER(smulh, BuilderSMulHigh)
#undef CPP_HELPER
};

template <Kind kind>
void EmitHandler(std::ostream& output, std::string_view name) {
    output << "template <> struct GeneratedArmHandler<Kind::" << name
           << "> {\n"
              "    template <unsigned Width, int Operation, int ShiftAmount, bool WriteFlags, class Registers>\n"
              "    A64_INTEGER_INLINE static StepResult Run(const Registers& registers, const DecodedInstruction& op,\n"
              "                                             uint64_t pc, uint32_t& nzcv, uint64_t target) {\n"
              "        [[maybe_unused]] const uint64_t width = Width ? Width : op.width;\n"
              "        [[maybe_unused]] const uint64_t operation = Operation < 0 ? op.operation : Operation;\n"
              "        [[maybe_unused]] const uint64_t shift = ShiftAmount < 0 ? op.shift : ShiftAmount;\n";
    if constexpr (HasBuilderInteger(kind)) {
        output << "        if constexpr (WriteFlags) {\n";
        CppBuilder with_flags(output);
        BuildInteger<kind, false>(with_flags);
        output << "        } else {\n";
        CppBuilder without_flags(output);
        BuildInteger<kind, true>(without_flags);
        output << "        }\n";
    } else {
        CppBuilder builder(output);
        BuildControl<kind>(builder);
    }
    output << "        return {};\n    }\n};\n\n";
}

struct CppMemoryBuilder {
    std::ostream& out;
    std::string_view name;

    template <Kind kind>
    void memory() {
        static_assert(HasBuilderMemory(kind));
        out << "        if (!ProbeLoadStore<Kind::" << name
            << ", Width, Operation, Mode, Shift, Vector, TouchesPin, false, Transfer>(\n"
               "                state, op, BlockTarget<Kind::"
            << name
            << ">(op), state.data_tlb A64_UTLB_ARGS A64_HANDLER_PIN_ARGS)) [[unlikely]]\n"
               "            return {Stop::Replay};\n";
    }
};

template <Kind kind>
void EmitMemoryHandler(std::ostream& output, std::string_view name) {
    output << "template <> struct GeneratedArmMemoryHandler<Kind::" << name
           << "> {\n"
              "    template <unsigned Width, int Operation, int Mode, int Shift, int Vector, bool TouchesPin,\n"
              "              TransferMode Transfer>\n"
              "    A64_FORCE_INLINE static StepResult Run(State& state, const DecodedInstruction& op\n"
              "                                           A64_UTLB_REF_PARAMS A64_HOT_PIN_REF) {\n";
    CppMemoryBuilder builder{output, name};
    BuildMemory<kind>(builder);
    output << "        return {};\n    }\n};\n\n";
}
} // namespace

int main(int argc, char** argv) {
    if (argc != 3)
        return 1;
    std::ofstream output(argv[1]);
    std::ofstream memory(argv[2]);
    if (!output || !memory)
        return 1;
    output << "// Generated by gen_aarch64_builder_handlers.cpp.\n"
              "template <Kind kind> struct GeneratedArmHandler;\n"
              "constexpr bool HasGeneratedArmHandler(Kind kind) {\n"
              "    switch (kind) {\n";
#define ARM_INTEGER(name)                                                                                              \
    if constexpr (HasBuilderInteger(Kind::name))                                                                       \
        output << "        case Kind::" #name ":\n";
#define ARM_BRANCH(name, form)                                                                                         \
    if constexpr (HasBuilderControl(Kind::name))                                                                       \
        output << "        case Kind::" #name ":\n";
#define ARM_MEMORY(name, fallback)
#define ARM_EXTRA(name)
#include "aarch64/operation_catalog.def"
#undef ARM_INTEGER
#undef ARM_BRANCH
#undef ARM_MEMORY
#undef ARM_EXTRA
    output << "            return true;\n        default: return false;\n    }\n}\n\n";
#define ARM_INTEGER(name)                                                                                              \
    if constexpr (HasBuilderInteger(Kind::name))                                                                       \
        EmitHandler<Kind::name>(output, #name);
#define ARM_BRANCH(name, form)                                                                                         \
    if constexpr (HasBuilderControl(Kind::name))                                                                       \
        EmitHandler<Kind::name>(output, #name);
#define ARM_MEMORY(name, fallback)
#define ARM_EXTRA(name)
#include "aarch64/operation_catalog.def"
#undef ARM_INTEGER
#undef ARM_BRANCH
#undef ARM_MEMORY
#undef ARM_EXTRA
    memory << "// Generated by gen_aarch64_builder_handlers.cpp.\n"
              "template <Kind kind> struct GeneratedArmMemoryHandler;\n";
#define ARM_INTEGER(name)
#define ARM_BRANCH(name, form)
#define ARM_MEMORY(name, fallback) EmitMemoryHandler<Kind::name>(memory, #name);
#define ARM_EXTRA(name)
#include "aarch64/operation_catalog.def"
#undef ARM_INTEGER
#undef ARM_BRANCH
#undef ARM_MEMORY
#undef ARM_EXTRA
    return output && memory ? 0 : 1;
}
