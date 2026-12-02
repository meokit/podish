#include "i386/float80.h"
#include <math.h>
#include <string.h>

#if defined(X86EMU_USE_SOFTFLOAT) || FIBERCPU_AARCH64_SOFTFLOAT
/**
 * Encapsulate SoftFloat 3 internals.
 * We rename the types to avoid naming collisions with system headers (e.g. float32_t on ARM).
 */
#define float16_t soft_float16_t
#define bfloat16_t soft_bfloat16_t
#define float32_t soft_float32_t
#define float64_t soft_float64_t
#define extFloat80_t soft_extFloat80_t

#ifndef SOFTFLOAT_FAST_INT64
#define SOFTFLOAT_FAST_INT64
#endif

// clang-format off
// platform.h defines endianness before internals.h chooses its word layout.
#include "3rdparty/softfloat/platform.h"
#include "3rdparty/softfloat/softfloat.h"
#include "3rdparty/softfloat/internals.h"
// clang-format on

#undef float16_t
#undef bfloat16_t
#undef float32_t
#undef float64_t
#undef extFloat80_t
#endif

#ifndef X86EMU_USE_SOFTFLOAT
static THREAD_LOCAL int g_RoundingMode = 0;  // round_to_nearest
#endif

#if defined(X86EMU_USE_SOFTFLOAT) || FIBERCPU_AARCH64_SOFTFLOAT
static uint32_t save_softfloat_environment(void) {
    return (uint32_t)softfloat_roundingMode | ((uint32_t)softfloat_exceptionFlags << 8) |
           ((uint32_t)softfloat_detectTininess << 16) | ((uint32_t)extF80_roundingPrecision << 24);
}

static void restore_softfloat_environment(uint32_t environment) {
    softfloat_roundingMode = (uint8_t)environment;
    softfloat_exceptionFlags = (uint8_t)(environment >> 8);
    softfloat_detectTininess = (uint8_t)(environment >> 16);
    extF80_roundingPrecision = (uint8_t)(environment >> 24);
}
#endif

uint64_t f80_save_environment(void) {
#ifdef X86EMU_USE_SOFTFLOAT
    return save_softfloat_environment();
#elif FIBERCPU_AARCH64_SOFTFLOAT
    return (uint32_t)g_RoundingMode | ((uint64_t)save_softfloat_environment() << 32);
#else
    return (uint32_t)g_RoundingMode;
#endif
}

void f80_restore_environment(uint64_t environment) {
#ifdef X86EMU_USE_SOFTFLOAT
    restore_softfloat_environment((uint32_t)environment);
#else
    g_RoundingMode = (int)(environment & 0xFF);
#if FIBERCPU_AARCH64_SOFTFLOAT
    restore_softfloat_environment((uint32_t)(environment >> 32));
#endif
#endif
}

void f80_reset_environment(void) {
#ifndef X86EMU_USE_SOFTFLOAT
    g_RoundingMode = round_to_nearest;
#endif
#if defined(X86EMU_USE_SOFTFLOAT) || FIBERCPU_AARCH64_SOFTFLOAT
    softfloat_roundingMode = softfloat_round_near_even;
    softfloat_exceptionFlags = 0;
    softfloat_detectTininess = softfloat_tininess_afterRounding;
    extF80_roundingPrecision = 80;
#endif
}

#ifdef X86EMU_USE_SOFTFLOAT
// Helper to cast between our float80 and SoftFloat's type.
// Layout is guaranteed to be identical in LITTLEENDIAN mode.
static inline soft_extFloat80_t to_soft(float80 f) {
    soft_extFloat80_t out;
    memcpy(&out, &f, sizeof(out));
    return out;
}

static inline float80 from_soft(soft_extFloat80_t f) {
    float80 out;
    memcpy(&out, &f, sizeof(out));
    return out;
}

static inline uint_fast8_t capture_softfloat_flags_begin(void) {
    uint_fast8_t saved_flags = softfloat_exceptionFlags;
    softfloat_exceptionFlags = 0;
    return saved_flags;
}

static inline uint_fast8_t capture_softfloat_flags_end(uint_fast8_t saved_flags) {
    uint_fast8_t op_flags = softfloat_exceptionFlags;
    softfloat_exceptionFlags = saved_flags | op_flags;
    return op_flags;
}

