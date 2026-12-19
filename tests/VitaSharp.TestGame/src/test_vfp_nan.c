/*
 * VFP NaN results, sign included (part of the threads area, next to its VFP short-vector jobs). The ARM ARM negates
 * before it adds: VMLS = d + -(n*m), VNMLS = -d + n*m, VNMLA = -d + -(n*m), VNMUL = -(n*m), and FPNeg flips the sign
 * of a NaN too; the first signalling NaN, else the first quiet NaN, is the result. The emulator's handler once wrote
 * "-d + n*m", which its .NET JIT turned into "n*m - d": vnmls.f32 s31, s29, s27 with d = 0xFFC450B4 (a negative
 * NaN) gave 0xFFC450B4 instead of 0x7FC450B4. Each instruction runs in IEEE mode (FPSCR DN = FZ = 0; the Vita
 * runtime's DN would make every NaN the default one) many times in a row, so the emulator runs it in every CPU
 * backend it moves a hot block to, and every result is checked.
 * Next to them, the FPSCR rounding mode (RMode, bits 23:22): the same macro sets it, and VADD, VMUL, VDIV and VSQRT
 * round toward +infinity, -infinity or zero as it says (the handlers once rounded to nearest whatever the mode).
 */
#include <stdio.h>

#include "app.h"

#define AREA "threads"
#define NAN_LOOPS 60000
#define ONE 0x3F800000u
#define QUIET_A 0x7FC450B4u
#define NEG_QUIET_A 0xFFC450B4u
#define QUIET_B 0x7FC11111u
#define NEG_QUIET_B 0xFFC11111u
#define DEFAULT_NAN 0x7FC00000u
#define NEG_DEFAULT_NAN 0xFFC00000u
#define NEG_INFINITY 0xFF800000u
#define INFINITY_BITS 0x7F800000u
#define MINUS_ONE 0xBF800000u
#define MINUS_ZERO 0x80000000u

/* One VFP instruction on s31 (d), s29 (n) and s27 (m) with the FPSCR's DN, FZ, rounding and vector bits cleared,
 * then set to the given DN/FZ bits; returns the bits of s31. */
#define VFP_NAN_OP(name, instruction)                                                                                  \
    static unsigned int name(unsigned int accumulator, unsigned int first, unsigned int second, unsigned int mode)     \
    {                                                                                                                  \
        unsigned int result;                                                                                           \
        __asm__ volatile("vmrs r1, fpscr\n\t"                                                                          \
                         "bic r2, r1, #0x03C00000\n\t"                                                                 \
                         "bic r2, r2, #0x00370000\n\t"                                                                 \
                         "orr r2, r2, %[mode]\n\t"                                                                     \
                         "vmsr fpscr, r2\n\t"                                                                          \
                         "vmov s31, %[acc]\n\t"                                                                        \
                         "vmov s29, %[n]\n\t"                                                                          \
                         "vmov s27, %[m]\n\t" instruction "\n\t"                                                       \
                         "vmov %[result], s31\n\t"                                                                     \
                         "vmsr fpscr, r1\n\t"                                                                          \
                         : [result] "=r"(result)                                                                       \
                         : [acc] "r"(accumulator), [n] "r"(first), [m] "r"(second), [mode] "r"(mode)                   \
                         : "r1", "r2", "s27", "s29", "s31", "memory");                                                 \
        return result;                                                                                                 \
    }

VFP_NAN_OP(vfp_vnmls, "vnmls.f32 s31, s29, s27") /* EE5EFAAD in both ARM and Thumb-2 */
VFP_NAN_OP(vfp_vnmla, "vnmla.f32 s31, s29, s27")
VFP_NAN_OP(vfp_vmls, "vmls.f32 s31, s29, s27")
VFP_NAN_OP(vfp_vmla, "vmla.f32 s31, s29, s27")
VFP_NAN_OP(vfp_vnmul, "vnmul.f32 s31, s29, s27")
VFP_NAN_OP(vfp_vmul, "vmul.f32 s31, s29, s27")
VFP_NAN_OP(vfp_vneg, "vneg.f32 s31, s29")
VFP_NAN_OP(vfp_vadd, "vadd.f32 s31, s29, s27")
VFP_NAN_OP(vfp_vsub, "vsub.f32 s31, s29, s27")
VFP_NAN_OP(vfp_vdiv, "vdiv.f32 s31, s29, s27")
VFP_NAN_OP(vfp_vsqrt, "vsqrt.f32 s31, s29")

