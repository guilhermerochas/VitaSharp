/*
 * The per-draw binding setters of libgxm, part of the gfx area.
 *
 * sceGxmSetVertexStream, sceGxmSetVertexUniformBuffer, sceGxmSetFragmentUniformBuffer and sceGxmSetFragmentTexture are
 * user code on the Vita, storing into the context (FIFA 13 calls them ~630 times a frame); on
 * the phone the emulator runs them as guest code too. Each draw must see the bindings set right
 * before it, and a refused call must return the same error and leave the binding alone:
 *   gxm_bindings_texture_first     a rectangle drawn with texture A (red) shows red
 *   gxm_bindings_texture_switched  the next rectangle, texture B (blue) bound between the draws, shows blue
 *   gxm_bindings_stream_switched   two colour rectangles from two vertex buffers bound between the draws: both drawn
 *   gxm_bindings_errors            index 16 / 14, NULL pointer and NULL context return INVALID_VALUE / INVALID_POINTER
 *   gxm_bindings_after_errors      a textured rectangle drawn after the refused calls is drawn as before them
 * Then sceGxmDrawPrecomputed with one precomputed fragment state and one precomputed draw, both rewritten once the GPU is
 * done with them (a game rewrites its states before each of its precomputed draws):
 *   gxm_bindings_precomputed_calls every call returned 0
 *   gxm_bindings_precomputed       the first scene's rectangle shows the state's texture (red)
 *   gxm_bindings_precomputed_set   the next scene, another texture and other vertices written into them, shows those (blue)
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define SIZE 64
#define ERROR_INVALID_VALUE 0x805B0003
#define ERROR_INVALID_POINTER 0x805B0004
/* 8x8 texels: a linear texture's rows are 8 texels apart, a narrower one would read past its own texels */
#define TEXELS 64

static void quad(TextureVertex *out, float x, float y)
{
    const float xs[6] = {x, x + 16.0f, x, x + 16.0f, x + 16.0f, x};
    const float ys[6] = {y, y, y + 16.0f, y, y + 16.0f, y + 16.0f};
    for (int index = 0; index < 6; index++)
    {
        out[index].x = xs[index];
        out[index].y = ys[index];
        out[index].z = 0.5f;
        out[index].u = 0.5f;
        out[index].v = 0.5f;
    }
}

static bool texture_of(SceGxmTexture *texture, uint32_t *memory, uint32_t color)
{
    for (int index = 0; index < TEXELS; index++)
    {
        memory[index] = color;
    }
    return sceGxmTextureInitLinear(texture, memory, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, 8, 8, 0) == 0;
}

static void check_pixel(const char *check, const Offscreen *target, int x, int y, uint32_t expected)
{
    uint32_t pixel = gfx_offscreen_pixel(target, x, y);
    result_check(AREA, check, pixel == expected, "pixel (%d,%d) 0x%08X, expected 0x%08X", x, y, (unsigned int)pixel,
                 (unsigned int)expected);
}

static int refused_calls(SceGxmContext *context, const SceGxmTexture *texture, const void *data)
{
    int wrong = 0;
    wrong += sceGxmSetVertexStream(context, 16, data) != (int)ERROR_INVALID_VALUE;
    wrong += sceGxmSetVertexStream(context, 0, NULL) != (int)ERROR_INVALID_POINTER;
    wrong += sceGxmSetVertexStream(NULL, 0, data) != (int)ERROR_INVALID_POINTER;
    wrong += sceGxmSetVertexUniformBuffer(context, 14, data) != (int)ERROR_INVALID_VALUE;
    wrong += sceGxmSetFragmentUniformBuffer(context, 0, NULL) != (int)ERROR_INVALID_POINTER;
    wrong += sceGxmSetFragmentTexture(context, 16, texture) != (int)ERROR_INVALID_VALUE;
    wrong += sceGxmSetFragmentTexture(context, 0, NULL) != (int)ERROR_INVALID_POINTER;
    return wrong;
}

