/*
 * The facing register G16 of fragment programs, part of the gfx area.
 *
 * In a fragment program G16 holds the facing of the primitive: non-zero on the front faces of a draw with culling on,
 * 0 on its back faces and in a draw without culling. The front winding is fixed: GXM names its cull modes by winding
 * (CW / CCW) and has no call that chooses the front one, so only one of the two modes keeps front faces. It is the CW
 * mode (Zero Time Dilemma's draws, compared with a real Vita); the 0 of the CCW mode follows from that rule and was not
 * seen on a console. Zero Time Dilemma's two-sided lighting tests it and negates the normal when it is 0;
 * Tearaway's two-sided paper is drawn without culling and reads 0. A native-colour program declared U32 writes
 * o0 = G16 | 0xFF00 into an A8B8G8R8 surface (the word stored as it is), over the left half of the target in one
 * winding and over the right half in the other. Cases:
 *   face_g16_cull_none  no culling: both halves drawn, both 0000FF00 (G16 = 0)
 *   face_g16_cull_cw    CW culling: one half drawn with 0000FF01 (a front face), the other culled (background)
 *   face_g16_cull_ccw   CCW culling: the other half drawn with 0000FF00 (a back face), the first culled
 *
 * No shader compiler is available to homebrew, so the program is the precompiled vita2d color_f header with the
 * output type and the code replaced (as in test_graphics_fetch.c): its phase instruction, then VBW OR with source 1
 * in the special bank number 0x50 (global register 16) and an immediate 0xFF00, into o0
 * ("01ooopppsnrydecxaaaaittttthhbwkkffggjjjjjjjlllllllmmmmmmmqqqqqqq", the encoding VitaSharp's decoder reads).
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define FACE_SIZE 16
#define FACE_PROGRAM_MAX 512
#define FACE_BACKGROUND 0x11111111u
#define FACE_FRONT 0x0000FF01u
#define FACE_NONE 0x0000FF00u
#define GXP_FLAG_NATIVE_COLOR 0x40u
#define GXP_PARAM_TYPE_U32 3u
#define TEMPLATE_CODE_OFFSET 0xC0u
#define TEMPLATE_CODE_COUNT 2u

/* VBW OR, 32-bit, end of program: o0 = G16 | 0xFF00. */
#define USSE_VBW_OR_G16 ((1ull << 62) | (2ull << 59) | (1ull << 50) | (1ull << 49) | (1ull << 48) | (3ull << 36) | \
                         (1ull << 35) | (1ull << 32) | (1ull << 30) | (2ull << 28) | (0x7Eull << 14) | (0x50ull << 7))

extern const SceGxmProgram gxp_color_f;

static uint8_t g_faceProgram[FACE_PROGRAM_MAX] __attribute__((aligned(16)));
static SceGxmFragmentProgram *g_faceFragment;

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

/* The color_f header, declared U32 x1, with its phase instruction and the VBW in place of its colour instruction. */
static bool build_face_program(void)
{
    const uint8_t *templateBytes = (const uint8_t *)&gxp_color_f;
    uint32_t templateSize = read32(templateBytes, 0x08);
    if (templateSize > FACE_PROGRAM_MAX)
    {
        return false;
    }
    memset(g_faceProgram, 0, sizeof(g_faceProgram));
    memcpy(g_faceProgram, templateBytes, templateSize);
    /* another binary GUID (the patcher may key on it) */
    write32(g_faceProgram, 0x0C, read32(g_faceProgram, 0x0C) ^ 0x0FACE000u);
    write32(g_faceProgram, 0x14, read32(g_faceProgram, 0x14) | GXP_FLAG_NATIVE_COLOR);
    uint32_t varyings = 0x2C + read32(g_faceProgram, 0x2C);
    g_faceProgram[varyings + 10] = GXP_PARAM_TYPE_U32;
    g_faceProgram[varyings + 11] = 1;
    uint32_t offset = TEMPLATE_CODE_OFFSET + 8 * (TEMPLATE_CODE_COUNT - 1);
    write32(g_faceProgram, offset, (uint32_t)USSE_VBW_OR_G16);
    write32(g_faceProgram, offset + 4, (uint32_t)(USSE_VBW_OR_G16 >> 32));
    return true;
}

