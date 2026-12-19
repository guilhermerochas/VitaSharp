/*
 * The colour instructions (SOP2, SOP2M = SOPWM, SOP3), part of the gfx area.
 *
 * They blend packed colours: each operand is four bytes or, with bit 6 of its register number, C10 (10 signed bits per
 * component, 255 is 1.0), and each of the two products has a factor picked by the instruction. VitaSharp can write them as
 * SPIR-V itself (VITASHARP_SHADER_SPIRV_DIRECT=1) instead of compiling GLSL: the pixels are the same both ways. With
 * r0 = 79704072, r1 = 70D19269 and r2 = 949FCDD0 (alpha, blue, green, red) the programs show:
 *   sop2_blend         r0 * r0.a + r1 * (1 - r0.a)
 *   sop2_min_max       the lesser colour and the greater alpha of r0 and r1
 *   sop2_repeat        the second of two repeats, r2 - r3 (r3 = r0)
 *   sop2m_c10          C10 (380, 128, -128, 255) * C10 (100, 255, 255, 128) to C10, then to F16
 *   sop2m_alpha_only   only the alpha of r0 is written: the colour of the destination stays
 *   sop3_lerp          r1 * r0.a + r2 * (1 - r0.a)
 *   sop3_subtract      r2 - r0 * r1
 *
 * The programs are the precompiled vita2d color_f with its code replaced, as in test_graphics_alu.c.
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define SOP_SIZE 16
#define SOP_PROGRAM_MAX 512
#define GXP_PARAM_TYPE_F16 1u
#define COLOUR_TYPE_F16 0x20000000u
#define TEMPLATE_CODE_OFFSET 0xC0u
#define TEMPLATE_CODE_COUNT 2u
#define CASE_COUNT 7

extern const SceGxmProgram gxp_color_f;

typedef struct SopProgram
{
    uint8_t bytes[SOP_PROGRAM_MAX] __attribute__((aligned(16)));
    SceGxmFragmentProgram *fragment;
} SopProgram;

typedef struct SopCase
{
    const char *check;
    const uint64_t *code;
    int codeCount;
    uint32_t want;
} SopCase;

static SopProgram g_programs[CASE_COUNT];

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
static bool build_program(SopProgram *program, uint32_t colourType, uint32_t registers, uint8_t outputType,
                          const uint64_t *code, int codeCount)
{
    const uint8_t *templateBytes = (const uint8_t *)&gxp_color_f;
    uint32_t templateSize = read32(templateBytes, 0x08);
    uint32_t count = (uint32_t)codeCount + 1;
    uint32_t delta = (count - TEMPLATE_CODE_COUNT) * 8;
    if (templateSize + delta > SOP_PROGRAM_MAX)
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

static bool create_program(const char *check, SopProgram *program, const uint64_t *code, int codeCount)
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

void test_graphics_sop_run(void)
{
    /* LIMM r0.., the instruction to r8 (sop2_repeat: r6 and r8; sop2m_c10: pa0..pa1), VPCK.F16 pa0..pa1 = the bytes of r8
     * (or the C10 of pa0..pa1), VMOV.F16 pa0..pa1 = pa0..pa1, end of program */
    static const uint64_t SOP2_BLEND_CODE[] = {
        0xFC21E0B000104072ull, 0xFC21C06000319269ull, 0x809082DC01000001ull, 0x4000017E001D8400ull,
        0x3884042285000000ull,
    };
    static const uint64_t SOP2_MIN_MAX_CODE[] = {
        0xFC21E0B000104072ull, 0xFC21C06000319269ull, 0x81808804010B0001ull, 0x4000017E001D8400ull,
        0x3884042285000000ull,
    };
    static const uint64_t SOP2_REPEAT_CODE[] = {
        0xFC21E0B000104072ull, 0xFC21C06000319269ull, 0xFC225040005FCDD0ull, 0xFC21E0B000704072ull,
        0x8180980400C50001ull, 0x4000017E001D8400ull, 0x3884042285000000ull,
    };
    static const uint64_t SOP2M_C10_CODE[] = {
        0xFC20E0000002017Cull, 0xFC200000002000FFull, 0xFC2031F00053FC64ull, 0xFC20000000600080ull,
        0x9080798208002042ull, 0x40850F7EA01D8000ull,
    };
    static const uint64_t SOP2M_ALPHA_ONLY_CODE[] = {
        0xFC21E0B000104072ull, 0xFC21C06000319269ull, 0xFC20409001023344ull, 0x9180080001000001ull,
        0x4000017E001D8400ull, 0x3884042285000000ull,
    };
    static const uint64_t SOP3_LERP_CODE[] = {
        0xFC21E0B000104072ull, 0xFC21C06000319269ull, 0xFC225040005FCDD0ull, 0x8880916801000082ull,
        0x4000017E001D8400ull, 0x3884042285000000ull,
    };
    static const uint64_t SOP3_SUBTRACT_CODE[] = {
        0xFC21E0B000104072ull, 0xFC21C06000319269ull, 0xFC225040005FCDD0ull, 0x8990422001000101ull,
        0x4000017E001D8400ull, 0x3884042285000000ull,
    };
    static const SopCase CASES[CASE_COUNT] = {
        {"sop2_blend", SOP2_BLEND_CODE, (int)ARRAY_COUNT(SOP2_BLEND_CODE), 0x74A36B6Du},
        {"sop2_min_max", SOP2_MIN_MAX_CODE, (int)ARRAY_COUNT(SOP2_MIN_MAX_CODE), 0x79704069u},
        {"sop2_repeat", SOP2_REPEAT_CODE, (int)ARRAY_COUNT(SOP2_REPEAT_CODE), 0x1B2F8D5Eu},
        {"sop2m_c10", SOP2M_C10_CODE, (int)ARRAY_COUNT(SOP2M_C10_CODE), 0x80008095u},
        {"sop2m_alpha_only", SOP2M_ALPHA_ONLY_CODE, (int)ARRAY_COUNT(SOP2M_ALPHA_ONLY_CODE), 0x79223344u},
        {"sop3_lerp", SOP3_LERP_CODE, (int)ARRAY_COUNT(SOP3_LERP_CODE), 0x83B7B19Fu},
        {"sop3_subtract", SOP3_SUBTRACT_CODE, (int)ARRAY_COUNT(SOP3_SUBTRACT_CODE), 0x5F43A8A1u},
    };
    Offscreen target;
    bool created = gfx_offscreen_create_format(&target, SOP_SIZE, SOP_SIZE, SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4);
    for (int index = 0; index < CASE_COUNT; index++)
    {
        const SopCase *test = &CASES[index];
        if (!created)
        {
            result_check(AREA, test->check, false, "no target");
            continue;
        }
        if (!create_program(test->check, &g_programs[index], test->code, test->codeCount))
        {
            continue;
        }
        gfx_offscreen_begin(&target);
        gfx_draw_rect_with(g_programs[index].fragment, 0, 0, SOP_SIZE, SOP_SIZE);
        gfx_offscreen_end(&target);
        uint32_t got = gfx_offscreen_word(&target, SOP_SIZE / 2, SOP_SIZE / 2, 0);
        result_check(AREA, test->check, got == test->want, "%08X want %08X", (unsigned int)got, (unsigned int)test->want);
    }
    if (created)
    {
        gfx_offscreen_destroy(&target);
    }
}
