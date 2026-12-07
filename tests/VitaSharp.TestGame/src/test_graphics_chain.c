/*
 * Post-processing passes chained through regions of one target in one scene, part of the gfx area.
 *
 * Call of Duty: Black Ops Declassified's bloom draws a bright pass and four blur/reduce passes into regions of one
 * 1024x256 atlas inside one scene; each quad is placed by its vertices (the viewport and region clip cover the whole
 * atlas) and samples the region the previous pass just wrote. On the Vita every pass reads what the scene drew so far
 * there. A draw that samples the area it writes itself reads the content from the start of the scene (its tiles are
 * still on chip; Killzone Mercenary's environment map), and a draw kept to one half by its viewport reads the other
 * half as drawn so far (Croixleur Sigma's bloom). Target 64x64, columns of distinct colours, point sampling:
 *   chain_reads_earlier_pass    the right half samples the left half drawn earlier in the scene (Call of Duty)
 *   chain_own_area_scene_start  neighbour: the right half samples itself: the scene-start content (Killzone)
 *   chain_half_viewport         neighbour: a full quad through a right-half viewport samples a texture of the left half
 *                               only (Croixleur)
 *   chain_of_three_passes       quarters 0, 1, 2: each pass samples the quarter the previous one wrote
 * Every case runs three scenes: the first fills both halves from source A, the second samples the target (so the
 * emulator keeps its scene-start content from then on), the third does the case with source B.
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define CHAIN_SIZE 64

/* The target's left half as a texture of its own (linear strided), as Croixleur Sigma samples one half of its target. */
static SceGxmTexture g_leftHalf;

typedef enum ChainCase
{
    CHAIN_ELSEWHERE = 0,
    CHAIN_OWN_AREA,
    CHAIN_HALF_VIEWPORT,
    CHAIN_OF_THREE,
    CHAIN_CASE_COUNT
} ChainCase;

static const char *const CHAIN_CHECKS[CHAIN_CASE_COUNT] = {"chain_reads_earlier_pass", "chain_own_area_scene_start",
                                                           "chain_half_viewport", "chain_of_three_passes"};

static uint32_t column_color(int x, uint32_t seed)
{
    return 0xFF000000u | (((uint32_t)(x + 1) * seed) >> 8);
}