typedef unsigned int (*VfpNaNOp)(unsigned int, unsigned int, unsigned int, unsigned int);

/* Operands and FPSCR.RMode values (bits 23:22) of the rounding-mode checks */
#define THREE 0x40400000u
#define TWO 0x40000000u
#define TWO_TO_MINUS_24 0x33800000u
#define ONE_PLUS_ULP 0x3F800001u
#define ROUND_UP 0x00400000u
#define ROUND_DOWN 0x00800000u
#define ROUND_ZERO 0x00C00000u

/* Runs the instruction NAN_LOOPS times; OK when every result has the expected bits. */
static void check_nan(const char *check, VfpNaNOp operation, unsigned int accumulator, unsigned int first,
                      unsigned int second, unsigned int mode, unsigned int expected)
{
    int wrong = 0;
    unsigned int firstWrong = 0;
    for (int i = 0; i < NAN_LOOPS; i++)
    {
        unsigned int result = operation(accumulator, first, second, mode);
        if (result != expected)
        {
            if (wrong == 0)
            {
                firstWrong = result;
            }

            wrong++;
        }
    }

    if (wrong == 0)
    {
        result_check(AREA, check, true, "0x%08X x%d", expected, NAN_LOOPS);
    }
    else
    {
        result_check(AREA, check, false, "0x%08X (%d of %d wrong), expected 0x%08X", firstWrong, wrong, NAN_LOOPS,
                     expected);
    }
}

/* The FPSCR after VMSR of the given value, restored to the mode it had. The Cortex-A9's VFPv3 has no trapped exceptions:
 * the enable bits IDE 15, IXE 12, UFE 11, OFE 10, DZE 9, IOE 8 and the reserved bits 19, 14:13, 6:5 read as zero. */
static unsigned int fpscr_after_write(unsigned int written)
{
    unsigned int saved;
    unsigned int readBack;
    __asm__ volatile("vmrs %[saved], fpscr\n\t"
                     "vmsr fpscr, %[written]\n\t"
                     "vmrs %[readBack], fpscr\n\t"
                     "vmsr fpscr, %[saved]\n\t"
                     : [saved] "=&r"(saved), [readBack] "=&r"(readBack)
                     : [written] "r"(written)
                     : "cc", "memory");
    return readBack;
}

static void check_fpscr_mask(void)
{
    unsigned int everyBit = fpscr_after_write(0xFFFFFFFFu);
    result_check(AREA, "vfp_vmsr_keeps_only_implemented_bits", everyBit == 0xFFF7009Fu, "0x%08X, expected 0xFFF7009F",
                 everyBit);
    /* the neighbours that must not change: the Vita runtime's mode and a short-vector mode read back as written */
    unsigned int runtimeMode = fpscr_after_write(0x03000000u);
    unsigned int vectorMode = fpscr_after_write(0x03370000u);
    result_check(AREA, "vfp_vmsr_mode_bits_unchanged", runtimeMode == 0x03000000u && vectorMode == 0x03370000u,
                 "0x%08X 0x%08X", runtimeMode, vectorMode);
}

/* VMSR that keeps the FPSCR mode (DN, FZ, RMode, LEN, STRIDE) and only changes the cumulative flags is a plain store in
 * native code; a write that changes the mode still goes through the handler. Run hot (VMSR_LOOPS times) so every CPU
 * backend runs it: after a same-mode write the flags read back as written and the next VFP op runs in that mode (FZ:
 * a denormal sum is 0; round toward zero: VCVTR of 2.5 is 2), and a write back to the saved mode restores it. */
#define VMSR_LOOPS 60000

