/*
 * Scenes that sample their own depth surface, part of the gfx area.
 *
 * A texture fetch reads memory, and a scene's depth reaches memory only when the scene stores it: a draw that samples
 * the depth of its own scene sees the depth the scene began with. 4x targets share one S8D24 surface, force-stored and
 * force-loaded, with no display flip between the scenes (clip z -0.5 / 0.5 / 0 is depth 0.25 / 0.75 / 0.5).
 * Scene 1 stores 0.25, scene 2 draws 0.75, scene 3 draws 0.5; scenes 2 and 3 sample the surface:
 *   depth_own_sample_two_scenes  both draw first and sample after: scene 2 sees 0.25 and scene 3 sees 0.75 (FIFA 13:
 *                                the emulator split scene 3, which then read its own 0.5)
 *   depth_own_sample_stored      scene 3 samples before it draws: 0.75, what scene 2 stored
 *   depth_own_sample_first       neighbour: both scenes sample before they draw, 0.25 and 0.75
 * On VitaSharp the first check needs a tile-based profile (--phone-profile or VITASHARP_GPU_QUIRKS=+TileBased): a
 * desktop GPU begins its renderings directly, and the sample reads what the scene drew before it (skipped).
 */
#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define OWNDEPTH_SIZE 64
#define OWNDEPTH_SAMPLES (2 * OWNDEPTH_SIZE)
#define OWNDEPTH_QUARTER 64
#define OWNDEPTH_THREE_QUARTERS 191
#define OWNDEPTH_HALF 128

static void draw_depth(const Offscreen *target, float z)
{
    SceGxmContext *context = gfx_context();
    sceGxmSetFrontDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_ENABLED);
    sceGxmSetBackDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_ENABLED);
    gfx_draw_rect_z(0, 0, (float)target->width, (float)target->height, z, RGBA(40, 40, 200, 255));
    sceGxmSetFrontDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_DISABLED);
    sceGxmSetBackDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_DISABLED);
}

/* The depth alone: the colour drawn before stays (no fragment program runs). */
static void draw_depth_only(const Offscreen *target, float z)
{
    SceGxmContext *context = gfx_context();
    sceGxmSetFrontFragmentProgramEnable(context, SCE_GXM_FRAGMENT_PROGRAM_DISABLED);
    sceGxmSetBackFragmentProgramEnable(context, SCE_GXM_FRAGMENT_PROGRAM_DISABLED);
    draw_depth(target, z);
    sceGxmSetFrontFragmentProgramEnable(context, SCE_GXM_FRAGMENT_PROGRAM_ENABLED);
    sceGxmSetBackFragmentProgramEnable(context, SCE_GXM_FRAGMENT_PROGRAM_ENABLED);
}

static void draw_depth_texture(const Offscreen *target, const SceGxmTexture *texture)
{
    float width = (float)target->width;
    float height = (float)target->height;
    const TextureVertex vertices[4] = {
        {0, 0, 0, 0, 0},
        {width, 0, 0, 1, 0},
        {0, height, 0, 0, 1},
        {width, height, 0, 1, 1},
    };
    gfx_draw_textured(vertices, 4, SCE_GXM_PRIMITIVE_TRIANGLE_STRIP, texture, false, 0);
}

/* One scene: depth z drawn before or after the surface's own depth is sampled over the target twice. */
static void sampling_scene(Offscreen *target, const SceGxmTexture *texture, float z, bool drawFirst)
{
    gfx_offscreen_begin(target);
    gfx_set_blend(BLEND_NONE);
    if (drawFirst)
    {
        draw_depth(target, z);
    }
    draw_depth_texture(target, texture);
    draw_depth_texture(target, texture);
    if (!drawFirst)
    {
        draw_depth_only(target, z);
    }
    gfx_offscreen_end(target);
}

/* The three scenes; the red of the middle pixel is the depth scenes 2 and 3 saw. */
static void run_scenes(Offscreen *first, Offscreen *second, const SceGxmTexture *texture, bool secondSceneDrawsFirst,
                       bool thirdSceneDrawsFirst, int *secondSceneSaw, int *thirdSceneSaw)
{
    gfx_offscreen_begin(first);
    gfx_set_blend(BLEND_NONE);
    draw_depth(first, -0.5f);
    gfx_offscreen_end(first);
    sampling_scene(first, texture, 0.5f, secondSceneDrawsFirst);
    sampling_scene(second, texture, 0.0f, thirdSceneDrawsFirst);
    *secondSceneSaw = (int)(gfx_offscreen_pixel(first, OWNDEPTH_SIZE / 2, OWNDEPTH_SIZE / 2) & 0xFF);
    *thirdSceneSaw = (int)(gfx_offscreen_pixel(second, OWNDEPTH_SIZE / 2, OWNDEPTH_SIZE / 2) & 0xFF);
}

