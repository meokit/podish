struct WasmVectorBuilder {
    SingleBlockEmitter& emitter;
    const JitOp& instruction;
    uint8_t reg;
    uint8_t rm;
    bool memory;
    uint32_t eip;
    uint32_t live_flags;

    enum class ValueKind { VectorLocal, ScalarLocal, Stack, Zero };
    struct Value {
        uint32_t local;
        ValueKind kind;
    };

    uint8_t VectorReg() const { return reg; }
    uint8_t VectorRm() const { return rm; }
    bool VectorSourceIsMemory() const { return memory; }
    Value ReadVectorReg(uint8_t n) const { return {emitter.xmm_local_[n], ValueKind::VectorLocal}; }
    bool RestartVectorRead() const { return false; }
    bool FinishVector() const { return true; }
    Value ZeroVector() const { return {0, ValueKind::Zero}; }

    void Get(Value value) const {
        if (value.kind == ValueKind::Zero)
            emitter.w_.V128ConstZero();
        else if (value.kind != ValueKind::Stack)
            emitter.w_.LocalGet(value.local);
    }

    bool WriteVectorReg(uint8_t n, Value value) const {
        Get(value);
        emitter.w_.LocalSet(emitter.xmm_local_[n]);
        emitter.MarkXmmDirty(n);
        return true;
    }

    bool WriteVectorGpr(uint8_t n, Value value) const {
        Get(value);
        emitter.EmitWriteRegFromStack(n, 32);
        return true;
    }

    template <unsigned lane_bytes>
    Value VectorSignMask(Value source) const {
        Get(source);
        if constexpr (lane_bytes == 1) emitter.w_.I8x16Bitmask();
        if constexpr (lane_bytes == 4) emitter.w_.I32x4Bitmask();
        if constexpr (lane_bytes == 8) emitter.w_.I64x2Bitmask();
        return {0, ValueKind::Stack};
    }

    template <unsigned lane_bytes>
    Value ShuffleVector(Value left, Value right, const std::array<uint8_t, 16 / lane_bytes>& lanes) const {
        std::array<uint8_t, 16> mask{};
        for (unsigned i = 0; i < mask.size(); ++i)
            mask[i] = uint8_t(lanes[i / lane_bytes] * lane_bytes + i % lane_bytes);
        Get(left);
        Get(right);
        emitter.w_.I8x16Shuffle(mask.data());
        return {0, ValueKind::Stack};
    }

    void GuestAddress() const {
        emitter.EmitComputeLinearAddress(instruction.dec);
        emitter.w_.LocalSet(emitter.loc_addr_);
    }

    template <unsigned dest_half, unsigned source_half>
    Value MoveVectorHalf(Value destination, Value source) const {
        static constexpr std::array<uint8_t, 2> lanes{dest_half == 0 ? uint8_t(2 + source_half) : uint8_t(0),
                                                      dest_half == 1 ? uint8_t(2 + source_half) : uint8_t(1)};
        return ShuffleVector<8>(destination, source, lanes);
    }

    template <unsigned half>
    std::optional<Value> ReadVectorHalf(Value destination) const {
        GuestAddress();
        emitter.EmitGuestReadV128Load64Lane(emitter.loc_addr_, destination.local, half, eip);
        return Value{0, ValueKind::Stack};
    }

    template <unsigned half>
    bool WriteVectorHalf(Value source) const {
        GuestAddress();
        emitter.EmitGuestWriteV128Lane64(emitter.loc_addr_, source.local, half, eip);
        return true;
    }

    template <i386::builder::VectorDuplicate shape>
    Value DuplicateVector(Value source) const {
        using i386::builder::VectorDuplicate;
        if constexpr (shape == VectorDuplicate::LowDouble)
            return ShuffleVector<8>(source, source, {0, 0});
        else if constexpr (shape == VectorDuplicate::LowSingle)
            return ShuffleVector<4>(source, source, {0, 0, 2, 2});
        else
            return ShuffleVector<4>(source, source, {1, 1, 3, 3});
    }

    std::optional<Value> ReadSplatDouble() const {
        GuestAddress();
        emitter.EmitGuestReadV128Load64Splat(emitter.loc_addr_, eip);
        return Value{0, ValueKind::Stack};
    }

    std::optional<Value> ReadDwordZero() const {
        if (memory) {
            GuestAddress();
            emitter.EmitGuestReadV128Load32Zero(emitter.loc_addr_, eip);
        } else {
            emitter.w_.V128ConstZero();
            emitter.EmitReadReg(rm, 32);
            emitter.w_.I32x4ReplaceLane(0);
        }
        return Value{0, ValueKind::Stack};
    }

    Value LowVectorDword(Value source) const {
        Get(source);
        emitter.w_.I32x4ExtractLane(0);
        return {0, ValueKind::Stack};
    }

    Value ZeroVectorHigh(Value source) const { return ShuffleVector<8>(source, ZeroVector(), {0, 2}); }

    std::optional<Value> ReadVectorLow64() const {
        if (!memory) return ReadVectorReg(rm);
        GuestAddress();
        emitter.EmitGuestReadV128Load64Zero(emitter.loc_addr_, eip);
        emitter.w_.LocalSet(emitter.loc_v128_0_);
        return Value{emitter.loc_v128_0_, ValueKind::VectorLocal};
    }

    template <i386::builder::VectorConversion conversion>
    Value ConvertVectorScalar(Value destination, Value source) const {
        using i386::builder::VectorConversion;
        using i386::builder::VectorForm;
        Get(destination);
        if constexpr (conversion == VectorConversion::ScalarSingleToDouble) {
            GetScalar<VectorForm::ScalarF32>(source);
            emitter.w_.F64PromoteF32();
            return ReplaceLowVector<VectorForm::ScalarF64>();
        } else {
            GetScalar<VectorForm::ScalarF64>(source);
            emitter.w_.F32DemoteF64();
            return ReplaceLowVector<VectorForm::ScalarF32>();
        }
    }

    template <i386::builder::VectorConversion conversion>
    Value ConvertVectorPacked(Value source) const {
        using i386::builder::VectorConversion;
        Get(source);
        if constexpr (conversion == VectorConversion::PackedDoubleToSingle)
            emitter.w_.F32x4DemoteF64x2Zero();
        else if constexpr (conversion == VectorConversion::DwordsToPackedDouble)
            emitter.w_.F64x2ConvertLowI32x4S();
        else
            emitter.w_.F64x2PromoteLowF32x4();
        return {0, ValueKind::Stack};
    }

    std::optional<Value> ReadConversionDword() const {
        if (memory) {
            GuestAddress();
            emitter.EmitGuestRead(emitter.loc_addr_, 32, eip);
        } else {
            emitter.EmitReadReg(rm, 32);
        }
        emitter.w_.LocalSet(emitter.loc_tmp1_);
        return Value{emitter.loc_tmp1_, ValueKind::ScalarLocal};
    }

    template <i386::builder::VectorForm form>
    bool ConvertIntToVectorScalar(Value source) const {
        Get(ReadVectorReg(reg));
        Get(source);
        if constexpr (form == i386::builder::VectorForm::ScalarF64)
            emitter.w_.F64ConvertI32S();
        else
            emitter.w_.F32ConvertI32S();
        return WriteVectorReg(reg, ReplaceLowVector<form>());
    }

    template <i386::builder::VectorForm form, bool truncate>
    bool ConvertVectorScalarToInt(Value source) const {
        constexpr bool wide = form == i386::builder::VectorForm::ScalarF64;
        auto& w = emitter.w_;
        const auto input = wide ? emitter.loc_f64_0_ : emitter.loc_f32_0_;
        GetScalar<form>(source);
        if constexpr (!truncate) {
            constexpr auto nearest = wide ? &WasmCodeEmitter::F64Nearest : &WasmCodeEmitter::F32Nearest;
            (w.*nearest)();
        }
        w.LocalTee(input);
        constexpr auto saturate = wide ? &WasmCodeEmitter::I32TruncSatF64S : &WasmCodeEmitter::I32TruncSatF32S;
        (w.*saturate)();

        // Ordered range check selects x86's indefinite integer on overflow
        // and NaN. The block prologue guards default MXCSR controls.
        w.I32ConstU(0x80000000u);
        w.LocalGet(input);
        if constexpr (wide)
            w.F64Const(-2147483648.0);
        else
            w.F32Const(-2147483648.0f);
        constexpr auto greater_equal = wide ? &WasmCodeEmitter::F64Ge : &WasmCodeEmitter::F32Ge;
        (w.*greater_equal)();
        w.LocalGet(input);
        if constexpr (wide)
            w.F64Const(2147483648.0);
        else
            w.F32Const(2147483648.0f);
        constexpr auto less = wide ? &WasmCodeEmitter::F64Lt : &WasmCodeEmitter::F32Lt;
        (w.*less)();
        w.I32And();
        w.Select();
        return WriteVectorGpr(reg, {0, ValueKind::Stack});
    }

    bool VectorCompareFlagsLive() const { return (live_flags & DFE_ALL_FLAGS) != 0; }
    void BeforeVectorCompare() const {
        if (memory && emitter.flags_.kind != LazyFlagKind::Clean && VectorCompareFlagsLive()) emitter.FlushFlags();
    }

    template <i386::builder::VectorForm form>
    bool CompareVectorScalars(Value destination, Value source) const {
        constexpr bool wide = form == i386::builder::VectorForm::ScalarF64;
        auto& w = emitter.w_;
        const auto left = wide ? emitter.loc_f64_0_ : emitter.loc_f32_0_;
        const auto right = wide ? emitter.loc_f64_1_ : emitter.loc_f32_1_;
        constexpr auto less_equal = wide ? &WasmCodeEmitter::F64Le : &WasmCodeEmitter::F32Le;
        constexpr auto greater = wide ? &WasmCodeEmitter::F64Gt : &WasmCodeEmitter::F32Gt;
        constexpr auto equal = wide ? &WasmCodeEmitter::F64Eq : &WasmCodeEmitter::F32Eq;
        constexpr auto less = wide ? &WasmCodeEmitter::F64Lt : &WasmCodeEmitter::F32Lt;
        GetScalar<form>(destination);
        w.LocalSet(left);
        if (source.kind != ValueKind::ScalarLocal) {
            GetScalar<form>(source);
            w.LocalSet(right);
        }
        const auto compare = [&](auto op) {
            w.LocalGet(left);
            w.LocalGet(right);
            (w.*op)();
        };
        compare(less_equal);
        compare(greater);
        w.I32Or();
        w.LocalSet(emitter.loc_tmp1_);

        w.I32Const(CF_MASK);
        w.I32Const(ZF_MASK);
        w.I32Const(0);
        compare(equal);
        w.Select();
        compare(less);
        w.Select();
        w.I32Const(ZF_MASK | PF_MASK | CF_MASK);
        w.LocalGet(emitter.loc_tmp1_);
        w.Select();
        emitter.EmitPackFlagsCache(ARITHMETIC_FLAGS_MASK, emitter.loc_tmp1_);
        emitter.flags_.kind = LazyFlagKind::Clean;
        return true;
    }

    template <i386::builder::VectorForm form, bool aligned, bool move = false>
    std::optional<Value> ReadVectorSource() const {
        using i386::builder::VectorForm;
        if (!memory) return ReadVectorReg(rm);
        GuestAddress();
        if constexpr (i386::builder::ScalarVector<form> && !move) {
            if constexpr (form == VectorForm::ScalarF64) {
                emitter.EmitGuestReadF64(emitter.loc_addr_, eip);
                emitter.w_.LocalSet(emitter.loc_f64_1_);
                return Value{emitter.loc_f64_1_, ValueKind::ScalarLocal};
            } else {
                emitter.EmitGuestReadF32(emitter.loc_addr_, eip);
                emitter.w_.LocalSet(emitter.loc_f32_1_);
                return Value{emitter.loc_f32_1_, ValueKind::ScalarLocal};
            }
        } else {
            if constexpr (form == VectorForm::ScalarF64)
                emitter.EmitGuestReadV128Load64Zero(emitter.loc_addr_, eip);
            else if constexpr (form == VectorForm::ScalarF32)
                emitter.EmitGuestReadV128Load32Zero(emitter.loc_addr_, eip);
            else
                emitter.EmitGuestReadV128(emitter.loc_addr_, aligned, eip);
            if constexpr (move) {
                return Value{0, ValueKind::Stack};
            } else {
                emitter.w_.LocalSet(emitter.loc_v128_0_);
                return Value{emitter.loc_v128_0_, ValueKind::VectorLocal};
            }
        }
    }

    template <i386::builder::VectorForm form, bool aligned>
    bool WriteVectorMemory(Value value) const {
        using i386::builder::VectorForm;
        GuestAddress();
        if constexpr (form == VectorForm::ScalarF64)
            emitter.EmitGuestWriteV128Lane64(emitter.loc_addr_, value.local, 0, eip);
        else if constexpr (form == VectorForm::ScalarF32)
            emitter.EmitGuestWriteV128Lane32(emitter.loc_addr_, value.local, 0, eip);
        else
            emitter.EmitGuestWriteV128(emitter.loc_addr_, value.local, aligned, eip);
        return true;
    }

    template <i386::builder::VectorForm form>
    void GetScalar(Value value) const {
        Get(value);
        if (value.kind == ValueKind::VectorLocal) {
            if constexpr (form == i386::builder::VectorForm::ScalarF64)
                emitter.w_.F64x2ExtractLane(0);
            else
                emitter.w_.F32x4ExtractLane(0);
        }
    }

    template <i386::builder::VectorForm form>
    Value ReplaceLowVector() const {
        if constexpr (form == i386::builder::VectorForm::ScalarF64)
            emitter.w_.F64x2ReplaceLane(0);
        else
            emitter.w_.F32x4ReplaceLane(0);
        return {0, ValueKind::Stack};
    }

    template <i386::builder::VectorForm form>
    Value MoveLowVector(Value destination, Value source) const {
        Get(destination);
        GetScalar<form>(source);
        return ReplaceLowVector<form>();
    }

    template <i386::builder::VectorForm form, bool is_min>
    Value SelectOrderedVector(Value destination, Value source) const {
        using i386::builder::VectorForm;
        auto& w = emitter.w_;
        if constexpr (i386::builder::ScalarVector<form>) {
            constexpr bool wide = form == VectorForm::ScalarF64;
            const auto lhs = wide ? emitter.loc_f64_0_ : emitter.loc_f32_0_;
            const auto rhs = wide ? emitter.loc_f64_1_ : emitter.loc_f32_1_;
            GetScalar<form>(destination);
            w.LocalSet(lhs);
            if (source.kind != ValueKind::ScalarLocal) {
                GetScalar<form>(source);
                w.LocalSet(rhs);
            }
            Get(destination);
            w.LocalGet(lhs);
            w.LocalGet(rhs);
            w.LocalGet(lhs);
            w.LocalGet(rhs);
            if constexpr (wide) {
                if constexpr (is_min)
                    w.F64Lt();
                else
                    w.F64Gt();
            } else {
                if constexpr (is_min)
                    w.F32Lt();
                else
                    w.F32Gt();
            }
            w.Select();
            return ReplaceLowVector<form>();
        } else {
            // Reversed pseudo-min/max operands make the source win on
            // ties and unordered comparisons.
            Get(source);
            Get(destination);
            if constexpr (form == VectorForm::PackedF64) {
                if constexpr (is_min)
                    w.F64x2Pmin();
                else
                    w.F64x2Pmax();
            } else {
                if constexpr (is_min)
                    w.F32x4Pmin();
                else
                    w.F32x4Pmax();
            }
            return {0, ValueKind::Stack};
        }
    }

    template <i386::builder::VectorForm form>
    Value ScalarVectorSquareRoot(Value destination, Value source) const {
        Get(destination);
        GetScalar<form>(source);
        if constexpr (form == i386::builder::VectorForm::ScalarF64)
            emitter.w_.F64Sqrt();
        else
            emitter.w_.F32Sqrt();
        return ReplaceLowVector<form>();
    }

    template <i386::builder::VectorForm form>
    Value PackedVectorSquareRoot(Value source) const {
        Get(source);
        if constexpr (form == i386::builder::VectorForm::PackedF64)
            emitter.w_.F64x2Sqrt();
        else
            emitter.w_.F32x4Sqrt();
        return {0, ValueKind::Stack};
    }

    template <i386::builder::VectorForm form, bool high>
    static constexpr auto UnpackMask() {
        using i386::builder::VectorForm;
        constexpr unsigned bytes_per_lane = form == VectorForm::I8                                     ? 1
                                            : form == VectorForm::I16                                  ? 2
                                            : form == VectorForm::I64 || form == VectorForm::PackedF64 ? 8
                                                                                                       : 4;
        std::array<uint8_t, 16> mask{};
        for (unsigned i = 0; i < mask.size(); ++i) {
            const auto output_lane = i / bytes_per_lane;
            const auto input_lane = (high ? 8 / bytes_per_lane : 0) + (output_lane / 2);
            mask[i] = uint8_t((output_lane % 2) * 16 + input_lane * bytes_per_lane + i % bytes_per_lane);
        }
        return mask;
    }

    template <i386::builder::VectorBinary operation, i386::builder::VectorForm form>
    Value ComputeVectorBinary(Value destination, Value source) const {
        using i386::builder::VectorBinary;
        using i386::builder::VectorForm;
        auto& w = emitter.w_;
        if constexpr (operation == VectorBinary::Xor) {
            if (source.local == destination.local) {
                w.V128ConstZero();
                return {0, ValueKind::Stack};
            }
        }
        if constexpr (operation == VectorBinary::AndNot) {
            // Wasm andnot inverts its second operand.
            Get(source);
            Get(destination);
            w.V128AndNot();
        } else if constexpr (i386::builder::ScalarVector<form>) {
            Get(destination);
            GetScalar<form>(destination);
            GetScalar<form>(source);
            EmitFpPrimitive<operation, form>();
            return ReplaceLowVector<form>();
        } else {
            Get(destination);
            Get(source);
            if constexpr (operation == VectorBinary::UnpackLow || operation == VectorBinary::UnpackHigh) {
                constexpr auto mask = UnpackMask<form, operation == VectorBinary::UnpackHigh>();
                w.I8x16Shuffle(mask.data());
            } else if constexpr (form == VectorForm::PackedF32 || form == VectorForm::PackedF64) {
                EmitFpPrimitive<operation, form>();
            } else if constexpr (form == VectorForm::Bits) {
                if constexpr (operation == VectorBinary::And) w.V128And();
                if constexpr (operation == VectorBinary::Or) w.V128Or();
                if constexpr (operation == VectorBinary::Xor) w.V128Xor();
            } else {
                EmitIntegerPrimitive<operation, form>();
            }
        }
        return {0, ValueKind::Stack};
    }

    template <i386::builder::VectorBinary operation, i386::builder::VectorForm form>
    void EmitFpPrimitive() const {
        using i386::builder::VectorBinary;
        using i386::builder::VectorForm;
        auto& w = emitter.w_;
#define FIBERCPU_WASM_FP(Op, Inst)                                    \
    if constexpr (operation == VectorBinary::Op) {                    \
        if constexpr (form == VectorForm::ScalarF32) w.F32##Inst();   \
        if constexpr (form == VectorForm::ScalarF64) w.F64##Inst();   \
        if constexpr (form == VectorForm::PackedF32) w.F32x4##Inst(); \
        if constexpr (form == VectorForm::PackedF64) w.F64x2##Inst(); \
    }
        FIBERCPU_WASM_FP(Add, Add)
        FIBERCPU_WASM_FP(Subtract, Sub)
        FIBERCPU_WASM_FP(Multiply, Mul)
        FIBERCPU_WASM_FP(Divide, Div)
#undef FIBERCPU_WASM_FP
    }

    template <i386::builder::VectorBinary operation, i386::builder::VectorForm form>
    void EmitIntegerPrimitive() const {
        using i386::builder::VectorBinary;
        using i386::builder::VectorForm;
        auto& w = emitter.w_;
#define FIBERCPU_WASM_INTEGER(Op, Inst)                         \
    if constexpr (operation == VectorBinary::Op) {              \
        if constexpr (form == VectorForm::I8) w.I8x16##Inst();  \
        if constexpr (form == VectorForm::I16) w.I16x8##Inst(); \
        if constexpr (form == VectorForm::I32) w.I32x4##Inst(); \
    }
        FIBERCPU_WASM_INTEGER(Add, Add)
        FIBERCPU_WASM_INTEGER(Subtract, Sub)
        FIBERCPU_WASM_INTEGER(Equal, Eq)
        FIBERCPU_WASM_INTEGER(GreaterSigned, GtS)
#undef FIBERCPU_WASM_INTEGER
        if constexpr (form == VectorForm::I64 && operation == VectorBinary::Add) w.I64x2Add();
        if constexpr (form == VectorForm::I64 && operation == VectorBinary::Subtract) w.I64x2Sub();
        if constexpr (operation == VectorBinary::Min) w.I8x16MinU();
        if constexpr (operation == VectorBinary::Max) w.I8x16MaxU();
    }
};

