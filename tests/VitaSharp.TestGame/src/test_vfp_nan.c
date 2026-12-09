/*
 * VFP NaN results, sign included (part of the threads area, next to its VFP short-vector jobs). The ARM ARM negates
 * before it adds: VMLS = d + -(n*m), VNMLS = -d + n*m, VNMLA = -d + -(n*m), VNMUL = -(n*m), and FPNeg flips the sign
 * of a NaN too; the first signalling NaN, else the first quiet NaN, is the result. The emulator's handler once wrote
 * "-d + n*m", which its .NET JIT turned into "n*m - d": vnmls.f32 s31, s29, s27 with d = 0xFFC450B4 (a negative
 * NaN) gave 0xFFC450B4 instead of 0x7FC450B4. Each instruction runs in IEEE mode (FPSCR DN = FZ = 0; the Vita
 * runtime's DN would make every NaN the default one) many times in a row, so the emulator runs it in every CPU
 * backend it moves a hot block to, and every result is checked.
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

typedef unsigned int (*VfpNaNOp)(unsigned int, unsigned int, unsigned int, unsigned int);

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

void test_vfp_nan_run(void)
{
    check_fpscr_mask();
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
    /* FPAdd/FPSub: a NaN the sum generates (inf + -inf, inf - inf; no NaN operand) is the default NaN 0x7FC00000,
     * also in the sum of a multiply-accumulate; x86 generates 0xFFC00000 */
    check_nan("vfp_vadd_generated_nan", vfp_vadd, ONE, INFINITY_BITS, NEG_INFINITY, 0, DEFAULT_NAN);
    check_nan("vfp_vsub_generated_nan", vfp_vsub, ONE, INFINITY_BITS, INFINITY_BITS, 0, DEFAULT_NAN);
    check_nan("vfp_vmla_sum_generated_nan", vfp_vmla, INFINITY_BITS, NEG_INFINITY, ONE, 0, DEFAULT_NAN);
    /* the neighbour that must not change: inf - -inf is inf */
    check_nan("vfp_vsub_infinity", vfp_vsub, ONE, INFINITY_BITS, NEG_INFINITY, 0, INFINITY_BITS);
}