static bool column_texture(SceGxmTexture *texture, SceUID *uid, uint32_t **memory, uint32_t seed)
{
    uint32_t *data = (uint32_t *)gfx_alloc_gpu(CHAIN_SIZE * CHAIN_SIZE * 4, false, uid);
    *memory = data;
    if (data == NULL)
    {
        return false;
    }
    for (int y = 0; y < CHAIN_SIZE; y++)
    {
        for (int x = 0; x < CHAIN_SIZE; x++)
        {
            data[y * CHAIN_SIZE + x] = column_color(x, seed);
        }
    }
    sceGxmTextureInitLinear(texture, data, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, CHAIN_SIZE, CHAIN_SIZE, 0);
    sceGxmTextureSetMinFilter(texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(texture, SCE_GXM_TEXTURE_FILTER_POINT);
    return true;
}

/* A quad over clip x x0-x1 (all of y) with texture u u0-u1 (all of v), drawn by its vertices. */
static bool chain_quad(float x0, float x1, float u0, float u1, const SceGxmTexture *texture)
{
    const float corners[6][4] = {{x0, -1.0f, u0, 0.0f}, {x1, -1.0f, u1, 0.0f}, {x0, 1.0f, u0, 1.0f},
                                 {x1, -1.0f, u1, 0.0f}, {x1, 1.0f, u1, 1.0f},  {x0, 1.0f, u0, 1.0f}};
    float vertices[6 * 8];
    for (int index = 0; index < 6; index++)
    {
        float *vertex = &vertices[index * 8];
        vertex[0] = corners[index][0];
        vertex[1] = corners[index][1];
        vertex[2] = 0.5f;
        vertex[3] = 1.0f;
        vertex[4] = corners[index][2];
        vertex[5] = corners[index][3];
        vertex[6] = 0.0f;
        vertex[7] = 1.0f;
    }
    return gfx_draw_textured_clip(vertices, 6, texture);
}

static bool run_chain_case(Offscreen *target, ChainCase chainCase, const SceGxmTexture *first,
                           const SceGxmTexture *second, const SceGxmTexture *itself)
{
    bool drawn = true;
    /* scene 1: both halves hold source A's columns 0-31 */
    gfx_offscreen_begin(target);
    gfx_set_blend(BLEND_NONE);
    drawn = drawn && chain_quad(-1.0f, 0.0f, 0.0f, 0.5f, first);
    drawn = drawn && chain_quad(0.0f, 1.0f, 0.0f, 0.5f, first);
    gfx_offscreen_end(target);
    /* scene 2: the right half copies the left one (same columns): the target is sampled while it is rendered */
    gfx_offscreen_begin(target);
    gfx_set_blend(BLEND_NONE);
    drawn = drawn && chain_quad(0.0f, 1.0f, 0.0f, 0.5f, itself);
    gfx_offscreen_end(target);
    /* scene 3: the case, with source B */
    gfx_offscreen_begin(target);
    gfx_set_blend(BLEND_NONE);
    switch (chainCase)
    {
    case CHAIN_ELSEWHERE:
        drawn = drawn && chain_quad(-1.0f, 0.0f, 0.0f, 0.5f, second);
        drawn = drawn && chain_quad(0.0f, 1.0f, 0.0f, 0.5f, itself);
        break;
    case CHAIN_OWN_AREA:
        drawn = drawn && chain_quad(-1.0f, 0.0f, 0.0f, 0.5f, second);
        drawn = drawn && chain_quad(0.0f, 1.0f, 0.5f, 1.0f, itself);
        break;
    case CHAIN_HALF_VIEWPORT:
        drawn = drawn && chain_quad(-1.0f, 0.0f, 0.0f, 0.5f, second);
        sceGxmSetViewport(gfx_context(), CHAIN_SIZE * 0.75f, CHAIN_SIZE * 0.25f, CHAIN_SIZE * 0.5f, CHAIN_SIZE * -0.5f,
                          0.5f, 0.5f);
        drawn = drawn && chain_quad(-1.0f, 1.0f, 0.0f, 1.0f, &g_leftHalf);
        sceGxmSetViewport(gfx_context(), CHAIN_SIZE * 0.5f, CHAIN_SIZE * 0.5f, CHAIN_SIZE * 0.5f, CHAIN_SIZE * -0.5f,
                          0.5f, 0.5f);
        break;
    default:
        drawn = drawn && chain_quad(-1.0f, -0.5f, 0.0f, 0.25f, second);
        drawn = drawn && chain_quad(-0.5f, 0.0f, 0.0f, 0.25f, itself);
        drawn = drawn && chain_quad(0.0f, 0.5f, 0.25f, 0.5f, itself);
        break;
    }
    gfx_offscreen_end(target);
    return drawn;
}

static void check_chain_case(Offscreen *target, ChainCase chainCase, const SceGxmTexture *first,
                             const SceGxmTexture *second, const SceGxmTexture *itself)
{
    if (!run_chain_case(target, chainCase, first, second, itself))
    {
        result_check(AREA, CHAIN_CHECKS[chainCase], false, "pass-through vertex program not made");
        return;
    }
    int from = CHAIN_SIZE / 2;
    int to = chainCase == CHAIN_OF_THREE ? CHAIN_SIZE * 3 / 4 : CHAIN_SIZE;
    /* the own-area case reads the scene start (source A), every other one what this scene drew (source B) */
    uint32_t seed = chainCase == CHAIN_OWN_AREA ? 0x9E3779B9u : 0x85EBCA6Bu;
    int wrong = 0;
    int firstX = -1;
    int firstY = -1;
    for (int y = 0; y < CHAIN_SIZE; y++)
    {
        for (int x = from; x < to; x++)
        {
            if (gfx_offscreen_pixel(target, x, y) != column_color(x - from, seed))
            {
                if (wrong == 0)
                {
                    firstX = x;
                    firstY = y;
                }
                wrong++;
            }
        }
    }
    if (wrong == 0)
    {
        result_check(AREA, CHAIN_CHECKS[chainCase], true, "%d pixels", (to - from) * CHAIN_SIZE);
        return;
    }
    result_check(AREA, CHAIN_CHECKS[chainCase], false, "%d of %d differ; (%d,%d) = %08X want %08X", wrong,
                 (to - from) * CHAIN_SIZE, firstX, firstY, (unsigned int)gfx_offscreen_pixel(target, firstX, firstY),
                 (unsigned int)column_color(firstX - from, seed));
}

void test_graphics_chain_run(void)
{
    Offscreen target;
    SceGxmTexture first;
    SceGxmTexture second;
    SceUID firstUid = -1;
    SceUID secondUid = -1;
    uint32_t *firstData = NULL;
    uint32_t *secondData = NULL;
    bool created = gfx_offscreen_create(&target, CHAIN_SIZE, CHAIN_SIZE, false);
    bool sources = created && column_texture(&first, &firstUid, &firstData, 0x9E3779B9u) &&
                   column_texture(&second, &secondUid, &secondData, 0x85EBCA6Bu);
    if (!sources)
    {
        for (int index = 0; index < CHAIN_CASE_COUNT; index++)
        {
            result_check(AREA, CHAIN_CHECKS[index], false, "target %d sources %d", created, sources);
        }
    }
    else
    {
        SceGxmTexture itself;
        sceGxmTextureInitLinear(&itself, target.colorData, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, CHAIN_SIZE,
                                CHAIN_SIZE, 0);
        sceGxmTextureSetMinFilter(&itself, SCE_GXM_TEXTURE_FILTER_POINT);
        sceGxmTextureSetMagFilter(&itself, SCE_GXM_TEXTURE_FILTER_POINT);
        sceGxmTextureInitLinearStrided(&g_leftHalf, target.colorData, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR,
                                       CHAIN_SIZE / 2, CHAIN_SIZE, CHAIN_SIZE * 4);
        sceGxmTextureSetMinFilter(&g_leftHalf, SCE_GXM_TEXTURE_FILTER_POINT);
        sceGxmTextureSetMagFilter(&g_leftHalf, SCE_GXM_TEXTURE_FILTER_POINT);
        for (int index = 0; index < CHAIN_CASE_COUNT; index++)
        {
            check_chain_case(&target, (ChainCase)index, &first, &second, &itself);
        }
    }
    if (firstUid >= 0)
    {
        gfx_free_gpu(firstUid, firstData);
    }
    if (secondUid >= 0)
    {
        gfx_free_gpu(secondUid, secondData);
    }
    if (created)
    {
        gfx_offscreen_destroy(&target);
    }
}