static void check_vmsr_same_mode(void)
{
    int wrong = 0;
    unsigned int firstFlags = 0;
    unsigned int firstSum = 0;
    int firstConverted = 0;
    for (int i = 0; i < VMSR_LOOPS; i++)
    {
        unsigned int saved;
        unsigned int flags;
        unsigned int sum;
        int converted;
        unsigned int denormal = 1u;
        float twoAndAHalf = 2.5f;
        __asm__ volatile("vmrs %[saved], fpscr\n\t"
                         "vmsr fpscr, %[vita]\n\t"
                         "vmsr fpscr, %[vitaFlags]\n\t"
                         "vmov s0, %[denormal]\n\t"
                         "vadd.f32 s1, s0, s0\n\t"
                         "vmov %[sum], s1\n\t"
                         "vmrs %[flags], fpscr\n\t"
                         "vmsr fpscr, %[zero]\n\t"
                         "vmsr fpscr, %[zeroFlags]\n\t"
                         "vmov s2, %[half]\n\t"
                         "vcvtr.s32.f32 s3, s2\n\t"
                         "vmov %[converted], s3\n\t"
                         "vmsr fpscr, %[saved]\n\t"
                         : [saved] "=&r"(saved), [flags] "=&r"(flags), [sum] "=&r"(sum), [converted] "=&r"(converted)
                         : [vita] "r"(0x03000000u), [vitaFlags] "r"(0x0300009Fu), [denormal] "r"(denormal),
                           [zero] "r"(0x03C00000u), [zeroFlags] "r"(0x03C00010u), [half] "t"(twoAndAHalf)
                         : "s0", "s1", "s2", "s3", "cc", "memory");
        if (flags != 0x0300009Fu || sum != 0u || converted != 2)
        {
            if (wrong == 0)
            {
                firstFlags = flags;
                firstSum = sum;
                firstConverted = converted;
            }
            wrong++;
        }
    }
    result_check(AREA, "vfp_vmsr_same_mode_store", wrong == 0, "FPSCR 0x%08X sum 0x%08X vcvtr %d (%d of %d wrong)", firstFlags,
                 firstSum, firstConverted, wrong, VMSR_LOOPS);
}

/* NEON encodings next to the reserved ones (64-bit sizes, polynomial sizes, "to all lanes" with size 3), which the
 * emulator's decoder refuses as the Cortex-A9 does: these are valid and must keep running, hot, in every CPU backend.
 * Each reserved neighbour ends the process (undefined instruction: the kernel gives it to no user handler), so the
 * suite runs those (CpuUndefA9Tests), not the test game. */
#define NEON_LOOPS 60000

static void check_neon_valid_sizes(void)
{
    static const unsigned int source[4] __attribute__((aligned(16))) = {0x11111111u, 0x22222222u, 0x33333333u, 0x44444444u};
    static const unsigned int expected[8] = {
        0xFFFFFFFFu, 0xFFFFFFFFu, /* vqadd.u64: -1 + 1 saturates (64-bit elements are valid there) */
        0x00550055u, 0x00550055u, /* vmull.p8 of 0x0F by 0x0F, low half: 0x0055 per lane */
        0x11111111u, 0x11111111u, /* vld4.32 to all lanes, aligned to 128 bits: the size field is 3 */
        0x11111111u, 0x33333333u, /* vuzp.32 of Q registers (of D registers it is reserved) */
    };
    int wrong = 0;
    unsigned int firstWrong = 0;
    for (int i = 0; i < NEON_LOOPS; i++)
    {
        unsigned int result[8] __attribute__((aligned(16)));
        __asm__ volatile("vmov.i8 d0, #0xFF\n\t"
                         "vmov.i64 d1, #0\n\t"
                         "vsub.i64 d1, d1, d0\n\t"
                         "vqadd.u64 d2, d0, d1\n\t"
                         "vmov.i8 d3, #0x0F\n\t"
                         "vmull.p8 q8, d3, d3\n\t"
                         "vld4.32 {d20[], d21[], d22[], d23[]}, [%[source]:128]\n\t"
                         "vld1.32 {d24, d25}, [%[source]:128]\n\t"
                         "vmov q13, q12\n\t"
                         "vuzp.32 q12, q13\n\t"
                         "vmov d3, d16\n\t"
                         "vmov d4, d20\n\t"
                         "vmov d5, d24\n\t"
                         "vst1.32 {d2, d3, d4, d5}, [%[result]]\n\t"
                         :
                         : [source] "r"(source), [result] "r"(result)
                         : "d0", "d1", "d2", "d3", "d4", "d5", "d16", "d17", "d20", "d21", "d22", "d23", "d24", "d25",
                           "d26", "d27", "memory");
        for (int word = 0; word < 8; word++)
        {
            if (result[word] != expected[word])
            {
                if (wrong == 0)
                {
                    firstWrong = result[word];
                }
                wrong++;
            }
        }
    }
    result_check(AREA, "neon_valid_sizes_next_to_reserved", wrong == 0, "first wrong word 0x%08X (%d of %d wrong)", firstWrong,
                 wrong, NEON_LOOPS * 8);
}