void f80_set_rounding_mode(enum f80_rounding_mode mode) {
    switch (mode) {
        case round_to_nearest:
            softfloat_roundingMode = softfloat_round_near_even;
            break;
        case round_down:
            softfloat_roundingMode = softfloat_round_min;
            break;
        case round_up:
            softfloat_roundingMode = softfloat_round_max;
            break;
        case round_chop:
            softfloat_roundingMode = softfloat_round_minMag;
            break;
    }
}
#else
void f80_set_rounding_mode(enum f80_rounding_mode mode) {
    g_RoundingMode = (int)mode;
    // We could use fesetround() here but it might affect other things.
    // For now we just store it for f80_to_int / f80_round.
}
#endif

#ifndef X86EMU_USE_SOFTFLOAT
static double round_double_for_int_store(double d, bool truncate) {
    if (truncate) return trunc(d);

    switch (g_RoundingMode) {
        case round_to_nearest:
            return rint(d);
        case round_down:
            return floor(d);
        case round_up:
            return ceil(d);
        case round_chop:
            return trunc(d);
        default:
            return d;
    }
}
#endif

#ifdef X86EMU_USE_SOFTFLOAT
float80 f80_from_int(int64_t i) { return from_soft(i64_to_extF80(i)); }

int64_t f80_to_int(float80 f) { return extF80_to_i64(to_soft(f), softfloat_roundingMode, true); }
int64_t f80_trunc_to_int(float80 f) { return extF80_to_i64_r_minMag(to_soft(f), false); }

float80 f80_from_double(double d) {
    union {
        double d;
        uint64_t u;
    } u;
    u.d = d;
    soft_float64_t f64 = {u.u};
    return from_soft(f64_to_extF80(f64));
}

double f80_to_double(float80 f) {
    soft_float64_t f64 = extF80_to_f64(to_soft(f));
    union {
        double d;
        uint64_t u;
    } u;
    u.u = f64.v;
    return u.d;
}
#else
float80 f80_from_int(int64_t i) { return f80_from_double((double)i); }
int64_t f80_trunc_to_int(float80 f) { return (int64_t)trunc(f80_to_double(f)); }

int64_t f80_to_int(float80 f) {
    double d = f80_to_double(f);
    switch (g_RoundingMode) {
        case round_to_nearest:
            return (int64_t)rint(d);
        case round_down:
            return (int64_t)floor(d);
        case round_up:
            return (int64_t)ceil(d);
        case round_chop:
            return (int64_t)trunc(d);
        default:
            return (int64_t)d;
    }
}

float80 f80_from_double(double d) {
    // 64-bit double to 80-bit float80
    // Sign bit
    uint16_t sign = signbit(d) ? 0x8000 : 0x0000;
    if (isnan(d)) return F80_NAN;
    if (isinf(d)) return sign ? f80_neg(F80_INF) : F80_INF;
    if (d == 0.0) return sign ? f80_neg(F80_ZERO) : F80_ZERO;

    int exp;
    double mantissa = frexp(fabs(d), &exp);

    float80 f;
    f.signif = (uint64_t)(mantissa * 2.0 * 9223372036854775808.0);  // manual scale
    // significand should have bit 63 set for normal numbers (except 0)
    f.signif = (uint64_t)(mantissa * 18446744073709551616.0);  // 2^64

    // Actually, frexp returns [0.5, 1). x87 normal is [1, 2).
    // So if mantissa is 0.5, signif is 0x8000... and exp is correct.
    f.signif = (uint64_t)(mantissa * 2.0 * 0x8000000000000000ULL);
    f.signExp = sign | (uint16_t)(exp + 16383 - 1);
    return f;
}

double f80_to_double(float80 f) {
    if (f80_isnan(f)) return NAN;
    if (f80_isinf(f)) return (f.signExp & 0x8000) ? -INFINITY : INFINITY;
    if (f80_iszero(f)) return (f.signExp & 0x8000) ? -0.0 : 0.0;

    double d = (double)f.signif / 18446744073709551616.0;  // signif / 2^64
    d *= 2.0;                                              // Now [1, 2)
    int exp = (int)(f.signExp & 0x7FFF) - 16383;
    d = ldexp(d, exp);
    if (f.signExp & 0x8000) d = -d;
    return d;
}
#endif

