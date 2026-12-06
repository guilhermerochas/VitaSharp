/*
 * C10 iterated colour and C10 colour-instruction operands, part of the gfx area.
 *
 * A fragment varying whose type field is 0x10000000 is a C10 colour: four 10-bit components over two registers (rgb
 * in the first, alpha in the second). The colour instructions (SOP2, SOP3, SOPWM = SOP2M) mark a C10 operand with bit
 * 6 of its register number (the SGX format select, 0x40). Front Wars (PlayStation Mobile, Unity runtime) modulates its
 * sprites so: SOP2M with operands numbered 64 and 66 = C10 pa0 (colour) and pa2 (texture), then VPCK C10 to F16 out.
 * Read as registers 64/66 and with the colour stored as four bytes, every sprite came out with alpha 0.
 *
 * Cases (a white rectangle, the pixel in the middle read back from an A8B8G8R8 target):
 *   c10_colour_sop2m   C10 colour, SOP2M pa0 = pa0 * pa0 with the C10 numbers (64, 64, 64), VPCK C10 to F16: white
 *   u8_colour_sop2m    neighbour: U8 colour (one register), SOP2M with U8 numbers (0, 0, 0), U8 output: white
 *
 * The programs are the precompiled vita2d color_f with its varying descriptor and code replaced (as in
 * test_graphics_fetch.c); the encodings are the ones of Front Wars' program and VitaSharp's decoder.
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define C10_SIZE 16
#define C10_PROGRAM_MAX 512
#define GXP_PARAM_TYPE_F16 1u
#define GXP_PARAM_TYPE_U8 7u
#define TEMPLATE_CODE_OFFSET 0xC0u
#define TEMPLATE_CODE_COUNT 2u
#define WHITE 0xFFFFFFFFu

extern const SceGxmProgram gxp_color_f;

typedef struct C10Program
{
    uint8_t bytes[C10_PROGRAM_MAX] __attribute__((aligned(16)));
    SceGxmFragmentProgram *fragment;
} C10Program;

static C10Program g_c10Program;
static C10Program g_u8Program;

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
static bool build_program(C10Program *program, uint32_t colourType, uint32_t registers, uint8_t outputType,
                          const uint64_t *code, int codeCount)
{
    const uint8_t *templateBytes = (const uint8_t *)&gxp_color_f;
    uint32_t templateSize = read32(templateBytes, 0x08);
    uint32_t count = (uint32_t)codeCount + 1;
    uint32_t delta = (count - TEMPLATE_CODE_COUNT) * 8;
    if (templateSize + delta > C10_PROGRAM_MAX)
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

static bool prepare_programs(void)
{
    if (g_c10Program.fragment != NULL && g_u8Program.fragment != NULL)
    {
        return true;
    }
    /* SOP2M pa0 = pa0 * pa0, operands numbered 64 (C10); VPCK pa0..pa1 = F16(C10 pa0..pa1), end of program */
    static const uint64_t C10_CODE[] = {0x90807982A8002040ull, 0x40850F7EA01D8000ull};
    /* SOP2M pa0 = pa0 * pa0, operands numbered 0 (U8), end of program */
    static const uint64_t U8_CODE[] = {0x90847982A0000000ull};
    if (!build_program(&g_c10Program, 0x10000000u, 2, GXP_PARAM_TYPE_F16, C10_CODE, (int)ARRAY_COUNT(C10_CODE)) ||
        !build_program(&g_u8Program, 0u, 1, GXP_PARAM_TYPE_U8, U8_CODE, (int)ARRAY_COUNT(U8_CODE)))
    {
        return false;
    }
    g_c10Program.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_c10Program.bytes, "c10_colour_sop2m",
                                                        SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    g_u8Program.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_u8Program.bytes, "u8_colour_sop2m",
                                                       SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    return g_c10Program.fragment != NULL && g_u8Program.fragment != NULL;
}

static void check_case(Offscreen *target, const char *check, SceGxmFragmentProgram *fragment)
{
    gfx_offscreen_begin(target);
    gfx_draw_rect_with(fragment, 0, 0, C10_SIZE, C10_SIZE);
    gfx_offscreen_end(target);
    uint32_t got = gfx_offscreen_word(target, C10_SIZE / 2, C10_SIZE / 2, 0);
    result_check(AREA, check, got == WHITE, "%08X want %08X", (unsigned int)got, (unsigned int)WHITE);
}

void test_graphics_c10_run(void)
{
    Offscreen target;
    bool created = gfx_offscreen_create_format(&target, C10_SIZE, C10_SIZE, SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4);
    if (!created || !prepare_programs())
    {
        result_check(AREA, "c10_colour_sop2m", false, "target %d programs %d", created, g_c10Program.fragment != NULL);
        result_check(AREA, "u8_colour_sop2m", false, "target %d programs %d", created, g_u8Program.fragment != NULL);
        if (created)
        {
            gfx_offscreen_destroy(&target);
        }
        return;
    }
    check_case(&target, "c10_colour_sop2m", g_c10Program.fragment);
    check_case(&target, "u8_colour_sop2m", g_u8Program.fragment);
    gfx_offscreen_destroy(&target);
}
