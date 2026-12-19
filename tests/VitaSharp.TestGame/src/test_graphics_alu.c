/*
 * Fragment arithmetic without textures or uniforms, part of the gfx area.
 *
 * The first programs are one half-float vector instruction over the iterated colour (F16x4 in pa0..pa1, white), which is
 * the whole work of many untextured draws. VitaSharp can write such a shader as SPIR-V itself
 * (VITASHARP_SHADER_SPIRV_DIRECT=1) instead of compiling its GLSL: the pixels are the same both ways.
 *   alu_multiply   pa0 = pa0 * (0, 1, 0, 1): green
 *   alu_min        pa0 = min(pa0, (1, 0, 1, 1)): magenta
 * The others have the control flow of a longer program:
 *   flow_loop          white with red and blue halved in a loop left by a test after three rounds
 *   flow_discard       a fragment whose test fails (1 == 0) is discarded: the green under it stays
 *   flow_discard_kept  the same program with the opposite test (1 != 0) draws its white
 * The last ones have the integer instructions and the writes that only some programs use. The colour is the four bytes of
 * the 32-bit result:
 *   alu_bitwise        XOR with a rotated and inverted word, arithmetic shift, rotate by more than 32, OR and AND
 *   alu_integer_mad    signed 16 x 16 + 32 bits past the 32 bits
 *   alu_mask           1.0 where 1 < (2, 1, 4, 2), 0.0 in the others: magenta
 *   alu_select         the second word because the first is negative
 *   alu_depth          a depth of 0.25 written by the program: the later draw at 0.75 fails its depth test
 *   alu_index_word     the third of three words, picked with an index register of 2 by a 32-bit operand
 *   alu_index_pair     the third of three register pairs, picked with the same index by a 64-bit operand
 *   alu_overwritten_source  r0..r1 = max(r0..r1.yzxw, -35456), one instruction that writes the registers it reads, with a
 *                      negative constant: yellow (white when the first component is read after it was written, or when the
 *                      constant loses its sign)
 *
 * The programs are the precompiled vita2d color_f with its code replaced, as in test_graphics_c10.c.
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define ALU_SIZE 16
#define ALU_PROGRAM_MAX 512
#define GXP_PARAM_TYPE_F16 1u
#define COLOUR_TYPE_F16 0x20000000u
#define TEMPLATE_CODE_OFFSET 0xC0u
#define TEMPLATE_CODE_COUNT 2u

extern const SceGxmProgram gxp_color_f;

typedef struct AluProgram
{
    uint8_t bytes[ALU_PROGRAM_MAX] __attribute__((aligned(16)));
    SceGxmFragmentProgram *fragment;
} AluProgram;

static AluProgram g_multiplyProgram;
static AluProgram g_minProgram;
static AluProgram g_loopProgram;
static AluProgram g_discardProgram;
static AluProgram g_keptProgram;
static AluProgram g_bitwiseProgram;
static AluProgram g_integerMadProgram;
static AluProgram g_maskProgram;
static AluProgram g_selectProgram;
static AluProgram g_depthProgram;
static AluProgram g_behindProgram;
static AluProgram g_indexWordProgram;
static AluProgram g_indexPairProgram;
static AluProgram g_overwrittenProgram;

static uint32_t read32(const uint8_t *bytes, uint32_t offset)
{
    return (uint32_t)bytes[offset] | ((uint32_t)bytes[offset + 1] << 8) | ((uint32_t)bytes[offset + 2] << 16) |
           ((uint32_t)bytes[offset + 3] << 24);
}

static void write32(uint8_t *bytes, uint32_t offset, uint32_t value)
{
    bytes[offset] = (uint8_t)value;
    bytes[offset + 1] = (uint8_t)(value >> 8);
    bytes[offset + 2] = (uint8_t)(value >> 16);
    bytes[offset + 3] = (uint8_t)(value >> 24);
}

/* color_f with the colour varying of type "colourType" over "registers" registers, the output type and new code
 * after the phase instruction. */