bool EmitBuilderSseInstruction(const JitOp& jop, uint16_t op, uint8_t reg, uint8_t rm, uint8_t subop, bool is_mem,
                               uint32_t live, uint32_t inst_eip) {
    using namespace i386::builder;
    WasmVectorBuilder builder{*this, jop, reg, rm, is_mem, inst_eip, live};
    const auto prefixes = jop.dec.prefixes.flags;
    const bool p66 = prefixes.opsize != 0;
    const bool pf3 = prefixes.rep != 0;
    const bool pf2 = prefixes.repne != 0;
    const auto float_binary = [&]<VectorBinary operation> {
        return BuildVectorFpForm(p66, pf3, pf2,
                                 [&]<VectorForm form> { return BuildVectorBinary<operation, form>(builder); });
    };

    switch (op) {
        case 0x110:
            if (pf2) return BuildVectorLoad<VectorForm::ScalarF64, false>(builder);
            if (pf3) return BuildVectorLoad<VectorForm::ScalarF32, false>(builder);
            return BuildVectorLoad<VectorForm::Bits, false>(builder);
        case 0x111:
            if (pf2) return BuildVectorStore<VectorForm::ScalarF64, false>(builder);
            if (pf3) return BuildVectorStore<VectorForm::ScalarF32, false>(builder);
            return BuildVectorStore<VectorForm::Bits, false>(builder);
        case 0x112:
            if (pf2) return BuildVectorDuplicate<VectorDuplicate::LowDouble>(builder);
            if (pf3) return BuildVectorDuplicate<VectorDuplicate::LowSingle>(builder);
            return BuildVectorHalfLoad<0>(builder);
        case 0x113:
            return BuildVectorHalfStore<0>(builder);
        case 0x128:
            return BuildVectorLoad<VectorForm::Bits, true>(builder);
        case 0x129:
            return BuildVectorStore<VectorForm::Bits, true>(builder);
        case 0x12A:
            return pf2 ? BuildIntToVectorScalar<VectorForm::ScalarF64>(builder)
                       : BuildIntToVectorScalar<VectorForm::ScalarF32>(builder);
        case 0x12C:
            return pf2 ? BuildVectorScalarToInt<VectorForm::ScalarF64, true>(builder)
                       : BuildVectorScalarToInt<VectorForm::ScalarF32, true>(builder);
        case 0x12D:
            return pf2 ? BuildVectorScalarToInt<VectorForm::ScalarF64, false>(builder)
                       : BuildVectorScalarToInt<VectorForm::ScalarF32, false>(builder);
        case 0x12E:
        case 0x12F:
            return p66 ? BuildVectorScalarCompare<VectorForm::ScalarF64>(builder)
                       : BuildVectorScalarCompare<VectorForm::ScalarF32>(builder);
        case 0x16F:
            return p66 ? BuildVectorLoad<VectorForm::Bits, true>(builder)
                       : BuildVectorLoad<VectorForm::Bits, false>(builder);
        case 0x17F:
            return p66 ? BuildVectorStore<VectorForm::Bits, true>(builder)
                       : BuildVectorStore<VectorForm::Bits, false>(builder);
        case 0x114:
            return p66 ? BuildVectorBinary<VectorBinary::UnpackLow, VectorForm::PackedF64>(builder)
                       : BuildVectorBinary<VectorBinary::UnpackLow, VectorForm::PackedF32>(builder);
        case 0x115:
            return p66 ? BuildVectorBinary<VectorBinary::UnpackHigh, VectorForm::PackedF64>(builder)
                       : BuildVectorBinary<VectorBinary::UnpackHigh, VectorForm::PackedF32>(builder);
        case 0x116:
            if (pf3) return BuildVectorDuplicate<VectorDuplicate::HighSingle>(builder);
            return BuildVectorHalfLoad<1>(builder);
        case 0x117:
            return BuildVectorHalfStore<1>(builder);
        case 0x150:
            return p66 ? BuildVectorSignMask<8>(builder) : BuildVectorSignMask<4>(builder);
        case 0x151:
            return BuildVectorFpForm(p66, pf3, pf2,
                                     [&]<VectorForm form> { return BuildVectorSquareRoot<form>(builder); });
        case 0x158:
            return float_binary.template operator()<VectorBinary::Add>();
        case 0x159:
            return float_binary.template operator()<VectorBinary::Multiply>();
        case 0x15A:
            if (p66) return BuildVectorConvert<VectorConversion::PackedDoubleToSingle>(builder);
            if (pf2) return BuildVectorConvert<VectorConversion::ScalarDoubleToSingle>(builder);
            if (pf3) return BuildVectorConvert<VectorConversion::ScalarSingleToDouble>(builder);
            return BuildVectorConvert<VectorConversion::PackedSingleToDouble>(builder);
        case 0x15C:
            return float_binary.template operator()<VectorBinary::Subtract>();
        case 0x15D:
            return float_binary.template operator()<VectorBinary::Min>();
        case 0x15E:
            return float_binary.template operator()<VectorBinary::Divide>();
        case 0x15F:
            return float_binary.template operator()<VectorBinary::Max>();
        case 0x154:
        case 0x1DB:
            return BuildVectorBinary<VectorBinary::And, VectorForm::Bits>(builder);
        case 0x155:
        case 0x1DF:
            return BuildVectorBinary<VectorBinary::AndNot, VectorForm::Bits>(builder);
        case 0x156:
        case 0x1EB:
            return BuildVectorBinary<VectorBinary::Or, VectorForm::Bits>(builder);
        case 0x157:
        case 0x1EF:
            return BuildVectorBinary<VectorBinary::Xor, VectorForm::Bits>(builder);
        case 0x162:
            return BuildVectorBinary<VectorBinary::UnpackLow, VectorForm::I32>(builder);
        case 0x164:
            return BuildVectorBinary<VectorBinary::GreaterSigned, VectorForm::I8>(builder);
        case 0x165:
            return BuildVectorBinary<VectorBinary::GreaterSigned, VectorForm::I16>(builder);
        case 0x166:
            return BuildVectorBinary<VectorBinary::GreaterSigned, VectorForm::I32>(builder);
        case 0x16A:
            return BuildVectorBinary<VectorBinary::UnpackHigh, VectorForm::I32>(builder);
        case 0x16C:
            return BuildVectorBinary<VectorBinary::UnpackLow, VectorForm::I64>(builder);
        case 0x16D:
            return BuildVectorBinary<VectorBinary::UnpackHigh, VectorForm::I64>(builder);
        case 0x16E:
            return BuildVectorMovdLoad(builder);
        case 0x170: {
            const auto immediate = uint8_t(GetImm(&jop.dec));
            if (p66) return BuildVectorShuffle<VectorShuffle::Dwords>(builder, immediate);
            if (pf2) return BuildVectorShuffle<VectorShuffle::LowWords>(builder, immediate);
            return BuildVectorShuffle<VectorShuffle::HighWords>(builder, immediate);
        }
        case 0x173: {
            const auto immediate = uint8_t(GetImm(&jop.dec));
            return subop == 3 ? BuildVectorByteShift<false>(builder, immediate)
                              : BuildVectorByteShift<true>(builder, immediate);
        }
        case 0x174:
            return BuildVectorBinary<VectorBinary::Equal, VectorForm::I8>(builder);
        case 0x175:
            return BuildVectorBinary<VectorBinary::Equal, VectorForm::I16>(builder);
        case 0x176:
            return BuildVectorBinary<VectorBinary::Equal, VectorForm::I32>(builder);
        case 0x17E:
            return pf3 ? BuildVectorMovqLoad(builder) : BuildVectorMovdStore(builder);
        case 0x1C6: {
            const auto immediate = uint8_t(GetImm(&jop.dec));
            return p66 ? BuildVectorShuffle<VectorShuffle::Float64>(builder, immediate)
                       : BuildVectorShuffle<VectorShuffle::Float32>(builder, immediate);
        }
        case 0x1D4:
            return BuildVectorBinary<VectorBinary::Add, VectorForm::I64>(builder);
        case 0x1D6:
            return BuildVectorMovqStore(builder);
        case 0x1D7:
            return BuildVectorSignMask<1>(builder);
        case 0x1DA:
            return BuildVectorBinary<VectorBinary::Min, VectorForm::I8>(builder);
        case 0x1DE:
            return BuildVectorBinary<VectorBinary::Max, VectorForm::I8>(builder);
        case 0x1E6:
            return BuildVectorConvert<VectorConversion::DwordsToPackedDouble>(builder);
        case 0x1F8:
            return BuildVectorBinary<VectorBinary::Subtract, VectorForm::I8>(builder);
        case 0x1F9:
            return BuildVectorBinary<VectorBinary::Subtract, VectorForm::I16>(builder);
        case 0x1FA:
            return BuildVectorBinary<VectorBinary::Subtract, VectorForm::I32>(builder);
        case 0x1FB:
            return BuildVectorBinary<VectorBinary::Subtract, VectorForm::I64>(builder);
        case 0x1FC:
            return BuildVectorBinary<VectorBinary::Add, VectorForm::I8>(builder);
        case 0x1FD:
            return BuildVectorBinary<VectorBinary::Add, VectorForm::I16>(builder);
        case 0x1FE:
            return BuildVectorBinary<VectorBinary::Add, VectorForm::I32>(builder);
        default:
            return false;
    }
}
