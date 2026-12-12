/*
 * Scenes held behind the display, part of the gfx area.
 *
 * A scene into the colour buffer the display still shows waits for the flip away from it, but on the Vita only its
 * fragment phase waits: the vertex phase reads the indices and vertices when the scene ends (the kick), and the game
 * may rewrite them right after. FIFA 13 draws its stadium and players from static vertex buffers in such scenes, and
 * vita2d games (PSVitaAlive) reset their vertex pool every frame. Four scenes into the front buffer draw one
 * rectangle each from ONE vertex buffer the test keeps, then the display flips away and the pixels are read:
 *   held_static_geometry            kicks 1-3 with the buffer unchanged: the rectangle is drawn (green)
 *   held_rewritten_between_kicks    the buffer rewritten after kick 3, before kick 4: kick 4 draws the new one (red)
 *   held_rewritten_after_kick       the buffer rewritten after kick 4, before the flip: no scene draws it (stays black)
 * Then vita2d's frame: a held scene draws from a vertex pool, the next scene begins and only then rewrites the pool
 * (the GPU worker may make the held scene's copy after sceGxmEndScene returned, VITASHARP_GXM_KICK=worker: the next
 * sceGxmBeginScene waits for it):
 *   gxm_held_kick                   the held scene draws the pool as it was at its kick (green)
 *   gxm_held_kick_next_scene        the next scene draws the pool rewritten after its sceGxmBeginScene (red)
 * Every scene here is clipped (region clip) to the 128x32 band of its checks: VitaSharp keeps a display-sized colour
 * buffer on the host GPU and writes back to memory only the small rectangles its draws can reach (up to 64x64 pixels,
 * as games read back luminance blocks), so a scene over the whole display would leave the checked pixels unread
 * (they stayed 0x00000000 on every build). The rectangles and the checks are inside the band: clipping changes no
 * check's colour.
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define HELD_VERTICES 6
/* the band of each part's checks: 128x32 pixels, tile aligned */
#define HELD_BAND_WIDTH 128
#define HELD_BAND_HEIGHT 32

static void rect_vertices(ColorVertex *device, float x, float y, uint32_t color)
{
    ColorVertex screen[HELD_VERTICES];
    const float size = 16.0f;
    const float xs[HELD_VERTICES] = {x, x + size, x, x + size, x + size, x};
    const float ys[HELD_VERTICES] = {y, y, y + size, y, y + size, y + size};
    for (int index = 0; index < HELD_VERTICES; index++)
    {
        screen[index].x = xs[index];
        screen[index].y = ys[index];
        screen[index].z = 0.5f;
        screen[index].color = color;
    }
    gfx_color_vertices_to_device(device, screen, HELD_VERTICES);
}

/* Draws of the current scene clipped to the band of rows [bandTop, bandTop + HELD_BAND_HEIGHT). */
static void clip_to_band(int bandTop)
{
    sceGxmSetRegionClip(gfx_context(), SCE_GXM_REGION_CLIP_OUTSIDE, 0, bandTop, HELD_BAND_WIDTH - 1,
                        bandTop + HELD_BAND_HEIGHT - 1);
}

static void held_scene(const ColorVertex *vertices, bool clear, int bandTop)
{
    gfx_front_scene_begin();
    clip_to_band(bandTop);
    if (clear)
    {
        gfx_clear(RGBA(0, 0, 0, 255));
    }
    gfx_set_blend(BLEND_NONE);
    gfx_draw_color_buffer(vertices, HELD_VERTICES, SCE_GXM_PRIMITIVE_TRIANGLES);
    gfx_front_scene_end();
}

static void check_pixel(const char *check, const volatile uint32_t *pixels, int x, int y, uint32_t expected)
{
    uint32_t pixel = pixels[y * DISPLAY_STRIDE + x];
    result_check(AREA, check, pixel == expected, "pixel (%d,%d) 0x%08X, expected 0x%08X", x, y, (unsigned int)pixel,
                 (unsigned int)expected);
}

void test_graphics_held_run(void)
{
    SceUID uid;
    ColorVertex *vertices = (ColorVertex *)gfx_alloc_gpu(HELD_VERTICES * sizeof(ColorVertex), false, &uid);
    if (vertices == NULL)
    {
        result_add(AREA, "held_static_geometry", RESULT_FAIL, "cannot allocate the vertex buffer");
        return;
    }

    /* a frame on the display: the next scenes go into the buffer it shows */
    gfx_frame_begin(RGBA(0, 0, 0, 255));
    gfx_frame_end();
    const volatile uint32_t *front = gfx_front_pixels();

    /* the display's size is the current target's since gfx_frame_begin */
    rect_vertices(vertices, 16.0f, 16.0f, RGBA(0, 255, 0, 255));
    held_scene(vertices, true, 0);
    held_scene(vertices, false, 0);
    held_scene(vertices, false, 0);
    rect_vertices(vertices, 64.0f, 16.0f, RGBA(255, 0, 0, 255));
    held_scene(vertices, false, 0);
    rect_vertices(vertices, 112.0f, 16.0f, RGBA(0, 0, 255, 255));
    gfx_flip_away();

    check_pixel("held_static_geometry", front, 24, 24, RGBA(0, 255, 0, 255));
    check_pixel("held_rewritten_between_kicks", front, 72, 24, RGBA(255, 0, 0, 255));
    check_pixel("held_rewritten_after_kick", front, 120, 24, RGBA(0, 0, 0, 255));

    /* vita2d's frame: the held scene's pool is rewritten right after the next sceGxmBeginScene */
    gfx_frame_begin(RGBA(0, 0, 0, 255));
    gfx_frame_end();
    front = gfx_front_pixels();
    rect_vertices(vertices, 16.0f, 64.0f, RGBA(0, 255, 0, 255));
    held_scene(vertices, true, 64);
    gfx_front_scene_begin();
    clip_to_band(64);
    rect_vertices(vertices, 64.0f, 64.0f, RGBA(255, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    gfx_draw_color_buffer(vertices, HELD_VERTICES, SCE_GXM_PRIMITIVE_TRIANGLES);
    gfx_front_scene_end();
    gfx_flip_away();

    check_pixel("gxm_held_kick", front, 24, 72, RGBA(0, 255, 0, 255));
    check_pixel("gxm_held_kick_next_scene", front, 72, 72, RGBA(255, 0, 0, 255));
    gfx_free_gpu(uid, vertices);
}
