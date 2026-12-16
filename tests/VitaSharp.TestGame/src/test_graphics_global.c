/*
 * The pixel-position global registers of a fragment program, part of the gfx area.
 *
 * The USSE global registers G23 (QUADRANTX) and G24 (TILEY) hold the pixel's x / y inside its 16x16 tile and G43
 * (TILEXY) the tile (names from the SGX DDK; the layout inferred from Killzone Mercenary's luminance pass, which stores
 * each pixel's words at an address built from them). Read as 0, every pixel of that pass stored to the same word and
 * the game came out dark.
 *
 * Cases (a rectangle over a 32x48 A8B8G8R8 target, pixels read back; the program writes its colour as four bytes, so the
 * red byte is the value; as in test_graphics_c10.c the colour output is pa0, one register of four bytes):
 *   global_quadrantx_pixel5   pa0 = pa0 * 0 + G23: the pixel at x 5 gets 5
 *   global_quadrantx_pixel0   the same program: the pixel at x 0 gets 0
 *   global_quadrantx_tile1    the same program: the pixel at x 21 (second tile) gets 5
 *   global_tilexy_x           VPCK.U8 pa0.x = byte 0 of G43: the pixel at (21, 40) gets its tile's x, 1
 *   global_tilexy_y           VPCK.U8 pa0.x = byte 1 of G43: the same pixel gets its tile's y, 2 (Killzone Mercenary's
 *                             light classes; byte 0 read for both put them in the wrong tiles)
 *   global_tilexy_y_tile1     the same program: the pixel at (21, 8) gets 0
 *   global_none_immediate     neighbour, no global register: pa0 = pa0 * 0 + 7 gives 7 everywhere
 *
 * Those are the console's values. Below native internal resolution (gfx_res_scale) a pixel shows the attachment pixel
 * over it, whose program must see the guest pixel under its centre: 6 at x 5 at 0.75x (seen_pixel).
 *
 * The programs are the precompiled vita2d color_f with its code replaced (as in test_graphics_c10.c); the instruction
 * is Killzone Mercenary's I32MAD2 with its operands moved to pa0 (destination and first source) and an immediate 0.
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define GLOBAL_WIDTH 32
#define GLOBAL_HEIGHT 16
#define GLOBAL_TILES_HEIGHT 48
#define GLOBAL_PROGRAM_MAX 512
#define GXP_PARAM_TYPE_U8 7u
#define TEMPLATE_CODE_OFFSET 0xC0u
#define TEMPLATE_CODE_COUNT 2u

extern const SceGxmProgram gxp_color_f;

typedef struct GlobalProgram
{
    uint8_t bytes[GLOBAL_PROGRAM_MAX] __attribute__((aligned(16)));
    SceGxmFragmentProgram *fragment;
} GlobalProgram;

static GlobalProgram g_quadrantProgram;
static GlobalProgram g_immediateProgram;
static GlobalProgram g_tileXProgram;
static GlobalProgram g_tileYProgram;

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
static bool build_program(GlobalProgram *program, uint32_t colourType, uint32_t registers, uint8_t outputType,
                          const uint64_t *code, int codeCount)
{
    const uint8_t *templateBytes = (const uint8_t *)&gxp_color_f;
    uint32_t templateSize = read32(templateBytes, 0x08);
    uint32_t count = (uint32_t)codeCount + 1;
    uint32_t delta = (count - TEMPLATE_CODE_COUNT) * 8;
    if (templateSize + delta > GLOBAL_PROGRAM_MAX)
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
    if (g_quadrantProgram.fragment != NULL && g_immediateProgram.fragment != NULL && g_tileXProgram.fragment != NULL &&
        g_tileYProgram.fragment != NULL)
    {
        return true;
    }
    /* I32MAD2 pa0 = pa0 * #0 + G23 (special register 0x57), end of program */
    static const uint64_t QUADRANT_CODE[] = {0xD087000690000057ull};
    /* I32MAD2 pa0 = pa0 * #0 + #7, end of program */
    static const uint64_t IMMEDIATE_CODE[] = {0xD0870006A0000007ull};
    /* VPCK.U8 pa0.x = G43 (special register 0x6B) byte 0 / byte 1, end of program */
    static const uint64_t TILE_X_CODE[] = {0x40C7000660003580ull};
    static const uint64_t TILE_Y_CODE[] = {0x40C7000660003581ull};
    if (!build_program(&g_tileXProgram, 0u, 1, GXP_PARAM_TYPE_U8, TILE_X_CODE, (int)ARRAY_COUNT(TILE_X_CODE)) ||
        !build_program(&g_tileYProgram, 0u, 1, GXP_PARAM_TYPE_U8, TILE_Y_CODE, (int)ARRAY_COUNT(TILE_Y_CODE)))
    {
        return false;
    }
    g_tileXProgram.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_tileXProgram.bytes, "global_tilexy_x",
                                                          SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    g_tileYProgram.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_tileYProgram.bytes, "global_tilexy_y",
                                                          SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    if (!build_program(&g_quadrantProgram, 0u, 1, GXP_PARAM_TYPE_U8, QUADRANT_CODE, (int)ARRAY_COUNT(QUADRANT_CODE)) ||
        !build_program(&g_immediateProgram, 0u, 1, GXP_PARAM_TYPE_U8, IMMEDIATE_CODE, (int)ARRAY_COUNT(IMMEDIATE_CODE)))
    {
        return false;
    }
    g_quadrantProgram.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_quadrantProgram.bytes,
                                                             "global_quadrantx", SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    g_immediateProgram.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_immediateProgram.bytes,
                                                              "global_none", SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    return g_quadrantProgram.fragment != NULL && g_immediateProgram.fragment != NULL && g_tileXProgram.fragment != NULL &&
           g_tileYProgram.fragment != NULL;
}

