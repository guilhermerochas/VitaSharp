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
 * Then one vertex buffer of eight pages, a rectangle at the start of each page, drawn by a scene kicked into the front
 * buffer in each of six frames (each frame's draws run before the next kick, so an emulator can start from the geometry
 * it copied for an earlier one). Only the sixth page is rewritten (its rectangle red instead of green) before the last
 * scene, which first clears the band: what an emulator keeps of the geometry of an earlier held scene must be exactly
 * the pages the game did not write.
 *   held_partial_rewrite            the rewritten page's rectangle has its new colour (red)
 *   held_partial_rewrite_kept       the rectangles of the pages before and after it are drawn as they were (green)
 * Then one index buffer the test rewrites, over the vertices of two rectangles (the second one's
 * indices above the first one's): what an emulator finds about the indices at a kick must be what the scene draws.
 *   held_index_kept                 a held scene with the index buffer unchanged since earlier frames (green, left)
 *   held_index_rewritten            the next held scene, the indices rewritten before its kick (red, right)
 *   held_index_rewritten_after      a held scene whose indices are rewritten right after its kick draws the old ones (green)
 *   held_index_rewritten_thread     the next held scene, the indices rewritten before its kick by another thread, and the
 *                                   vertices they name rewritten right after the kick: drawn as they were at it (red)
 * Every scene here is clipped (region clip) to the 128x32 band of its checks: VitaSharp keeps a display-sized colour
 * buffer on the host GPU and writes back to memory only the small rectangles its draws can reach (up to 64x64 pixels,
 * as games read back luminance blocks), so a scene over the whole display would leave the checked pixels unread
 * (they stayed 0x00000000 on every build). The rectangles and the checks are inside the band: clipping changes no
 * check's colour.
 */
#include <string.h>

#include <psp2/kernel/threadmgr.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define HELD_VERTICES 6
/* the band of each part's checks: 128x32 pixels, tile aligned */
#define HELD_BAND_WIDTH 128
#define HELD_BAND_HEIGHT 32
/* held_partial_rewrite: pages of the vertex buffer, their size, and the page rewritten */
#define PARTIAL_PAGES 8
#define PARTIAL_PAGE_SIZE 4096
#define PARTIAL_REWRITTEN 5
/* frames with a held scene over the unchanged buffer before the rewrite */
#define PARTIAL_FRAMES 5
/* first vertex of the second rectangle of the index buffer's checks: 32 KB after the first one's, so that a copy of the
 * first one's vertices (an emulator may join ranges a few KB apart) does not hold it by chance */
#define SECOND_RECTANGLE 2048

static void sized_rect_vertices(ColorVertex *device, float x, float y, float size, uint32_t color)
{
    ColorVertex screen[HELD_VERTICES];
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

static void rect_vertices(ColorVertex *device, float x, float y, uint32_t color)
{
    sized_rect_vertices(device, x, y, 16.0f, color);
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

/* The vertices at the start of a page of the buffer. */
static ColorVertex *partial_page(ColorVertex *buffer, int page)
{
    return (ColorVertex *)((uint8_t *)buffer + page * PARTIAL_PAGE_SIZE);
}

/* A held scene drawing the rectangle of every page of the buffer. */
static void partial_scene(ColorVertex *buffer)
{
    gfx_front_scene_begin();
    clip_to_band(128);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    for (int page = 0; page < PARTIAL_PAGES; page++)
    {
        gfx_draw_color_buffer(partial_page(buffer, page), HELD_VERTICES, SCE_GXM_PRIMITIVE_TRIANGLES);
    }
    /* a texture in every frame, as in a game, outside the clipped band (VitaSharp looks for the written pages only in
     * frames that read a texture or a vertex buffer from memory) */
    gfx_draw_text(200.0f, 200.0f, 1, RGBA(255, 255, 255, 255), "held");
    gfx_front_scene_end();
}

static void partial_rewrite_run(void)
{
    SceUID uid;
    ColorVertex *buffer = (ColorVertex *)gfx_alloc_gpu(PARTIAL_PAGES * PARTIAL_PAGE_SIZE, false, &uid);
    if (buffer == NULL)
    {
        result_add(AREA, "held_partial_rewrite", RESULT_FAIL, "cannot allocate the vertex buffer");
        return;
    }
    gfx_frame_begin(RGBA(0, 0, 0, 255));
    gfx_frame_end();
    for (int page = 0; page < PARTIAL_PAGES; page++)
    {
        sized_rect_vertices(partial_page(buffer, page), 16.0f * page, 136.0f, 12.0f, RGBA(0, 255, 0, 255));
    }
    for (int frame = 0; frame < PARTIAL_FRAMES; frame++)
    {
        partial_scene(buffer);
        gfx_flip_away();
    }
    const volatile uint32_t *front = gfx_front_pixels();
    sized_rect_vertices(partial_page(buffer, PARTIAL_REWRITTEN), 16.0f * PARTIAL_REWRITTEN, 136.0f, 12.0f,
                        RGBA(255, 0, 0, 255));
    partial_scene(buffer);
    gfx_flip_away();

    check_pixel("held_partial_rewrite", front, 16 * PARTIAL_REWRITTEN + 6, 142, RGBA(255, 0, 0, 255));
    int wrong = 0;
    for (int page = 0; page < PARTIAL_PAGES; page++)
    {
        if (page != PARTIAL_REWRITTEN && front[142 * DISPLAY_STRIDE + 16 * page + 6] != RGBA(0, 255, 0, 255))
        {
            wrong++;
        }
    }
    result_check(AREA, "held_partial_rewrite_kept", wrong == 0, "%d of %d unchanged rectangles are not green", wrong,
                 PARTIAL_PAGES - 1);
    gfx_free_gpu(uid, buffer);
}

/* A held scene drawing three rows' worth of indices: the rectangle the index buffer selects. */
static void indexed_scene(const ColorVertex *vertices, const uint16_t *indices, bool clear, int bandTop)
{
    gfx_front_scene_begin();
    clip_to_band(bandTop);
    if (clear)
    {
        gfx_clear(RGBA(0, 0, 0, 255));
    }
    gfx_set_blend(BLEND_NONE);
    gfx_draw_color_indexed(vertices, indices, HELD_VERTICES, SCE_GXM_PRIMITIVE_TRIANGLES);
    /* a texture in every frame: see partial_scene */
    gfx_draw_text(200.0f, 200.0f, 1, RGBA(255, 255, 255, 255), "held");
    gfx_front_scene_end();
}

/* The index buffer selects the rectangle whose first vertex is given. */
static void select_rectangle(uint16_t *indices, int firstVertex)
{
    for (int index = 0; index < HELD_VERTICES; index++)
    {
        indices[index] = (uint16_t)(firstVertex + index);
    }
}

static int select_second_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    select_rectangle(*(uint16_t **)argument, SECOND_RECTANGLE);
    return 0;
}

/* The indices of the second rectangle, written by a thread of its own that has ended; false when it could not run. */
static bool select_second_on_thread(uint16_t *indices)
{
    SceUID thread = sceKernelCreateThread("vstest_indices", select_second_thread, 0x10000100, 16 * 1024, 0, 0, NULL);
    if (thread < 0)
    {
        return false;
    }
    bool ended = sceKernelStartThread(thread, sizeof(indices), &indices) >= 0 &&
                 sceKernelWaitThreadEnd(thread, NULL, NULL) >= 0;
    sceKernelDeleteThread(thread);
    return ended;
}

static void index_rewrite_run(void)
{
    SceUID vertexUid;
    SceUID indexUid;
    ColorVertex *vertices = (ColorVertex *)gfx_alloc_gpu((SECOND_RECTANGLE + HELD_VERTICES) * sizeof(ColorVertex), false,
                                                          &vertexUid);
    uint16_t *indices = (uint16_t *)gfx_alloc_gpu(HELD_VERTICES * sizeof(uint16_t), false, &indexUid);
    if (vertices == NULL || indices == NULL)
    {
        result_add(AREA, "held_index_kept", RESULT_FAIL, "cannot allocate the buffers");
        return;
    }
    gfx_frame_begin(RGBA(0, 0, 0, 255));
    gfx_frame_end();
    rect_vertices(vertices, 16.0f, 200.0f, RGBA(0, 255, 0, 255));
    rect_vertices(vertices + SECOND_RECTANGLE, 64.0f, 200.0f, RGBA(255, 0, 0, 255));
    select_rectangle(indices, 0);
    for (int frame = 0; frame < PARTIAL_FRAMES; frame++)
    {
        indexed_scene(vertices, indices, true, 192);
        gfx_flip_away();
    }
    const volatile uint32_t *front = gfx_front_pixels();
    indexed_scene(vertices, indices, true, 192);
    select_rectangle(indices, SECOND_RECTANGLE);
    indexed_scene(vertices, indices, false, 192);
    gfx_flip_away();
    check_pixel("held_index_kept", front, 24, 208, RGBA(0, 255, 0, 255));
    check_pixel("held_index_rewritten", front, 72, 208, RGBA(255, 0, 0, 255));

    /* the indices settle again, then change right after the kick */
    select_rectangle(indices, 0);
    for (int frame = 0; frame < PARTIAL_FRAMES; frame++)
    {
        indexed_scene(vertices, indices, true, 192);
        gfx_flip_away();
    }
    front = gfx_front_pixels();
    indexed_scene(vertices, indices, true, 192);
    select_rectangle(indices, SECOND_RECTANGLE);
    gfx_flip_away();
    uint32_t kept = front[208 * DISPLAY_STRIDE + 24];
    uint32_t other = front[208 * DISPLAY_STRIDE + 72];
    result_check(AREA, "held_index_rewritten_after", kept == RGBA(0, 255, 0, 255) && other == RGBA(0, 0, 0, 255),
                 "left 0x%08X (expected green), right 0x%08X (expected black)", (unsigned int)kept, (unsigned int)other);

    /* the indices settle once more, then another thread changes them between two kicks */
    select_rectangle(indices, 0);
    for (int frame = 0; frame < PARTIAL_FRAMES; frame++)
    {
        indexed_scene(vertices, indices, true, 192);
        gfx_flip_away();
    }
    front = gfx_front_pixels();
    indexed_scene(vertices, indices, true, 192);
    bool written = select_second_on_thread(indices);
    indexed_scene(vertices, indices, false, 192);
    /* after the kick: a scene that took the vertices of the old indices has to read these, and shows blue */
    rect_vertices(vertices + SECOND_RECTANGLE, 64.0f, 200.0f, RGBA(0, 0, 255, 255));
    gfx_flip_away();
    kept = front[208 * DISPLAY_STRIDE + 24];
    other = front[208 * DISPLAY_STRIDE + 72];
    result_check(AREA, "held_index_rewritten_thread",
                 written && kept == RGBA(0, 255, 0, 255) && other == RGBA(255, 0, 0, 255),
                 "thread %d, left 0x%08X (expected green), right 0x%08X (expected red)", written, (unsigned int)kept,
                 (unsigned int)other);
    gfx_free_gpu(indexUid, indices);
    gfx_free_gpu(vertexUid, vertices);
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

    partial_rewrite_run();
    index_rewrite_run();
}