/* Draws the program over the left half in one winding and the right half in the other (a negative width mirrors the
 * rectangle), with the cull mode; reads the middle pixel of each half. */
static void draw_halves(Offscreen *target, SceGxmCullMode cullMode, uint32_t *left, uint32_t *right)
{
    gfx_offscreen_begin(target);
    gfx_clear(FACE_BACKGROUND);
    gfx_set_blend(BLEND_NONE);
    sceGxmSetCullMode(gfx_context(), cullMode);
    gfx_draw_rect_with(g_faceFragment, 0, 0, FACE_SIZE / 2, FACE_SIZE);
    gfx_draw_rect_with(g_faceFragment, FACE_SIZE, 0, -(FACE_SIZE / 2), FACE_SIZE);
    sceGxmSetCullMode(gfx_context(), SCE_GXM_CULL_NONE);
    gfx_offscreen_end(target);
    *left = gfx_offscreen_word(target, FACE_SIZE / 4, FACE_SIZE / 2, 0);
    *right = gfx_offscreen_word(target, FACE_SIZE * 3 / 4, FACE_SIZE / 2, 0);
}

void test_graphics_face_run(void)
{
    static const char *const CHECKS[] = {"face_g16_cull_none", "face_g16_cull_cw", "face_g16_cull_ccw"};
    Offscreen target;
    bool created = gfx_offscreen_create(&target, FACE_SIZE, FACE_SIZE, false);
    if (created && g_faceFragment == NULL && build_face_program())
    {
        g_faceFragment = gfx_custom_fragment_program((const SceGxmProgram *)g_faceProgram, "face_g16",
                                                     SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    }
    if (!created || g_faceFragment == NULL)
    {
        for (size_t index = 0; index < ARRAY_COUNT(CHECKS); index++)
        {
            result_check(AREA, CHECKS[index], false, "target %d program %d", created, g_faceFragment != NULL);
        }
        if (created)
        {
            gfx_offscreen_destroy(&target);
        }
        return;
    }

    uint32_t left;
    uint32_t right;
    draw_halves(&target, SCE_GXM_CULL_NONE, &left, &right);
    result_check(AREA, CHECKS[0], left == FACE_NONE && right == FACE_NONE, "%08X %08X want %08X %08X",
                 (unsigned int)left, (unsigned int)right, (unsigned int)FACE_NONE, (unsigned int)FACE_NONE);

    uint32_t cwLeft;
    uint32_t cwRight;
    draw_halves(&target, SCE_GXM_CULL_CW, &cwLeft, &cwRight);
    uint32_t ccwLeft;
    uint32_t ccwRight;
    draw_halves(&target, SCE_GXM_CULL_CCW, &ccwLeft, &ccwRight);
    /* each mode keeps exactly one half, CW the front face and CCW the back face, and the two keep different halves */
    bool cwOk = (cwLeft == FACE_FRONT && cwRight == FACE_BACKGROUND) || (cwLeft == FACE_BACKGROUND && cwRight == FACE_FRONT);
    bool ccwOk = cwLeft == FACE_BACKGROUND ? ccwLeft == FACE_NONE && ccwRight == FACE_BACKGROUND
                                           : ccwLeft == FACE_BACKGROUND && ccwRight == FACE_NONE;
    result_check(AREA, CHECKS[1], cwOk, "%08X %08X want one %08X, one %08X", (unsigned int)cwLeft,
                 (unsigned int)cwRight, (unsigned int)FACE_FRONT, (unsigned int)FACE_BACKGROUND);
    result_check(AREA, CHECKS[2], cwOk && ccwOk, "%08X %08X want the other half %08X", (unsigned int)ccwLeft,
                 (unsigned int)ccwRight, (unsigned int)FACE_NONE);
    gfx_offscreen_destroy(&target);
}
