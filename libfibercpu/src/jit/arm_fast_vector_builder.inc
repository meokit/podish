    static a64::Vec VectorLanes(unsigned reg, unsigned size, bool wide) {
        const auto vector = a64::q(reg);
        switch (size) {
            case 0: return wide ? vector.b16() : vector.b8();
            case 1: return wide ? vector.h8() : vector.h4();
            case 2: return wide ? vector.s4() : vector.s2();
            default: return vector.d2();
        }
    }

    static a64::Vec VectorLane(unsigned reg, unsigned size, unsigned index) {
        const auto vector = a64::q(reg);
        switch (size) {
            case 0: return vector.b(index);
            case 1: return vector.h(index);
            case 2: return vector.s(index);
            default: return vector.d(index);
        }
    }

    void NativeVector(const Instruction& op, unsigned dest, unsigned left, unsigned right) {
        using namespace aarch64::detail;
        using namespace a64::Inst;
        const auto word = op.word;
        if (op.kind == Kind::ScalarFloat) {
            const bool wide = word >> 31;
            const unsigned width = wide ? 64 : 32;
            if (Field(word, 16, 1)) assembler_.fmov(VectorScalar(dest, width), Gpr(left, width));
            else assembler_.fmov(Gpr(dest, width), VectorScalar(left, width));
            return;
        }

        const bool wide = Field(word, 30, 1);
        const bool unsigned_form = Field(word, 29, 1);
        const auto size = Field(word, 22, 2);
        const auto emit = [&](asmjit::InstId id, unsigned element) {
            assembler_.emit(id, VectorLanes(dest, element, wide), VectorLanes(left, element, wide),
                            VectorLanes(right, element, wide));
        };
        switch (DecodeVectorFamily(word)) {
            case VectorFamily::Three: {
                if (Field(word, 11, 5) == 3) {
                    constexpr std::array ids{kIdAnd_v, kIdBic_v, kIdOrr_v, kIdOrn_v,
                                             kIdEor_v, kIdBsl_v, kIdBit_v, kIdBif_v};
                    emit(ids[size + 4 * unsigned_form], 0);
                    break;
                }
                constexpr asmjit::InstId signed_ops[] = {
                    kIdNone, kIdNone, kIdNone, kIdNone, kIdNone, kIdNone, kIdCmgt_v, kIdCmge_v,
                    kIdSshl_v, kIdNone, kIdSrshl_v, kIdNone, kIdSmax_v, kIdSmin_v, kIdSabd_v, kIdSaba_v,
                    kIdAdd_v, kIdCmtst_v, kIdMla_v, kIdMul_v, kIdSmaxp_v, kIdSminp_v, kIdNone, kIdAddp_v,
                };
                constexpr asmjit::InstId unsigned_ops[] = {
                    kIdNone, kIdNone, kIdNone, kIdNone, kIdNone, kIdNone, kIdCmhi_v, kIdCmhs_v,
                    kIdUshl_v, kIdNone, kIdUrshl_v, kIdNone, kIdUmax_v, kIdUmin_v, kIdUabd_v, kIdUaba_v,
                    kIdSub_v, kIdCmeq_v, kIdMls_v, kIdNone, kIdUmaxp_v, kIdUminp_v, kIdNone, kIdNone,
                };
                const auto opcode = Field(word, 11, 5);
                emit(unsigned_form ? unsigned_ops[opcode] : signed_ops[opcode], size);
                break;
            }
            case VectorFamily::Extract:
                assembler_.ext(VectorLanes(dest, 0, wide), VectorLanes(left, 0, wide), VectorLanes(right, 0, wide),
                               asmjit::imm(Field(word, 11, 4)));
                break;
            case VectorFamily::Permute: {
                constexpr std::array ids{kIdNone, kIdUzp1_v, kIdTrn1_v, kIdZip1_v,
                                         kIdNone, kIdUzp2_v, kIdTrn2_v, kIdZip2_v};
                emit(ids[Field(word, 12, 3)], size);
                break;
            }
            case VectorFamily::ModifiedImmediate: {
                const auto mode = Field(word, 12, 4);
                const auto byte = (Field(word, 16, 3) << 5) | Field(word, 5, 5);
                if (mode == 14) {
                    if (unsigned_form) {
                        uint64_t mask = 0;
                        for (unsigned i = 0; i < 8; ++i)
                            if (byte & (1u << i)) mask |= uint64_t{255} << (i * 8);
                        assembler_.movi(wide ? a64::q(dest).d2() : a64::d(dest), asmjit::imm(mask));
                    } else {
                        assembler_.movi(VectorLanes(dest, 0, wide), asmjit::imm(byte));
                    }
                    break;
                }
                const bool half = mode >= 8 && mode < 12;
                const auto reg = VectorLanes(dest, half ? 1 : 2, wide);
                const bool combine = mode < 12 && (mode & 1);
                const auto id = combine ? (unsigned_form ? kIdBic_v : kIdOrr_v)
                                        : (unsigned_form ? kIdMvni_v : kIdMovi_v);
                if (!combine && byte == 0) {
                    // AsmJit canonicalizes a zero immediate to byte lanes
                    // before validating the shift.
                    if (mode < 12) assembler_.emit(id, VectorLanes(dest, 0, wide), asmjit::imm(0));
                    else if (mode == 12) assembler_.emit(id, reg, asmjit::imm(255));
                    else assembler_.emit(id, reg, asmjit::imm(255), asmjit::imm(a64::msl(8)));
                } else {
                    const auto shift = mode >= 12 ? a64::msl((mode - 11) * 8)
                                                  : a64::lsl(((mode >> 1) & (half ? 1 : 3)) * 8);
                    assembler_.emit(id, reg, asmjit::imm(byte), asmjit::imm(shift));
                }
                break;
            }
            case VectorFamily::Copy: {
                const auto imm5 = Field(word, 16, 5);
                const auto copy = Field(word, 11, 4);
                const unsigned lane_size = std::countr_zero(imm5);
                const auto index = imm5 >> (lane_size + 1);
                const auto source = VectorLane(left, lane_size, index);
                const auto gp = Gpr(left, lane_size == 3 ? 64 : 32);
                if (Field(word, 28, 1)) {
                    assembler_.dup(VectorScalar(dest, 8u << lane_size), source);
                } else if (unsigned_form) {
                    assembler_.ins(VectorLane(dest, lane_size, index), VectorLane(left, lane_size, copy >> lane_size));
                } else {
                    switch (copy) {
                        case 0: assembler_.dup(VectorLanes(dest, lane_size, wide), source); break;
                        case 1: assembler_.dup(VectorLanes(dest, lane_size, wide), gp); break;
                        case 3: assembler_.ins(VectorLane(dest, lane_size, index), gp); break;
                        case 5: assembler_.smov(Gpr(dest, wide ? 64 : 32), source); break;
                        case 7: assembler_.umov(Gpr(dest, wide ? 64 : 32), source); break;
                    }
                }
                break;
            }
            default:
                __builtin_unreachable();
        }
    }

    struct NativeVectorBuilder {
        FastArmPrefix& emitter;
        const Instruction& op;
        unsigned dest = 0;
        unsigned left = 0;
        unsigned right = 0;

        void read_vector(unsigned field, unsigned guest) {
            (field == 5 ? left : right) = emitter.VectorRegister(guest, true);
        }
        void read_gpr(unsigned field, unsigned guest) {
            (field == 5 ? left : right) = emitter.Register(guest, true);
        }
        void write_vector(unsigned guest, bool read) {
            dest = emitter.VectorRegister(guest, read, true);
        }
        void write_gpr(unsigned guest) { dest = emitter.Destination(guest); }
        void finish() { emitter.NativeVector(op, dest, left, right); }
    };