/* The same for the integer and VFP encodings: valid instructions next to the reserved ones (opcodes, sizes and fields the
 * ARM ARM leaves undefined), the same ones in ARM and in Thumb code. */
#define CORE_LOOPS 60000
#define CORE_RESULTS 15

static const unsigned int coreExpected[CORE_RESULTS] = {
    0xFFE3005Eu, /* mls: c - a * b */
    0x001D0009u, /* umaal, low word: a * b + 1 + 2 */
    0x00000023u, /* umaal, high word */
    0x00000040u, /* smmls: (c * 2^32 - a * b) >> 32 */
    0x00050003u, /* pkhbt */
    0x00070005u, /* pkhtb, asr #16 */
    0x00000066u, /* uxtab */
    0x00020001u, /* ssub16 */
    0x0000000Du, /* clz */
    0x11111111u, /* ldr with post-index (P = 0, W = 1) */
    0x11111111u, /* ldr with a negative offset (P = 1, W = 0) */
    0x0000002Eu, /* smlald, low word */
    0x3F800000u, /* vcvt.f32.u32 and vdiv.f32: 100 / 100 */
    0x64646464u, /* vdup.8 of 100 */
    0x22222222u, /* vmov.32 to d0[1], vpush, vpop */
};

#define CORE_VALID_BODY(result, source)                                                                                \
    unsigned int first, second;                                                                                        \
    __asm__ volatile("mls %[x], %[a], %[b], %[c]\n\tstr %[x], [%[r], #0]\n\t"                                           \
                     "mov %[x], #1\n\tmov %[y], #2\n\tumaal %[x], %[y], %[a], %[b]\n\t"                                   \
                     "str %[x], [%[r], #4]\n\tstr %[y], [%[r], #8]\n\t"                                                 \
                     "smmls %[x], %[a], %[b], %[c]\n\tstr %[x], [%[r], #12]\n\t"                                        \
                     "pkhbt %[x], %[a], %[b]\n\tstr %[x], [%[r], #16]\n\t"                                             \
                     "pkhtb %[x], %[a], %[b], asr #16\n\tstr %[x], [%[r], #20]\n\t"                                    \
                     "uxtab %[x], %[c], %[b]\n\tstr %[x], [%[r], #24]\n\t"                                             \
                     "ssub16 %[x], %[a], %[b]\n\tstr %[x], [%[r], #28]\n\t"                                            \
                     "clz %[x], %[a]\n\tstr %[x], [%[r], #32]\n\t"                                                     \
                     "mov %[y], %[s]\n\tldr %[x], [%[y]], #4\n\tstr %[x], [%[r], #36]\n\t"                             \
                     "ldr %[x], [%[y], #-4]\n\tstr %[x], [%[r], #40]\n\t"                                              \
                     "mov %[x], #5\n\tmov %[y], #0\n\tsmlald %[x], %[y], %[a], %[b]\n\tstr %[x], [%[r], #44]\n\t"     \
                     "vmov s0, %[c]\n\tvcvt.f32.u32 s0, s0\n\tvdiv.f32 s0, s0, s0\n\tvstr s0, [%[r], #48]\n\t"       \
                     "vdup.8 d1, %[c]\n\tvstr s2, [%[r], #52]\n\t"                                                    \
                     "ldr %[x], [%[s], #4]\n\tvmov.32 d0[1], %[x]\n\tvpush {d0}\n\tvmov.i32 d0, #0\n\tvpop {d0}\n\t"    \
                     "vstr s1, [%[r], #56]\n\t"                                                                       \
                     : [x] "=&r"(first), [y] "=&r"(second)                                                             \
                     : [a] "r"(0x00070003u), [b] "r"(0x00050002u), [c] "r"(100u), [s] "r"(source), [r] "r"(result)     \
                     : "d0", "d1", "cc", "memory")

