/*
 * Fragment arithmetic without textures, uniforms or branches, part of the gfx area.
 *
 * The program is one half-float vector instruction over the iterated colour (F16x4 in pa0..pa1, white), which is the
 * whole work of many untextured draws. VitaSharp can write such a shader as SPIR-V itself
 * (VITASHARP_SHADER_SPIRV_DIRECT=1) instead of compiling its GLSL: the pixels are the same both ways.
 *   alu_multiply   pa0 = pa0 * (0, 1, 0, 1): green
 *   alu_min        pa0 = min(pa0, (1, 0, 1, 1)): magenta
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
    write32(bytes, 0x0C, read32(bytes, 0x0C) ^ colourType ^ (registers << 4) ^ (uint32_t)code[0]);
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

static void check_case(Offscreen *target, const char *check, AluProgram *program, const uint64_t *code, int codeCount,
                       uint32_t want)
{
    if (program->fragment == NULL && build_program(program, COLOUR_TYPE_F16, 2, GXP_PARAM_TYPE_F16, code, codeCount))
    {
        program->fragment = gfx_custom_fragment_program((const SceGxmProgram *)program->bytes, check,
                                                        SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    }
    if (program->fragment == NULL)
    {
        result_check(AREA, check, false, "no program");
        return;
    }
    gfx_offscreen_begin(target);
    gfx_draw_rect_with(program->fragment, 0, 0, ALU_SIZE, ALU_SIZE);
    gfx_offscreen_end(target);
    uint32_t got = gfx_offscreen_word(target, ALU_SIZE / 2, ALU_SIZE / 2, 0);
    result_check(AREA, check, got == want, "%08X want %08X", (unsigned int)got, (unsigned int)want);
}

void test_graphics_alu_run(void)
{
    /* V16NMAD pa0..pa1 = pa0..pa1.(0, 1, 0, 1) * pa0..pa1; VMOV.F16 pa0..pa1 = pa0..pa1, end of program */
    static const uint64_t MULTIPLY_CODE[] = {0x10C4478AA0160000ull, 0x3884042285000000ull};
    /* V16NMAD pa0..pa1 = min(pa0..pa1.(1, 0, 1, 1), pa0..pa1); the same VMOV */
    static const uint64_t MIN_CODE[] = {0x10C4478AA032D000ull, 0x3884042285000000ull};
    Offscreen target;
    if (!gfx_offscreen_create_format(&target, ALU_SIZE, ALU_SIZE, SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4))
    {
        result_check(AREA, "alu_multiply", false, "no target");
        result_check(AREA, "alu_min", false, "no target");
        return;
    }
    check_case(&target, "alu_multiply", &g_multiplyProgram, MULTIPLY_CODE, (int)ARRAY_COUNT(MULTIPLY_CODE),
               RGBA(0, 255, 0, 255));
    check_case(&target, "alu_min", &g_minProgram, MIN_CODE, (int)ARRAY_COUNT(MIN_CODE), RGBA(255, 0, 255, 255));
    gfx_offscreen_destroy(&target);
}
