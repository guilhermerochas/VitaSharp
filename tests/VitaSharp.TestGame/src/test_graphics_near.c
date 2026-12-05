/*
 * The near plane and programs that write their own depth, part of the gfx area.
 *
 * A primitive in front of the near plane (screen z below 0 after the viewport's z transform) is clipped: The Amazing
 * Spider-Man draws an invisible quad at the eye that must not cover the menus. Zero Time Dilemma draws its 3D rooms
 * with a GL-style depth (clip z negative for everything near the camera) and writes the real depth from the fragment
 * program (DEPTHF): those primitives are drawn, the depth is the program's. Cases (viewport z scale 0.5, offset 0.5;
 * clip z -1.5 is screen z -0.25, between -w and 0):
 *   near_depthf_drawn         DEPTHF program, z -1.5: drawn (Zero Time Dilemma's rooms)
 *   near_plain_clipped        neighbour: the colour program, z -1.5: clipped (Spider-Man)
 *   near_depthf_inside_drawn  control: DEPTHF program, z 0 (inside): drawn
 *   far_depthf_clipped        neighbour: DEPTHF program, z 1.5 (screen z 1.25, past the far plane): clipped
 *
 * No shader compiler is available to homebrew, so the DEPTHF program is the precompiled vita2d color_f with one
 * instruction added after its phase instruction: DEPTHF pa0.x (the depth is the colour's red channel; the depth test
 * is off, so only whether the pixel is drawn matters). Encoding as VitaSharp's decoder reads it
 * ("11111011s-11recb----npp---tffa--kkddggggggghhhhhhhiiiiiiijjjjjjj", field a = 1, source pa0).
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define NEAR_SIZE 16
#define NEAR_PROGRAM_MAX 512
#define TEMPLATE_CODE_OFFSET 0xC0u
#define TEMPLATE_CODE_COUNT 2u
#define USSE_DEPTHF_PA0_X 0xFB30000400000000ull
#define NEAR_COLOR RGBA(40, 200, 90, 255)

extern const SceGxmProgram gxp_color_f;

static uint8_t g_depthProgram[NEAR_PROGRAM_MAX] __attribute__((aligned(16)));
static SceGxmFragmentProgram *g_depthFragment;
static SceGxmFragmentProgram *g_plainFragment;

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

/* color_f with DEPTHF pa0.x between its phase instruction and its colour instruction. */
static bool build_depth_program(void)
{
    const uint8_t *templateBytes = (const uint8_t *)&gxp_color_f;
    uint32_t templateSize = read32(templateBytes, 0x08);
    const uint32_t delta = 8;
    const uint32_t insertAt = TEMPLATE_CODE_OFFSET + 8;
    if (templateSize + delta > NEAR_PROGRAM_MAX)
    {
        return false;
    }
    memset(g_depthProgram, 0, sizeof(g_depthProgram));
    memcpy(g_depthProgram, templateBytes, insertAt);
    memcpy(g_depthProgram + insertAt + delta, templateBytes + insertAt, templateSize - insertAt);
    write32(g_depthProgram, insertAt, (uint32_t)USSE_DEPTHF_PA0_X);
    write32(g_depthProgram, insertAt + 4, (uint32_t)(USSE_DEPTHF_PA0_X >> 32));
    write32(g_depthProgram, 0x08, templateSize + delta);
    /* another binary GUID (the patcher may key on it) */
    write32(g_depthProgram, 0x0C, read32(g_depthProgram, 0x0C) ^ 0x0D3F0000u);
    write32(g_depthProgram, 0x3C, TEMPLATE_CODE_COUNT + 1);
    /* the self-relative offsets that point past the code move with it */
    static const uint32_t OFFSET_FIELDS[] = {0x28, 0x68, 0x74, 0x7C, 0x84, 0x8C, 0x94};
    for (size_t index = 0; index < ARRAY_COUNT(OFFSET_FIELDS); index++)
    {
        uint32_t field = OFFSET_FIELDS[index];
        if (field + read32(g_depthProgram, field) >= TEMPLATE_CODE_OFFSET + TEMPLATE_CODE_COUNT * 8)
        {
            write32(g_depthProgram, field, read32(g_depthProgram, field) + delta);
        }
    }
    return true;
}

/* Draws one rectangle over the whole target at clip z and records whether the middle pixel got its colour. */
static void check_case(Offscreen *target, const char *check, SceGxmFragmentProgram *fragment, float z, bool drawn)
{
    gfx_offscreen_begin(target);
    gfx_clear(0);
    gfx_draw_rect_z_program(fragment, 0, 0, NEAR_SIZE, NEAR_SIZE, z, NEAR_COLOR);
    gfx_offscreen_end(target);
    uint32_t pixel = gfx_offscreen_pixel(target, NEAR_SIZE / 2, NEAR_SIZE / 2);
    bool covered = pixel == NEAR_COLOR;
    result_check(AREA, check, covered == drawn, "z %.2f pixel %08X (%s)", (double)z, (unsigned int)pixel,
                 drawn ? "drawn wanted" : "clipped wanted");
}

void test_graphics_near_run(void)
{
    Offscreen target;
    bool created = gfx_offscreen_create(&target, NEAR_SIZE, NEAR_SIZE, false);
    if (created && g_depthFragment == NULL && build_depth_program())
    {
        g_depthFragment = gfx_color_program_from((const SceGxmProgram *)g_depthProgram, "color_f_depthf");
        g_plainFragment = gfx_color_program_from(&gxp_color_f, "color_f_plain");
    }
    if (!created || g_depthFragment == NULL || g_plainFragment == NULL)
    {
        static const char *const CHECKS[] = {"near_depthf_drawn", "near_plain_clipped", "near_depthf_inside_drawn",
                                             "far_depthf_clipped"};
        for (size_t index = 0; index < ARRAY_COUNT(CHECKS); index++)
        {
            result_check(AREA, CHECKS[index], false, "target %d DEPTHF program %d", created, g_depthFragment != NULL);
        }
        if (created)
        {
            gfx_offscreen_destroy(&target);
        }
        return;
    }
    check_case(&target, "near_depthf_drawn", g_depthFragment, -1.5f, true);
    check_case(&target, "near_plain_clipped", g_plainFragment, -1.5f, false);
    check_case(&target, "near_depthf_inside_drawn", g_depthFragment, 0.0f, true);
    check_case(&target, "far_depthf_clipped", g_depthFragment, 1.5f, false);
    gfx_offscreen_destroy(&target);
}