static void __attribute__((noinline, target("arm"))) core_valid_arm(unsigned int *result, const unsigned int *source)
{
    CORE_VALID_BODY(result, source);
}

static void __attribute__((noinline, target("thumb"))) core_valid_thumb(unsigned int *result, const unsigned int *source)
{
    CORE_VALID_BODY(result, source);
}

static void check_core_valid_encodings(void)
{
    static const unsigned int source[2] = {0x11111111u, 0x22222222u};
    int wrong = 0;
    int firstWord = -1;
    unsigned int firstWrong = 0;
    for (int i = 0; i < CORE_LOOPS; i++)
    {
        unsigned int result[2][CORE_RESULTS];
        core_valid_arm(result[0], source);
        core_valid_thumb(result[1], source);
        for (int word = 0; word < 2 * CORE_RESULTS; word++)
        {
            unsigned int value = result[word / CORE_RESULTS][word % CORE_RESULTS];
            if (value != coreExpected[word % CORE_RESULTS])
            {
                if (wrong == 0)
                {
                    firstWord = word;
                    firstWrong = value;
                }
                wrong++;
            }
        }
    }
    result_check(AREA, "core_valid_encodings_next_to_reserved", wrong == 0, "first wrong: word %d (ARM 0-%d, then Thumb) = 0x%08X, %d wrong",
                 firstWord, CORE_RESULTS - 1, firstWrong, wrong);
}

