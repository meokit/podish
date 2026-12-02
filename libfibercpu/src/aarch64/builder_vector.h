#pragma once

#include "aarch64/register_decoder.h"

namespace fiberish::aarch64::detail {

// These instruction forms can reuse the decoded AArch64 operation with
// remapped operands. A backend supplies the register reads and writes and
// emits the selected instruction when all operands have been accepted.
template <Kind kind, class Builder>
bool BuildVector(Builder& b, const DecodedInstruction& op) {
    static_assert(kind == Kind::ScalarFloat || kind == Kind::Vector);
    const auto word = op.word;
    if constexpr (kind == Kind::ScalarFloat) {
        switch (word & 0xfffffc00) {
            case 0x1e260000:
            case 0x9e660000:
                b.read_vector(5, op.rn);
                b.write_gpr(op.rd);
                break;
            case 0x1e270000:
            case 0x9e670000:
                b.read_gpr(5, op.rn);
                b.write_vector(op.rd, false);
                break;
            default:
                return false;
        }
    } else {
        const auto family = DecodeVectorFamily(word);
        const bool wide = Field(word, 30, 1);
        const auto size = Field(word, 22, 2);
        const auto opcode = Field(word, 11, 5);
        const bool unsigned_form = Field(word, 29, 1);
        const auto three_registers = [&](bool read_destination) {
            b.read_vector(5, op.rn);
            b.read_vector(16, op.rm);
            b.write_vector(op.rd, read_destination);
        };
        if ((word & 0x9f20fc00) == 0x0e201c00) {
            three_registers(unsigned_form && size);
        } else if (family == VectorFamily::Three && !Field(word, 28, 1)) {
            const bool any_size = (opcode >= 6 && opcode <= 8) || opcode == 10 || opcode == 16 || opcode == 17 ||
                                  (opcode == 23 && !unsigned_form);
            const bool narrow = (opcode >= 12 && opcode <= 15) || opcode == 18 || (opcode == 19 && !unsigned_form) ||
                                opcode == 20 || opcode == 21;
            if (!(any_size || narrow) || (size == 3 && (!wide || narrow))) return false;
            three_registers(opcode == 15 || opcode == 18);
        } else if (family == VectorFamily::Extract) {
            if (Field(word, 11, 4) >= (wide ? 16 : 8)) return false;
            three_registers(false);
        } else if (family == VectorFamily::Permute) {
            const auto permute = Field(word, 12, 3);
            if (!(permute & 3) || (size == 3 && !wide)) return false;
            three_registers(false);
        } else if (family == VectorFamily::ModifiedImmediate) {
            const auto mode = Field(word, 12, 4);
            if (mode == 15 || Field(word, 11, 1)) return false;
            b.write_vector(op.rd, mode < 12 && (mode & 1));
        } else if (family == VectorFamily::Copy) {
            const auto imm5 = Field(word, 16, 5);
            const auto copy = Field(word, 11, 4);
            if (!(imm5 & 15)) return false;
            const auto lane_size = std::countr_zero(imm5);
            const bool scalar = Field(word, 28, 1);
            const auto read_vector = [&] { b.read_vector(5, op.rn); };
            const auto write_vector = [&](bool old) { b.write_vector(op.rd, old); };
            if (scalar) {
                if (unsigned_form || copy) return false;
                read_vector();
                write_vector(false);
            } else if (unsigned_form) {
                if (!wide || (copy & ((1 << lane_size) - 1))) return false;
                read_vector();
                write_vector(true);
            } else {
                switch (copy) {
                    case 0:
                        if (!wide && lane_size == 3) return false;
                        read_vector();
                        write_vector(false);
                        break;
                    case 1:
                        if (!std::has_single_bit(imm5) || (!wide && lane_size == 3)) return false;
                        b.read_gpr(5, op.rn);
                        write_vector(false);
                        break;
                    case 3:
                        if (!wide) return false;
                        b.read_gpr(5, op.rn);
                        write_vector(true);
                        break;
                    case 5:
                        if (lane_size >= (wide ? 3 : 2)) return false;
                        read_vector();
                        b.write_gpr(op.rd);
                        break;
                    case 7:
                        if (wide != (lane_size == 3)) return false;
                        read_vector();
                        b.write_gpr(op.rd);
                        break;
                    default:
                        return false;
                }
            }
        } else {
            return false;
        }
    }
    b.finish();
    return true;
}

}  // namespace fiberish::aarch64::detail