static bool build_program(AluProgram *program, uint32_t colourType, uint32_t registers, uint8_t outputType,
                          const uint64_t *code, int codeCount)
{
    const uint8_t *templateBytes = (const uint8_t *)&gxp_color_f;
    uint32_t templateSize = read32(templateBytes, 0x08);
    uint32_t count = (uint32_t)codeCount + 1;
    uint32_t delta = (count - TEMPLATE_CODE_COUNT) * 8;
    if (templateSize + delta > ALU_PROGRAM_MAX)
    {
        return false;
    }
    memset(program->bytes, 0, sizeof(program->bytes));
    memcpy(program->bytes, templateBytes, TEMPLATE_CODE_OFFSET + 8);
    memcpy(program->bytes + TEMPLATE_CODE_OFFSET + count * 8, templateBytes + TEMPLATE_CODE_OFFSET + TEMPLATE_CODE_COUNT * 8,
           templateSize - (TEMPLATE_CODE_OFFSET + TEMPLATE_CODE_COUNT * 8));
    uint8_t *bytes = program->bytes;
    write32(bytes, 0x08, templateSize + delta);
    /* a different binary GUID per program (the patcher may key on it) */
    uint32_t guid = read32(bytes, 0x0C) ^ colourType ^ (registers << 4);
    for (int index = 0; index < codeCount; index++)
    {
        guid = guid * 31 + ((uint32_t)code[index] ^ (uint32_t)(code[index] >> 32));
    }
    write32(bytes, 0x0C, guid);
    write32(bytes, 0x3C, count);
    static const uint32_t OFFSET_FIELDS[] = {0x28, 0x68, 0x74, 0x7C, 0x84, 0x8C, 0x94};
    for (size_t index = 0; index < ARRAY_COUNT(OFFSET_FIELDS); index++)
    {
        uint32_t field = OFFSET_FIELDS[index];
        if (field + read32(bytes, field) >= TEMPLATE_CODE_OFFSET + TEMPLATE_CODE_COUNT * 8)
        {
            write32(bytes, field, read32(bytes, field) + delta);
        }
    }
    uint32_t varyings = 0x2C + read32(bytes, 0x2C);
    bytes[varyings + 10] = outputType;
    bytes[varyings + 11] = 4;
    /* the colour descriptor: type field (0x30100000) and register count (size bits 4-5) */
    uint32_t descriptor = varyings + 16 + read32(bytes, varyings + 16);
    write32(bytes, descriptor, (read32(bytes, descriptor) & ~0x30100000u) | colourType);
    write32(bytes, descriptor + 8, (read32(bytes, descriptor + 8) & ~0x30u) | ((registers - 1) << 4));
    for (int index = 0; index < codeCount; index++)
    {
        uint32_t offset = TEMPLATE_CODE_OFFSET + 8 + (uint32_t)index * 8;
        write32(bytes, offset, (uint32_t)code[index]);
        write32(bytes, offset + 4, (uint32_t)(code[index] >> 32));
    }
    return true;
}