/* Two scenes into the target (what it shows is kept), each drawing the one precomputed quad with its own texture and place. */
static void precomputed_rewritten(Offscreen *target, const SceGxmTexture *red, const SceGxmTexture *blue)
{
    PrecomputedQuad precomputed;
    TextureVertex vertices[6];
    const SceGxmTexture *textures[2] = {red, blue};
    bool ok = true;
    for (int scene = 0; scene < 2; scene++)
    {
        gfx_offscreen_begin(target);
        gfx_set_blend(BLEND_NONE);
        if (scene == 0)
        {
            ok = gfx_precomputed_quad_create(&precomputed);
        }
        quad(vertices, 16.0f * (float)scene, 48.0f);
        ok = ok && gfx_precomputed_quad_draw(&precomputed, vertices, textures[scene]);
        gfx_offscreen_end(target); /* sceGxmFinish: the GPU is done with the state */
    }
    gfx_precomputed_quad_free(&precomputed);
    result_check(AREA, "gxm_bindings_precomputed_calls", ok, "a precomputed state or draw call failed");
    check_pixel("gxm_bindings_precomputed", target, 8, 56, RGBA(255, 0, 0, 255));
    check_pixel("gxm_bindings_precomputed_set", target, 24, 56, RGBA(0, 0, 255, 255));
}

void test_graphics_bindings_run(void)
{
    Offscreen target;
    SceUID uid;
    uint32_t *memory = (uint32_t *)gfx_alloc_gpu(2 * TEXELS * sizeof(uint32_t), false, &uid);
    if (memory == NULL || !gfx_offscreen_create(&target, SIZE, SIZE, false))
    {
        result_add(AREA, "gxm_bindings_texture_first", RESULT_FAIL, "cannot allocate the target or the textures");
        if (memory != NULL)
        {
            gfx_free_gpu(uid, memory);
        }
        return;
    }

    SceGxmTexture red;
    SceGxmTexture blue;
    bool textures = texture_of(&red, memory, RGBA(255, 0, 0, 255)) && texture_of(&blue, memory + TEXELS, RGBA(0, 0, 255, 255));
    TextureVertex vertices[6];
    int wrong = 0;
    gfx_offscreen_begin(&target);
    gfx_reset_state();
    gfx_set_blend(BLEND_NONE);
    gfx_clear(RGBA(0, 0, 0, 255));
    quad(vertices, 0.0f, 0.0f);
    gfx_draw_textured(vertices, 6, SCE_GXM_PRIMITIVE_TRIANGLES, &red, false, 0);
    quad(vertices, 16.0f, 0.0f);
    gfx_draw_textured(vertices, 6, SCE_GXM_PRIMITIVE_TRIANGLES, &blue, false, 0);
    gfx_draw_rect(0.0f, 32.0f, 16.0f, 16.0f, RGBA(0, 255, 0, 255));
    gfx_draw_rect(16.0f, 32.0f, 16.0f, 16.0f, RGBA(255, 255, 0, 255));
    /* refused calls between draws, then one more textured draw */
    wrong = refused_calls(gfx_context(), &red, memory);
    quad(vertices, 32.0f, 0.0f);
    gfx_draw_textured(vertices, 6, SCE_GXM_PRIMITIVE_TRIANGLES, &blue, false, 0);
    gfx_offscreen_end(&target);

    if (!textures)
    {
        result_add(AREA, "gxm_bindings_texture_first", RESULT_FAIL, "sceGxmTextureInitLinear failed");
    }
    else
    {
        check_pixel("gxm_bindings_texture_first", &target, 8, 8, RGBA(255, 0, 0, 255));
        check_pixel("gxm_bindings_texture_switched", &target, 24, 8, RGBA(0, 0, 255, 255));
        check_pixel("gxm_bindings_after_errors", &target, 40, 8, RGBA(0, 0, 255, 255));
        precomputed_rewritten(&target, &red, &blue);
    }
    uint32_t left = gfx_offscreen_pixel(&target, 8, 40);
    uint32_t right = gfx_offscreen_pixel(&target, 24, 40);
    result_check(AREA, "gxm_bindings_stream_switched", left == RGBA(0, 255, 0, 255) && right == RGBA(255, 255, 0, 255),
                 "pixels 0x%08X 0x%08X, expected 0x%08X 0x%08X", (unsigned int)left, (unsigned int)right,
                 (unsigned int)RGBA(0, 255, 0, 255), (unsigned int)RGBA(255, 255, 0, 255));
    result_check(AREA, "gxm_bindings_errors", wrong == 0, "%d of 7 refused calls returned another value", wrong);
    gfx_offscreen_destroy(&target);
    gfx_free_gpu(uid, memory);
}