int32_t f80_to_int32_checked(float80 f, bool truncate, bool* invalid) {
#ifdef X86EMU_USE_SOFTFLOAT
    uint_fast8_t saved_flags = capture_softfloat_flags_begin();
    int_fast32_t value =
        truncate ? extF80_to_i32_r_minMag(to_soft(f), true) : extF80_to_i32(to_soft(f), softfloat_roundingMode, true);
    uint_fast8_t op_flags = capture_softfloat_flags_end(saved_flags);

    if (invalid) *invalid = (op_flags & softfloat_flag_invalid) != 0;
    return (int32_t)value;
#else
    double d = f80_to_double(f);
    double rounded = round_double_for_int_store(d, truncate);

    bool is_invalid =
        !isfinite(d) || !isfinite(rounded) || (rounded < (double)INT32_MIN) || (rounded > (double)INT32_MAX);
    if (invalid) *invalid = is_invalid;
    return is_invalid ? INT32_MIN : (int32_t)rounded;
#endif
}

int64_t f80_to_int64_checked(float80 f, bool truncate, bool* invalid) {
#ifdef X86EMU_USE_SOFTFLOAT
    uint_fast8_t saved_flags = capture_softfloat_flags_begin();
    int_fast64_t value =
        truncate ? extF80_to_i64_r_minMag(to_soft(f), true) : extF80_to_i64(to_soft(f), softfloat_roundingMode, true);
    uint_fast8_t op_flags = capture_softfloat_flags_end(saved_flags);

    if (invalid) *invalid = (op_flags & softfloat_flag_invalid) != 0;
    return (int64_t)value;
#else
    double d = f80_to_double(f);
    double rounded = round_double_for_int_store(d, truncate);

    bool is_invalid =
        !isfinite(d) || !isfinite(rounded) || (rounded < (double)INT64_MIN) || (rounded > (double)INT64_MAX);
    if (invalid) *invalid = is_invalid;
    return is_invalid ? INT64_MIN : (int64_t)rounded;
#endif
}

int16_t f80_to_int16_checked(float80 f, bool truncate, bool* invalid) {
#ifdef X86EMU_USE_SOFTFLOAT
    bool wide_invalid = false;
    int32_t wide = f80_to_int32_checked(f, truncate, &wide_invalid);
    bool is_invalid = wide_invalid || (wide < INT16_MIN) || (wide > INT16_MAX);

    if (!wide_invalid && is_invalid) {
        softfloat_exceptionFlags |= softfloat_flag_invalid;
    }

    if (invalid) *invalid = is_invalid;
    return is_invalid ? INT16_MIN : (int16_t)wide;
#else
    double d = f80_to_double(f);
    double rounded = round_double_for_int_store(d, truncate);

    bool is_invalid =
        !isfinite(d) || !isfinite(rounded) || (rounded < (double)INT16_MIN) || (rounded > (double)INT16_MAX);
    if (invalid) *invalid = is_invalid;
    return is_invalid ? INT16_MIN : (int16_t)rounded;
#endif
}

bool f80_isnan(float80 f) { return (f.signExp & 0x7FFF) == 0x7FFF && (f.signif & 0x7FFFFFFFFFFFFFFFUL) != 0; }

bool f80_is_signaling_nan(float80 f) {
#ifdef X86EMU_USE_SOFTFLOAT
    return extF80_isSignalingNaN(to_soft(f));
#else
    return ((f.signExp & 0x7FFF) == 0x7FFF) && ((f.signif & UINT64_C(0x4000000000000000)) == 0) &&
           ((f.signif & UINT64_C(0x3FFFFFFFFFFFFFFF)) != 0);
#endif
}

bool f80_isinf(float80 f) { return (f.signExp & 0x7FFF) == 0x7FFF && (f.signif & 0x7FFFFFFFFFFFFFFFUL) == 0; }

bool f80_iszero(float80 f) { return (f.signExp & 0x7FFF) == 0 && f.signif == 0; }

bool f80_isdenormal(float80 f) { return (f.signExp & 0x7FFF) == 0 && f.signif != 0; }

bool f80_is_supported(float80 f) {
    uint16_t exp = f.signExp & 0x7FFF;
    if (exp == 0) return true;
    return (f.signif >> 63) == 1;
}

float80 f80_neg(float80 f) {
    f.signExp ^= 0x8000;
    return f;
}

