#!/usr/bin/env python3
"""Stage the AArch64 memory replay experiment in an isolated cf4ee31e tree."""

import argparse
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    args = parser.parse_args()
    path = args.source / "libfibercpu/src/aarch64/aarch64.cpp"
    text = path.read_text()

    def replace(old, new):
        nonlocal text
        if text.count(old) != 1:
            raise RuntimeError("expected a fresh cf4ee31e source file")
        text = text.replace(old, new)

    replace("""A64_FORCE_INLINE bool TrySharedMemoryTransfer(State& state, uint32_t word, uint64_t pc,
                                              const HotRegisters& registers A64_UTLB_REF_PARAMS) {
    const auto op = DecodeFields(word);
""", """A64_FORCE_INLINE bool TrySharedMemoryTransfer(State& state, const DecodedInstruction& op, uint64_t pc,
                                              const HotRegisters& registers A64_UTLB_REF_PARAMS) {
""")
    replace("return DecodeSystemOp(word) == SystemOp::ZeroCacheLine", "return DecodeSystemOp(op.word) == SystemOp::ZeroCacheLine")
    replace("""#endif

#if defined(_MSC_VER)
__declspec(noinline)
#elif defined(__GNUC__) || defined(__clang__)
[[gnu::cold, gnu::noinline]]
#endif
StepResult ExecuteMemorySlow(State& state, const Memory& memory, uint32_t word) {
    const auto op = DecodeFields(word);
""", """using SlowMemoryInstruction = const DecodedInstruction&;
#else
using SlowMemoryInstruction = uint32_t;
#endif

#if defined(_MSC_VER)
__declspec(noinline)
#elif defined(__GNUC__) || defined(__clang__)
[[gnu::cold, gnu::noinline]]
#endif
StepResult ExecuteMemorySlow(State& state, const Memory& memory, SlowMemoryInstruction instruction) {
#if FIBERCPU_AARCH64_SMP
    const auto& op = instruction;
#else
    const auto op = DecodeFields(instruction);
#endif
""")
    replace("""#if FIBERCPU_AARCH64_SMP
    // A direct-access tag miss can still hit a shared translation. Retry it
    // here so the plain handler can tail-dispatch without building a frame.
    if (current->Has(RetainsPage) &&
        TrySharedMemoryTransfer(state, word, pc, HotRegisters{state A64_HANDLER_PIN_ARGS} A64_UTLB_ARGS)) {
        A64_DISPATCH_NEXT(current->NextOp());
    }
#endif
""", """#if FIBERCPU_AARCH64_SMP
    const auto instruction = DecodeFields(word);
    // A direct-access tag miss can still hit a shared translation. Retry it
    // here so the plain handler can tail-dispatch without building a frame.
    if (current->Has(RetainsPage) &&
        TrySharedMemoryTransfer(state, instruction, pc, HotRegisters{state A64_HANDLER_PIN_ARGS} A64_UTLB_ARGS)) {
        A64_DISPATCH_NEXT(current->NextOp());
    }
#else
    const auto instruction = word;
#endif
""")
    replace("ExecuteMemorySlow(state, memory, word)", "ExecuteMemorySlow(state, memory, instruction)")
    path.write_text(text)


if __name__ == "__main__":
    main()