static bool create_program(const char *check, AluProgram *program, const uint64_t *code, int codeCount)
{
    if (program->fragment == NULL && build_program(program, COLOUR_TYPE_F16, 2, GXP_PARAM_TYPE_F16, code, codeCount))
    {
        program->fragment = gfx_custom_fragment_program((const SceGxmProgram *)program->bytes, check,
                                                        SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    }
    if (program->fragment == NULL)
    {
        result_check(AREA, check, false, "no program");
        return false;
    }
    return true;
}

static void check_middle(const Offscreen *target, const char *check, uint32_t want)
{
    uint32_t got = gfx_offscreen_word(target, ALU_SIZE / 2, ALU_SIZE / 2, 0);
    result_check(AREA, check, got == want, "%08X want %08X", (unsigned int)got, (unsigned int)want);
}

/* Draws the program (over the picture of "under", when given) and compares the pixel in the middle. */
static void check_case(Offscreen *target, const char *check, const AluProgram *under, AluProgram *program,
                       const uint64_t *code, int codeCount, uint32_t want)
{
    if (!create_program(check, program, code, codeCount))
    {
        return;
    }
    gfx_offscreen_begin(target);
    if (under != NULL && under->fragment != NULL)
    {
        gfx_draw_rect_with(under->fragment, 0, 0, ALU_SIZE, ALU_SIZE);
    }
    gfx_draw_rect_with(program->fragment, 0, 0, ALU_SIZE, ALU_SIZE);
    gfx_offscreen_end(target);
    check_middle(target, check, want);
}

/* The program that writes its depth, then a magenta one at the depth of the rectangle (0.75) where it is not behind. */
static void check_depth(Offscreen *target, const char *check, const uint64_t *code, int codeCount,
                        const uint64_t *behindCode, int behindCount, uint32_t want)
{
    if (!create_program(check, &g_depthProgram, code, codeCount) ||
        !create_program(check, &g_behindProgram, behindCode, behindCount))
    {
        return;
    }
    gfx_offscreen_begin(target);
    sceGxmSetFrontDepthWriteEnable(gfx_context(), SCE_GXM_DEPTH_WRITE_ENABLED);
    sceGxmSetBackDepthWriteEnable(gfx_context(), SCE_GXM_DEPTH_WRITE_ENABLED);
    gfx_draw_rect_with(g_depthProgram.fragment, 0, 0, ALU_SIZE, ALU_SIZE);
    sceGxmSetFrontDepthFunc(gfx_context(), SCE_GXM_DEPTH_FUNC_LESS_EQUAL);
    sceGxmSetBackDepthFunc(gfx_context(), SCE_GXM_DEPTH_FUNC_LESS_EQUAL);
    gfx_draw_rect_with(g_behindProgram.fragment, 0, 0, ALU_SIZE, ALU_SIZE);
    gfx_offscreen_end(target);
    check_middle(target, check, want);
}

void test_graphics_alu_run(void)
{
    /* V16NMAD pa0..pa1 = pa0..pa1.(0, 1, 0, 1) * pa0..pa1; VMOV.F16 pa0..pa1 = pa0..pa1, end of program */
    static const uint64_t MULTIPLY_CODE[] = {0x10C4478AA0160000ull, 0x3884042285000000ull};
    /* V16NMAD pa0..pa1 = min(pa0..pa1.(1, 0, 1, 1), pa0..pa1); the same VMOV */
    static const uint64_t MIN_CODE[] = {0x10C4478AA032D000ull, 0x3884042285000000ull};
    /* r2 (round) = 0, r0 (colour) = 1, r4 (limit) = 3; 4: r2 += 1, r0 *= (0.5, 1, 0.5, 1), p0 = r2.x >= r4.x, BR.P0 to 9,
     * BR to 4; 9: pa0..pa1 = r0..r1, the same VMOV */
    static const uint64_t LOOP_CODE[] = {
        0x10C0478820520000ull, 0x10C4478800369001ull, 0x10C4478800B69001ull, 0x10E0478C009B1002ull,
        0x10C4478800769001ull, 0x10C4478C00378000ull, 0x4880090000038082ull, 0xF900004000000002ull,
        0xF8000040000FFFFCull, 0x10C0478A00121000ull, 0x3884042285000000ull,
    };
    /* r2 = 0, r4 = 1, p0 = r4.x == r2.x (or !=), KILL.!P0, the same VMOV */
    static const uint64_t DISCARD_CODE[] = {
        0x10C0478820520000ull, 0x10C4478800B69001ull, 0x4880010000038101ull, 0xF9300206F0000000ull,
        0x3884042285000000ull,
    };
    static const uint64_t KEPT_CODE[] = {
        0x10C0478820520000ull, 0x10C4478800B69001ull, 0x4880000000038101ull, 0xF9300206F0000000ull,
        0x3884042285000000ull,
    };
    /* r0 = 0x9234567A, r1 = 0x0F1E2D3C, r2 = 39, r3 = 0xFF000000, r4 = 3; r5 = r0 ^ ~rotl(r1, 5), r5 = r5 >> r4 (signed),
     * r6 = rotl(r0, r2) | r3, r8 = r5 & r6; VPCK.F16 pa0..pa1 = the bytes of r8, the same VMOV */
    static const uint64_t BITWISE_CODE[] = {
        0xFC2241100014567Aull, 0xFC203180003E2D3Cull, 0xFC20000000400027ull, 0xFC23F18000600000ull,
        0xFC20000000800003ull, 0x5800094000A00001ull, 0x6800000800A00284ull, 0x6000000800C00002ull,
        0x5000000800C00303ull, 0x5000000001000286ull, 0x4000017E001D8400ull, 0x3884042285000000ull,
    };
    /* r8 = low half of r0 (-7) * high half of r1 (32767) + r2 (INT_MIN + 3), the bytes of r8 */
    static const uint64_t INTEGER_MAD_CODE[] = {
        0xFC2041100014FFF9ull, 0xFC21F1F0003F0005ull, 0xFC22000000400003ull, 0xA820088001000082ull,
        0x4000017E001D8400ull, 0x3884042285000000ull,
    };
    /* VTSTMSK r8..r9 = pa0..pa1 < r0..r1 ? 1 : 0, pa0..pa1 = r8..r9 (the copy of flow_loop) */
    static const uint64_t MASK_CODE[] = {
        0xFC20F00000004000ull, 0xFC21000000204400ull, 0x7800042080938000ull, 0x10C0478A00121004ull,
        0x3884042285000000ull,
    };
    /* r8 = r0 < 0 ? r1 : r2, the bytes of r8 */
    static const uint64_t SELECT_CODE[] = {
        0xFC22000000000000ull, 0xFC220070003F7F01ull, 0xFC20008000420304ull, 0x3840420001200042ull,
        0x4000017E001D8400ull, 0x3884042285000000ull,
    };
    /* r4 = 0.25, DEPTHF r4, then the same as MULTIPLY_CODE */
    static const uint64_t DEPTH_CODE[] = {
        0xFC20F14000800000ull, 0xFB30000000008000ull, 0x10C4478AA0160000ull, 0x3884042285000000ull,
    };
    /* r4 = 3, r5 = 4, r6 = 0xFF000000, r8 = 5, r3 = 2, idx0 = r3, r8 = r[idx0 + 4], the bytes of r8 */
    static const uint64_t INDEX_WORD_CODE[] = {
        0xFC20000000800003ull, 0xFC20000000A00004ull, 0xFC23F18000C00000ull, 0xFC20000001000005ull, 0xFC20000000600002ull,
        0x50C9000A20200180ull, 0x5083000821000200ull, 0x4000017E001D8400ull, 0x3884042285000000ull,
    };
    /* r8..r9 = 1, r6..r7 = 0, r3 = 2, idx0 = r3, pa0..pa1 = r[idx0 * 2 + 4] and the word after it, the same VMOV */
    static const uint64_t INDEX_PAIR_CODE[] = {
        0x10C4478801369001ull, 0x10C0478820D20000ull, 0xFC20000000600002ull,
        0x50C9000A20200180ull, 0x10C1478A00121002ull, 0x3884042285000000ull,
    };
    /* r0..r1 = pa0..pa1 * (0, 1, 1, 1), V16NMAD r0..r1 = max(r0..r1.yzxw, constant 20 = -35456), pa0..pa1 = r0..r1, the
     * same VMOV */
    static const uint64_t OVERWRITTEN_CODE[] = {
        0x10C4478820360000ull, 0x10A507801008E014ull, 0x10C0478A00121000ull, 0x3884042285000000ull,
    };
    static const char *const CHECKS[] = {
        "alu_multiply", "alu_min",         "flow_loop", "flow_discard", "flow_discard_kept",
        "alu_bitwise",  "alu_integer_mad", "alu_mask",  "alu_select",   "alu_depth",
        "alu_index_word", "alu_index_pair", "alu_overwritten_source",
    };
    Offscreen target;
    if (!gfx_offscreen_create_format(&target, ALU_SIZE, ALU_SIZE, SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4))
    {
        for (size_t index = 0; index < ARRAY_COUNT(CHECKS); index++)
        {
            result_check(AREA, CHECKS[index], false, "no target");
        }
        return;
    }
    check_case(&target, CHECKS[0], NULL, &g_multiplyProgram, MULTIPLY_CODE, (int)ARRAY_COUNT(MULTIPLY_CODE),
               RGBA(0, 255, 0, 255));
    check_case(&target, CHECKS[1], NULL, &g_minProgram, MIN_CODE, (int)ARRAY_COUNT(MIN_CODE), RGBA(255, 0, 255, 255));
    check_case(&target, CHECKS[2], NULL, &g_loopProgram, LOOP_CODE, (int)ARRAY_COUNT(LOOP_CODE), RGBA(32, 255, 32, 255));
    check_case(&target, CHECKS[3], &g_multiplyProgram, &g_discardProgram, DISCARD_CODE, (int)ARRAY_COUNT(DISCARD_CODE),
               RGBA(0, 255, 0, 255));
    check_case(&target, CHECKS[4], &g_multiplyProgram, &g_keptProgram, KEPT_CODE, (int)ARRAY_COUNT(KEPT_CODE),
               RGBA(255, 255, 255, 255));
    check_case(&target, CHECKS[5], NULL, &g_bitwiseProgram, BITWISE_CODE, (int)ARRAY_COUNT(BITWISE_CODE), 0xF1010140u);
    check_case(&target, CHECKS[6], NULL, &g_integerMadProgram, INTEGER_MAD_CODE, (int)ARRAY_COUNT(INTEGER_MAD_CODE),
               0x7FFC800Au);
    check_case(&target, CHECKS[7], NULL, &g_maskProgram, MASK_CODE, (int)ARRAY_COUNT(MASK_CODE), RGBA(255, 0, 255, 255));
    check_case(&target, CHECKS[8], NULL, &g_selectProgram, SELECT_CODE, (int)ARRAY_COUNT(SELECT_CODE), 0x80FF7F01u);
    check_depth(&target, CHECKS[9], DEPTH_CODE, (int)ARRAY_COUNT(DEPTH_CODE), MIN_CODE, (int)ARRAY_COUNT(MIN_CODE),
                RGBA(0, 255, 0, 255));
    check_case(&target, CHECKS[10], NULL, &g_indexWordProgram, INDEX_WORD_CODE, (int)ARRAY_COUNT(INDEX_WORD_CODE), 0xFF000000u);
    check_case(&target, CHECKS[11], NULL, &g_indexPairProgram, INDEX_PAIR_CODE, (int)ARRAY_COUNT(INDEX_PAIR_CODE),
               RGBA(255, 255, 255, 255));
    check_case(&target, CHECKS[12], NULL, &g_overwrittenProgram, OVERWRITTEN_CODE, (int)ARRAY_COUNT(OVERWRITTEN_CODE),
               RGBA(255, 255, 0, 255));
    gfx_offscreen_destroy(&target);
}