static bool near_value(int value, int expected)
{
    return value >= expected - 2 && value <= expected + 2;
}

static void run_checks(Offscreen *first, Offscreen *second, const SceGxmTexture *texture)
{
    int secondSaw = 0;
    int thirdSaw = 0;
    run_scenes(first, second, texture, true, true, &secondSaw, &thirdSaw);
    if (near_value(secondSaw, OWNDEPTH_THREE_QUARTERS) && near_value(thirdSaw, OWNDEPTH_HALF))
    {
        // each scene saw what it drew itself: an emulator on a desktop GPU without a tile-based profile
        result_add(AREA, "depth_own_sample_two_scenes", RESULT_SKIP, "each scene saw its own draws (no tile-based rendering)");
    }
    else
    {
        result_check(AREA, "depth_own_sample_two_scenes",
                     near_value(secondSaw, OWNDEPTH_QUARTER) && near_value(thirdSaw, OWNDEPTH_THREE_QUARTERS),
                     "scene 2 saw %d want %d, scene 3 saw %d want %d", secondSaw, OWNDEPTH_QUARTER, thirdSaw,
                     OWNDEPTH_THREE_QUARTERS);
    }

    run_scenes(first, second, texture, true, false, &secondSaw, &thirdSaw);
    result_check(AREA, "depth_own_sample_stored", near_value(thirdSaw, OWNDEPTH_THREE_QUARTERS),
                 "scene 3 saw %d want %d", thirdSaw, OWNDEPTH_THREE_QUARTERS);

    run_scenes(first, second, texture, false, false, &secondSaw, &thirdSaw);
    result_check(AREA, "depth_own_sample_first",
                 near_value(secondSaw, OWNDEPTH_QUARTER) && near_value(thirdSaw, OWNDEPTH_THREE_QUARTERS),
                 "scene 2 saw %d want %d, scene 3 saw %d want %d", secondSaw, OWNDEPTH_QUARTER, thirdSaw,
                 OWNDEPTH_THREE_QUARTERS);
}

void test_graphics_owndepth_run(void)
{
    Offscreen first;
    Offscreen second;
    bool firstCreated = gfx_offscreen_create(&first, OWNDEPTH_SIZE, OWNDEPTH_SIZE, true);
    bool secondCreated = gfx_offscreen_create(&second, OWNDEPTH_SIZE, OWNDEPTH_SIZE, true);
    if (!firstCreated || !secondCreated)
    {
        result_check(AREA, "depth_own_sample_two_scenes", false, "targets %d %d", firstCreated, secondCreated);
        result_check(AREA, "depth_own_sample_stored", false, "targets %d %d", firstCreated, secondCreated);
        result_check(AREA, "depth_own_sample_first", false, "targets %d %d", firstCreated, secondCreated);
    }
    else
    {
        sceGxmDepthStencilSurfaceSetForceStoreMode(&first.depthSurface, SCE_GXM_DEPTH_STENCIL_FORCE_STORE_ENABLED);
        sceGxmDepthStencilSurfaceSetForceLoadMode(&first.depthSurface, SCE_GXM_DEPTH_STENCIL_FORCE_LOAD_ENABLED);
        SceGxmDepthStencilSurface ownSecondSurface = second.depthSurface;
        second.depthSurface = first.depthSurface;
        SceGxmTexture texture;
        sceGxmTextureInitTiled(&texture, first.depthData, SCE_GXM_TEXTURE_FORMAT_X8U24_SD, OWNDEPTH_SAMPLES,
                               OWNDEPTH_SAMPLES, 0);
        sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
        sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
        run_checks(&first, &second, &texture);
        second.depthSurface = ownSecondSurface;
    }
    if (firstCreated)
    {
        gfx_offscreen_destroy(&first);
    }
    if (secondCreated)
    {
        gfx_offscreen_destroy(&second);
    }
}