float80 f80_abs(float80 f) {
    f.signExp &= 0x7FFF;
    return f;
}

#ifdef X86EMU_USE_SOFTFLOAT
float80 f80_sqrt(float80 f) { return from_soft(extF80_sqrt(to_soft(f))); }

float80 f80_add(float80 a, float80 b) { return from_soft(extF80_add(to_soft(a), to_soft(b))); }

float80 f80_sub(float80 a, float80 b) { return from_soft(extF80_sub(to_soft(a), to_soft(b))); }

float80 f80_mul(float80 a, float80 b) { return from_soft(extF80_mul(to_soft(a), to_soft(b))); }

float80 f80_div(float80 a, float80 b) { return from_soft(extF80_div(to_soft(a), to_soft(b))); }

float80 f80_rem(float80 a, float80 b) { return from_soft(extF80_rem(to_soft(a), to_soft(b))); }

float80 f80_mod(float80 a, float80 b) {
    // IEEE remainder uses the nearest-even quotient. A truncating remainder
    // differs by exactly one signed divisor when IEEE remainder changes the
    // dividend's sign. Correct in ext80, never through double or a rounded
    // quotient. This addition is exact and FPREM ignores precision control.
    float80 r = f80_rem(a, b);
    if (!f80_isnan(r) && !f80_iszero(r) && ((r.signExp ^ a.signExp) & 0x8000)) {
        uint_fast8_t precision = extF80_roundingPrecision;
        extF80_roundingPrecision = 80;
        b.signExp = (b.signExp & 0x7FFF) | (a.signExp & 0x8000);
        r = f80_add(r, b);
        extF80_roundingPrecision = precision;
    }
    return r;
}
#else
float80 f80_sqrt(float80 f) { return f80_from_double(sqrt(f80_to_double(f))); }
float80 f80_add(float80 a, float80 b) { return f80_from_double(f80_to_double(a) + f80_to_double(b)); }
float80 f80_sub(float80 a, float80 b) { return f80_from_double(f80_to_double(a) - f80_to_double(b)); }
float80 f80_mul(float80 a, float80 b) { return f80_from_double(f80_to_double(a) * f80_to_double(b)); }
float80 f80_div(float80 a, float80 b) { return f80_from_double(f80_to_double(a) / f80_to_double(b)); }
float80 f80_rem(float80 a, float80 b) { return f80_from_double(remainder(f80_to_double(a), f80_to_double(b))); }
float80 f80_mod(float80 a, float80 b) { return f80_from_double(fmod(f80_to_double(a), f80_to_double(b))); }
#endif

#ifdef X86EMU_USE_SOFTFLOAT
bool f80_lt(float80 a, float80 b) { return extF80_lt(to_soft(a), to_soft(b)); }

bool f80_eq(float80 a, float80 b) { return extF80_eq(to_soft(a), to_soft(b)); }
#else
bool f80_lt(float80 a, float80 b) { return f80_to_double(a) < f80_to_double(b); }
bool f80_eq(float80 a, float80 b) { return f80_to_double(a) == f80_to_double(b); }
#endif

bool f80_uncomparable(float80 a, float80 b) { return f80_isnan(a) || f80_isnan(b); }

float80 f80_round(float80 f) {
#ifdef X86EMU_USE_SOFTFLOAT
    return from_soft(extF80_roundToInt(to_soft(f), softfloat_roundingMode, true));
#else
    double d = f80_to_double(f);
    float80 out;
    switch (g_RoundingMode) {
        case round_to_nearest:
            out = f80_from_double(rint(d));
            break;
        case round_down:
            out = f80_from_double(floor(d));
            break;
        case round_up:
            out = f80_from_double(ceil(d));
            break;
        case round_chop:
            out = f80_from_double(trunc(d));
            break;
        default:
            out = f80_from_double(d);
            break;
    }
    return out;
#endif
}

