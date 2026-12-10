/*
 * A depth/stencil surface rendered at two sizes, then force-loaded, part of the gfx area.
 *
 * The scene loads what the surface's memory holds: what the last scene that stored it left, whatever its size. In a
 * live session Injustice's 960x544 HUD scene loaded its depth/stencil surface after the 720x408 3D scene stored it,
 * and the health bars, names and timer were missing while the emulator gave the HUD scene the depth an earlier
 * 960x544 scene had left. Two offscreen targets, 64x64 and 64x32, share one S8D24 surface (stride 64), force-stored.
 * Cases (viewport z scale 0.5, offset 0.5: clip z -0.5 / 0 / 0.5 is depth 0.25 / 0.5 / 0.75):
 *   depth_forceload_newer_image  64x64 at depth 0.25, then 64x32 at 0.75, then the 64x64 target force-loads and
 *                                draws depth 0.5 with GREATER: the top 32 rows (what the 64x32 scene stored) keep the
 *                                first colour, the bottom rows (still 0.25) take the new colour
 *   depth_forceload_newest_kept  neighbour: the same two scenes, then the 64x32 target (the last one stored) force-loads
 *                                and draws with GREATER: its own 0.75 rejects it everywhere
 */
#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define DEPTHLOAD_WIDTH 64
#define DEPTHLOAD_FULL_HEIGHT 64
#define DEPTHLOAD_HALF_HEIGHT 32
#define DEPTHLOAD_FIRST RGBA(200, 40, 40, 255)
#define DEPTHLOAD_SECOND RGBA(40, 40, 200, 255)
#define DEPTHLOAD_THIRD RGBA(40, 200, 40, 255)

/* One scene into the target: the background colour, then a rectangle at clip z with the depth test and write given. */
static void draw_scene(Offscreen *target, uint32_t background, float z, SceGxmDepthFunc depthFunc, bool clear,
                       bool writeDepth, uint32_t color)
{
    SceGxmContext *context = gfx_context();
    gfx_offscreen_begin(target);
    if (clear)
    {
        gfx_clear(background);
    }
    gfx_set_blend(BLEND_NONE);
    sceGxmSetFrontDepthFunc(context, depthFunc);
    sceGxmSetBackDepthFunc(context, depthFunc);
    SceGxmDepthWriteMode write = writeDepth ? SCE_GXM_DEPTH_WRITE_ENABLED : SCE_GXM_DEPTH_WRITE_DISABLED;
    sceGxmSetFrontDepthWriteEnable(context, write);
    sceGxmSetBackDepthWriteEnable(context, write);
    gfx_draw_rect_z(0, 0, (float)target->width, (float)target->height, z, color);
    gfx_offscreen_end(target);
}

/* Scenes 1 and 2: the 64x64 target at depth 0.25, then the 64x32 one at 0.75, both stored, nothing loaded. */
static void render_both_sizes(Offscreen *full, Offscreen *half)
{
    sceGxmDepthStencilSurfaceSetForceLoadMode(&full->depthSurface, SCE_GXM_DEPTH_STENCIL_FORCE_LOAD_DISABLED);
    sceGxmDepthStencilSurfaceSetForceLoadMode(&half->depthSurface, SCE_GXM_DEPTH_STENCIL_FORCE_LOAD_DISABLED);
    draw_scene(full, 0, -0.5f, SCE_GXM_DEPTH_FUNC_ALWAYS, true, true, DEPTHLOAD_FIRST);
    draw_scene(half, 0, 0.5f, SCE_GXM_DEPTH_FUNC_ALWAYS, true, true, DEPTHLOAD_SECOND);
}

void test_graphics_depthload_run(void)
{
    Offscreen full;
    Offscreen half;
    bool fullCreated = gfx_offscreen_create(&full, DEPTHLOAD_WIDTH, DEPTHLOAD_FULL_HEIGHT, false);
    bool halfCreated = gfx_offscreen_create(&half, DEPTHLOAD_WIDTH, DEPTHLOAD_HALF_HEIGHT, false);
    if (!fullCreated || !halfCreated)
    {
        result_check(AREA, "depth_forceload_newer_image", false, "targets %d %d", fullCreated, halfCreated);
        result_check(AREA, "depth_forceload_newest_kept", false, "targets %d %d", fullCreated, halfCreated);
    }
    else
    {
        /* one depth/stencil surface (the 64x64 target's memory, stride 64) for both sizes, always stored */
        sceGxmDepthStencilSurfaceSetForceStoreMode(&full.depthSurface, SCE_GXM_DEPTH_STENCIL_FORCE_STORE_ENABLED);
        SceGxmDepthStencilSurface ownHalfSurface = half.depthSurface;
        half.depthSurface = full.depthSurface;

        render_both_sizes(&full, &half);
        sceGxmDepthStencilSurfaceSetForceLoadMode(&full.depthSurface, SCE_GXM_DEPTH_STENCIL_FORCE_LOAD_ENABLED);
        draw_scene(&full, 0, 0.0f, SCE_GXM_DEPTH_FUNC_GREATER, false, false, DEPTHLOAD_THIRD);
        uint32_t overlap = gfx_offscreen_pixel(&full, DEPTHLOAD_WIDTH / 2, DEPTHLOAD_HALF_HEIGHT / 2);
        uint32_t below = gfx_offscreen_pixel(&full, DEPTHLOAD_WIDTH / 2, DEPTHLOAD_HALF_HEIGHT + DEPTHLOAD_HALF_HEIGHT / 2);
        result_check(AREA, "depth_forceload_newer_image", overlap == DEPTHLOAD_FIRST && below == DEPTHLOAD_THIRD,
                     "overlap %08X want %08X (depth 0.75 loaded), below %08X want %08X (depth 0.25 kept)",
                     (unsigned int)overlap, (unsigned int)DEPTHLOAD_FIRST, (unsigned int)below,
                     (unsigned int)DEPTHLOAD_THIRD);

        render_both_sizes(&full, &half);
        sceGxmDepthStencilSurfaceSetForceLoadMode(&half.depthSurface, SCE_GXM_DEPTH_STENCIL_FORCE_LOAD_ENABLED);
        draw_scene(&half, 0, 0.0f, SCE_GXM_DEPTH_FUNC_GREATER, false, false, DEPTHLOAD_THIRD);
        uint32_t kept = gfx_offscreen_pixel(&half, DEPTHLOAD_WIDTH / 2, DEPTHLOAD_HALF_HEIGHT / 2);
        result_check(AREA, "depth_forceload_newest_kept", kept == DEPTHLOAD_SECOND,
                     "pixel %08X want %08X (depth 0.75 kept)", (unsigned int)kept, (unsigned int)DEPTHLOAD_SECOND);

        half.depthSurface = ownHalfSurface;
    }
    if (fullCreated)
    {
        gfx_offscreen_destroy(&full);
    }
    if (halfCreated)
    {
        gfx_offscreen_destroy(&half);
    }
}