void test_vfp_nan_run(void)
{
    check_neon_valid_sizes();
    check_core_valid_encodings();
    check_fpscr_mask();
    check_vmsr_same_mode();
    /* the reference test's case: vnmls s31, s29, s27, d a negative quiet NaN, IEEE mode */
    check_nan("vfp_vnmls_nan_sign", vfp_vnmls, NEG_QUIET_A, ONE, ONE, 0, QUIET_A);
    check_nan("vfp_vnmla_nan_sign", vfp_vnmla, NEG_QUIET_A, ONE, ONE, 0, QUIET_A);
    check_nan("vfp_vmls_product_nan_sign", vfp_vmls, ONE, QUIET_B, ONE, 0, NEG_QUIET_B);
    /* neighbours that must not change: the accumulator's NaN first in VMLA, VNMUL and VNEG flip the sign, DN mode */
    check_nan("vfp_vmla_nan_order", vfp_vmla, QUIET_A, QUIET_B, ONE, 0, QUIET_A);
    check_nan("vfp_vnmul_nan_sign", vfp_vnmul, ONE, QUIET_B, ONE, 0, NEG_QUIET_B);
    check_nan("vfp_vneg_nan_sign", vfp_vneg, ONE, QUIET_A, ONE, 0, NEG_QUIET_A);
    check_nan("vfp_vnmls_default_nan", vfp_vnmls, NEG_QUIET_A, ONE, ONE, 0x03000000, DEFAULT_NAN);
    /* a NaN the product generates (-inf * 0, no NaN operand) is the default NaN 0x7FC00000 (FPMul's FPDefaultNaN),
     * negated by VMLS/VNMLA; x86 generates 0xFFC00000 */
    check_nan("vfp_vmla_generated_nan", vfp_vmla, ONE, NEG_INFINITY, 0, 0, DEFAULT_NAN);
    check_nan("vfp_vmls_generated_nan", vfp_vmls, ONE, NEG_INFINITY, 0, 0, NEG_DEFAULT_NAN);
    check_nan("vfp_vnmls_generated_nan", vfp_vnmls, ONE, NEG_INFINITY, 0, 0, DEFAULT_NAN);
    check_nan("vfp_vnmla_generated_nan", vfp_vnmla, ONE, NEG_INFINITY, 0, 0, NEG_DEFAULT_NAN);
    /* VMUL is FPMul: the default NaN; VNMUL is FPNeg(FPMul): the negated default NaN */
    check_nan("vfp_vmul_generated_nan", vfp_vmul, ONE, NEG_INFINITY, 0, 0, DEFAULT_NAN);
    check_nan("vfp_vnmul_generated_nan", vfp_vnmul, ONE, NEG_INFINITY, 0, 0, NEG_DEFAULT_NAN);
    /* FPSCR.RMode: the exact result rounded toward +infinity, -infinity or zero (FPRound), next to the same operations
     * to nearest, which must not change */
    check_nan("vfp_round_mode_vdiv_nearest", vfp_vdiv, 0, ONE, THREE, 0, 0x3EAAAAABu);
    check_nan("vfp_round_mode_vdiv_down", vfp_vdiv, 0, ONE, THREE, ROUND_DOWN, 0x3EAAAAAAu);
    check_nan("vfp_round_mode_vdiv_zero", vfp_vdiv, 0, ONE, THREE, ROUND_ZERO, 0x3EAAAAAAu);
    check_nan("vfp_round_mode_vadd_nearest", vfp_vadd, 0, ONE, TWO_TO_MINUS_24, 0, ONE);
    check_nan("vfp_round_mode_vadd_up", vfp_vadd, 0, ONE, TWO_TO_MINUS_24, ROUND_UP, 0x3F800001u);
    check_nan("vfp_round_mode_vmul_up", vfp_vmul, 0, ONE_PLUS_ULP, ONE_PLUS_ULP, ROUND_UP, 0x3F800003u);
    check_nan("vfp_round_mode_vsqrt_up", vfp_vsqrt, 0, TWO, 0, ROUND_UP, 0x3FB504F4u);
    /* an exact zero difference is -0 toward -infinity, +0 in the other modes */
    check_nan("vfp_round_mode_vsub_down_zero", vfp_vsub, 0, ONE, ONE, ROUND_DOWN, 0x80000000u);
    check_nan("vfp_round_mode_vsub_nearest_zero", vfp_vsub, 0, ONE, ONE, 0, 0);
    /* FPAdd/FPSub: a NaN the sum generates (inf + -inf, inf - inf; no NaN operand) is the default NaN 0x7FC00000,
     * also in the sum of a multiply-accumulate; x86 generates 0xFFC00000 */
    check_nan("vfp_vadd_generated_nan", vfp_vadd, ONE, INFINITY_BITS, NEG_INFINITY, 0, DEFAULT_NAN);
    check_nan("vfp_vsub_generated_nan", vfp_vsub, ONE, INFINITY_BITS, INFINITY_BITS, 0, DEFAULT_NAN);
    check_nan("vfp_vmla_sum_generated_nan", vfp_vmla, INFINITY_BITS, NEG_INFINITY, ONE, 0, DEFAULT_NAN);
    /* the neighbour that must not change: inf - -inf is inf */
    check_nan("vfp_vsub_infinity", vfp_vsub, ONE, INFINITY_BITS, NEG_INFINITY, 0, INFINITY_BITS);
    /* FPDiv/FPSqrt: a NaN the division or the square root generates (0 / 0, inf / inf, the square root of a number
     * below -0; no NaN operand) is the default NaN 0x7FC00000; x86 generates 0xFFC00000 */
    check_nan("vfp_vdiv_default_nan", vfp_vdiv, ONE, 0, 0, 0, DEFAULT_NAN);
    check_nan("vfp_vdiv_inf_default_nan", vfp_vdiv, ONE, NEG_INFINITY, INFINITY_BITS, 0, DEFAULT_NAN);
    check_nan("vfp_vsqrt_default_nan", vfp_vsqrt, ONE, MINUS_ONE, 0, 0, DEFAULT_NAN);
    check_nan("vfp_vsqrt_inf_default_nan", vfp_vsqrt, ONE, NEG_INFINITY, 0, 0, DEFAULT_NAN);
    /* neighbours that must not change: -1 / 0 is -inf, sqrt(-0) is -0, sqrt(4) is 2, a NaN operand of VDIV kept */
    check_nan("vfp_vdiv_by_zero", vfp_vdiv, ONE, MINUS_ONE, 0, 0, NEG_INFINITY);
    check_nan("vfp_vsqrt_minus_zero", vfp_vsqrt, ONE, MINUS_ZERO, 0, 0, MINUS_ZERO);
    check_nan("vfp_vsqrt_four", vfp_vsqrt, ONE, 0x40800000u, 0, 0, 0x40000000u);
    check_nan("vfp_vdiv_nan_operand", vfp_vdiv, ONE, NEG_QUIET_B, 0, 0, NEG_QUIET_B);
}