float80 f80_scale(float80 x, int scale) {
    if (!f80_is_supported(x)) return f80_mul(F80_INF, F80_ZERO);
    if (f80_isnan(x) || f80_isinf(x) || f80_iszero(x)) return f80_mul(x, F80_ONE);
#ifdef X86EMU_USE_SOFTFLOAT
    // Scaling changes the exponent, not the precision of the significand. Use
    // SoftFloat's normal ext80 overflow/subnormal rounding instead of creating
    // an unrepresentable power-of-two intermediate or saturating too early.
    int32_t exp = x.signExp & 0x7FFF;
    uint64_t sig = x.signif;
    if (!exp) exp = 1;
    while (!(sig & UINT64_C(0x8000000000000000))) {
        sig <<= 1;
        --exp;
    }
    if (scale > 65536) scale = 65536;
    if (scale < -65536) scale = -65536;
    return from_soft(softfloat_roundPackToExtF80((x.signExp & 0x8000) != 0, exp + scale, sig, 0, 80));
#else
    return f80_from_double(ldexp(f80_to_double(x), scale));
#endif
}

void f80_xtract(float80 f, int* exp, float80* signif) {
    uint16_t bi_exp = f.signExp & 0x7FFF;
    *exp = (int)bi_exp - 16383;
    *signif = f;
    signif->signExp = (f.signExp & 0x8000) | 16383;
}

// Exceptional operands retain x87/SoftFloat invalid-operation and NaN semantics.
static bool trig_special(float80 x, float80* result) {
    if (!f80_is_supported(x) || f80_isinf(x)) {
        *result = f80_mul(F80_INF, F80_ZERO);
        return true;
    }
    if (f80_isnan(x)) {
        *result = f80_add(x, F80_ZERO);
        return true;
    }
    return false;
}

#ifdef X86EMU_USE_SOFTFLOAT
// Evaluate series in binary128 and round only the final result to binary80.
// The extra 49 significand bits avoid the old binary64 truncation. Constants
// are mathematical pi, not values copied from instruction-test expectations.
static const float128_t quad_pi = {{UINT64_C(0x8469898CC51701B8), UINT64_C(0x4000921FB54442D1)}};
static float128_t quad_neg(float128_t x) {
    x.v[1] ^= UINT64_C(0x8000000000000000);
    return x;
}
static float128_t quad_abs(float128_t x) {
    x.v[1] &= UINT64_C(0x7FFFFFFFFFFFFFFF);
    return x;
}
static float128_t quad_half(float128_t x) { return f128_div(x, i32_to_f128(2)); }

static void quad_sincos(float128_t x, float128_t* sine, float128_t* cosine) {
    x = f128_rem(x, f128_add(quad_pi, quad_pi));
    const float128_t half_pi = quad_half(quad_pi);
    bool flip_cos = false;
    if (f128_lt(half_pi, quad_abs(x))) {
        x = f128_sub((x.v[1] >> 63) ? quad_neg(quad_pi) : quad_pi, x);
        flip_cos = true;
    }
    float128_t minus_square = quad_neg(f128_mul(x, x));
    float128_t st = x, ct = i32_to_f128(1);
    *sine = st;
    *cosine = ct;
    // |x| <= pi/2; 40 terms put truncation error below binary128 precision.
    for (int k = 1; k <= 40; ++k) {
        st = f128_div(f128_mul(st, minus_square), i32_to_f128((2 * k) * (2 * k + 1)));
        ct = f128_div(f128_mul(ct, minus_square), i32_to_f128((2 * k - 1) * (2 * k)));
        *sine = f128_add(*sine, st);
        *cosine = f128_add(*cosine, ct);
    }
    if (flip_cos) *cosine = quad_neg(*cosine);
}

static float128_t quad_atan_positive(float128_t x) {
    const float128_t one = i32_to_f128(1);
    bool reciprocal = f128_lt(one, x);
    if (reciprocal) x = f128_div(one, x);
    // Two half-angle reductions give |x| <= tan(pi/16).
    for (int k = 0; k < 2; ++k) x = f128_div(x, f128_add(one, f128_sqrt(f128_add(one, f128_mul(x, x)))));
    float128_t term = x, sum = x, square = quad_neg(f128_mul(x, x));
    for (int k = 1; k <= 40; ++k) {
        term = f128_mul(term, square);
        sum = f128_add(sum, f128_div(term, i32_to_f128(2 * k + 1)));
    }
    sum = f128_mul(sum, i32_to_f128(4));
    return reciprocal ? f128_sub(quad_half(quad_pi), sum) : sum;
}
#endif

float80 f80_sin(float80 x) {
    float80 result;
    if (trig_special(x, &result)) return result;
#ifdef X86EMU_USE_SOFTFLOAT
    if (f80_iszero(x)) return x;
    float128_t s, c;
    quad_sincos(extF80_to_f128(to_soft(x)), &s, &c);
    return from_soft(f128_to_extF80(s));
#else
    return f80_from_double(sin(f80_to_double(x)));
#endif
}