/* The guest pixel (x or y) whose position the program saw for the pixel read at "position". */
static uint32_t seen_pixel(int position)
{
    float scale = gfx_res_scale();
    if (scale >= 1.0f)
    {
        return (uint32_t)position;
    }
    int attachment = (int)(((float)position + 0.5f) * scale);
    return (uint32_t)(((float)attachment + 0.5f) / scale);
}

static void check_pixel(Offscreen *target, const char *check, int x, int y, uint32_t want)
{
    uint32_t got = gfx_offscreen_word(target, x, y, 0) & 0xFFu;
    result_check(AREA, check, got == want, "red %u want %u", (unsigned int)got, (unsigned int)want);
}

static void draw_with(Offscreen *target, SceGxmFragmentProgram *fragment)
{
    gfx_offscreen_begin(target);
    gfx_draw_rect_with(fragment, 0, 0, GLOBAL_WIDTH, GLOBAL_TILES_HEIGHT);
    gfx_offscreen_end(target);
}

void test_graphics_global_run(void)
{
    static const char *const CHECKS[] = {"global_quadrantx_pixel5", "global_quadrantx_pixel0", "global_quadrantx_tile1",
                                         "global_none_immediate", "global_tilexy_x", "global_tilexy_y",
                                         "global_tilexy_y_tile1"};
    Offscreen target;
    bool created = gfx_offscreen_create_format(&target, GLOBAL_WIDTH, GLOBAL_TILES_HEIGHT, SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4);
    if (!created || !prepare_programs())
    {
        for (size_t index = 0; index < ARRAY_COUNT(CHECKS); index++)
        {
            result_check(AREA, CHECKS[index], false, "target %d programs %d", created, g_quadrantProgram.fragment != NULL);
        }
        if (created)
        {
            gfx_offscreen_destroy(&target);
        }
        return;
    }
    draw_with(&target, g_quadrantProgram.fragment);
    check_pixel(&target, CHECKS[0], 5, GLOBAL_HEIGHT / 2, seen_pixel(5) & 15u);
    check_pixel(&target, CHECKS[1], 0, GLOBAL_HEIGHT / 2, seen_pixel(0) & 15u);
    check_pixel(&target, CHECKS[2], 21, GLOBAL_HEIGHT / 2, seen_pixel(21) & 15u);
    draw_with(&target, g_immediateProgram.fragment);
    check_pixel(&target, CHECKS[3], 13, GLOBAL_HEIGHT / 2, 7);
    draw_with(&target, g_tileXProgram.fragment);
    check_pixel(&target, CHECKS[4], 21, 40, seen_pixel(21) / 16u);
    draw_with(&target, g_tileYProgram.fragment);
    check_pixel(&target, CHECKS[5], 21, 40, seen_pixel(40) / 16u);
    check_pixel(&target, CHECKS[6], 21, GLOBAL_HEIGHT / 2, seen_pixel(GLOBAL_HEIGHT / 2) / 16u);
    gfx_offscreen_destroy(&target);
}