float80 f80_cos(float80 x) {
    float80 result;
    if (trig_special(x, &result)) return result;
#ifdef X86EMU_USE_SOFTFLOAT
    float128_t s, c;
    quad_sincos(extF80_to_f128(to_soft(x)), &s, &c);
    return from_soft(f128_to_extF80(c));
#else
    return f80_from_double(cos(f80_to_double(x)));
#endif
}

float80 f80_tan(float80 x) {
    float80 result;
    if (trig_special(x, &result)) return result;
#ifdef X86EMU_USE_SOFTFLOAT
    if (f80_iszero(x)) return x;
    float128_t s, c;
    quad_sincos(extF80_to_f128(to_soft(x)), &s, &c);
    return from_soft(f128_to_extF80(f128_div(s, c)));
#else
    return f80_from_double(tan(f80_to_double(x)));
#endif
}

float80 f80_atan2(float80 y, float80 x) {
#ifdef X86EMU_USE_SOFTFLOAT
    if (f80_isnan(x) || f80_isnan(y) || !f80_is_supported(x) || !f80_is_supported(y)) return f80_add(x, y);
    bool negative_y = (y.signExp & 0x8000) != 0;
    bool negative_x = (x.signExp & 0x8000) != 0;
    float128_t angle;
    if (f80_iszero(y)) {
        if (!negative_x) return y;
        angle = quad_pi;
    } else if (f80_iszero(x)) {
        angle = quad_half(quad_pi);
    } else {
        float128_t ratio;
        if (f80_isinf(x) && f80_isinf(y))
            ratio = i32_to_f128(1);
        else
            ratio = f128_div(extF80_to_f128(to_soft(f80_abs(y))), extF80_to_f128(to_soft(f80_abs(x))));
        angle = quad_atan_positive(ratio);
        if (negative_x) angle = f128_sub(quad_pi, angle);
    }
    return from_soft(f128_to_extF80(negative_y ? quad_neg(angle) : angle));
#else
    return f80_from_double(atan2(f80_to_double(y), f80_to_double(x)));
#endif
}

float80 f80_log2(float80 x) { return f80_from_double(log2(f80_to_double(x))); }

void f80_sync_to_soft(uint16_t cw, uint16_t sw) {
    uint16_t rc = (cw >> 10) & 3;
    f80_set_rounding_mode((enum f80_rounding_mode)rc);
#ifdef X86EMU_USE_SOFTFLOAT
    // This setting is not architectural state; never inherit it from a caller.
    softfloat_detectTininess = softfloat_tininess_afterRounding;
    uint16_t pc = (cw >> 8) & 3;
    switch (pc) {
        case 0:
            extF80_roundingPrecision = 32;
            break;
        case 2:
            extF80_roundingPrecision = 64;
            break;
        case 3:
            extF80_roundingPrecision = 80;
            break;
        default:
            extF80_roundingPrecision = 80;
            break;
    }
    softfloat_exceptionFlags = 0;
    if (sw & (1 << 0)) softfloat_exceptionFlags |= 16;
    if (sw & (1 << 2)) softfloat_exceptionFlags |= 8;
    if (sw & (1 << 3)) softfloat_exceptionFlags |= 4;
    if (sw & (1 << 4)) softfloat_exceptionFlags |= 2;
    if (sw & (1 << 5)) softfloat_exceptionFlags |= 1;
#endif
}

void f80_sync_from_soft(uint16_t* cw, uint16_t* sw) {
#ifdef X86EMU_USE_SOFTFLOAT
    // Map softfloat_exceptionFlags back to sw (IE:0, ZE:2, OE:3, UE:4, PE:5)
    if (softfloat_exceptionFlags & 16) *sw |= (1 << 0);
    if (softfloat_exceptionFlags & 8) *sw |= (1 << 2);
    if (softfloat_exceptionFlags & 4) *sw |= (1 << 3);
    if (softfloat_exceptionFlags & 2) *sw |= (1 << 4);
    if (softfloat_exceptionFlags & 1) *sw |= (1 << 5);
#else
    // For double path, we don't easily have sticky flags from <math.h>
    // without using <fenv.h>.
#endif
}
