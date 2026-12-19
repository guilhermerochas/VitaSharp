/*
 * Texture reads that need a program of their own in VitaSharp, part of the gfx area.
 *
 *   read_target_as_bytes    an A8B8G8R8 target read as a U8 texture four times as wide, a byte of each pixel per texel
 *                           (above native internal resolution the emulator picks the byte in the shader:
 *                           TESTGAME_RES_SCALE=2)
 *   read_target_same_format neighbour: the same target read as an A8B8G8R8 texture
 *   point_coord_texture     a point whose texture coordinate is the point coordinate: the whole texture on the point
 *
 * The fragment program of the point is the precompiled vita2d texture_f program with the input of its texture read
 * changed from texture coordinate 0 to the point coordinate (no shader compiler is available to homebrew).
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define READ_SIZE 64
#define PIXEL_BYTES 4
#define POINT_TEXTURE_SIZE 16
#define POINT_PROGRAM_MAX 256
/* low bytes of the attribute word of texture_f's texture read */
#define READ_INPUT_OFFSET 0xAC
#define READ_INPUT_COORDINATE0 0xF900u
#define READ_INPUT_POINT 0xF400u

extern const SceGxmProgram gxp_texture_f;

static const uint32_t LEFT_COLOR = RGBA(10, 60, 130, 220);
static const uint32_t RIGHT_COLOR = RGBA(240, 25, 90, 170);

static uint8_t g_pointProgram[POINT_PROGRAM_MAX] __attribute__((aligned(16)));

/* The whole target covered by the whole texture. */
static bool draw_whole(const SceGxmTexture *texture)
{
    static const float vertices[3 * 8] = {
        -1.0f, 1.0f, 0.5f, 1.0f, 0.0f, 0.0f, 0.0f, 1.0f, /* top left */
        3.0f,  1.0f, 0.5f, 1.0f, 2.0f, 0.0f, 0.0f, 1.0f, /* right of the target */
        -1.0f, -3.0f, 0.5f, 1.0f, 0.0f, 2.0f, 0.0f, 1.0f, /* below it */
    };
    return gfx_draw_textured_clip(vertices, 3, texture);
}

static void point_sampled(SceGxmTexture *texture, const void *data, SceGxmTextureFormat format, int width, int height)
{
    sceGxmTextureInitLinear(texture, data, format, (unsigned int)width, (unsigned int)height, 0);
    sceGxmTextureSetMinFilter(texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(texture, SCE_GXM_TEXTURE_FILTER_POINT);
}

static uint32_t wanted_texel(int x, int texelsPerPixel)
{
    int pixel = x / texelsPerPixel;
    uint32_t color = pixel < READ_SIZE / 2 ? LEFT_COLOR : RIGHT_COLOR;
    return texelsPerPixel == 1 ? color : (color >> (8 * (x % texelsPerPixel))) & 0xFFu;
}

static void check_target_read(const char *check, SceGxmTextureFormat format, int texelsPerPixel)
{
    Offscreen source;
    Offscreen target;
    int width = READ_SIZE * texelsPerPixel;
    bool sourceMade = gfx_offscreen_create(&source, READ_SIZE, READ_SIZE, false);
    bool targetMade = gfx_offscreen_create(&target, width, READ_SIZE, false);
    if (sourceMade && targetMade)
    {
        gfx_offscreen_begin(&source);
        gfx_set_blend(BLEND_NONE);
        gfx_draw_rect(0.0f, 0.0f, READ_SIZE / 2, READ_SIZE, LEFT_COLOR);
        gfx_draw_rect(READ_SIZE / 2, 0.0f, READ_SIZE / 2, READ_SIZE, RIGHT_COLOR);
        gfx_offscreen_end(&source);
        SceGxmTexture texture;
        point_sampled(&texture, source.colorData, format, width, READ_SIZE);
        gfx_offscreen_begin(&target);
        gfx_set_blend(BLEND_NONE);
        bool drawn = draw_whole(&texture);
        gfx_offscreen_end(&target);

        uint32_t mask = texelsPerPixel == 1 ? 0xFFFFFFFFu : 0xFFu;
        int wrong = 0;
        int firstX = 0;
        int firstY = 0;
        for (int y = 0; y < READ_SIZE; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if ((gfx_offscreen_pixel(&target, x, y) & mask) != wanted_texel(x, texelsPerPixel))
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
        result_check(AREA, check, drawn && wrong == 0, "drawn %d, %d of %d texels differ; (%d,%d) = %08X want %08X", drawn,
                     wrong, width * READ_SIZE, firstX, firstY,
                     (unsigned int)(gfx_offscreen_pixel(&target, firstX, firstY) & mask),
                     (unsigned int)wanted_texel(firstX, texelsPerPixel));
    }
    else
    {
        result_check(AREA, check, false, "targets not made");
    }
    if (sourceMade)
    {
        gfx_offscreen_destroy(&source);
    }
    if (targetMade)
    {
        gfx_offscreen_destroy(&target);
    }
}

/* texture_f with its texture read at the point coordinate; NULL when the precompiled program is another one. */
static SceGxmFragmentProgram *point_fragment_program(void)
{
    static SceGxmFragmentProgram *fragment = NULL;
    if (fragment != NULL)
    {
        return fragment;
    }
    uint32_t size = sceGxmProgramGetSize(&gxp_texture_f);
    uint32_t input = 0;
    memcpy(&input, (const uint8_t *)&gxp_texture_f + READ_INPUT_OFFSET, sizeof(input));
    if (size > sizeof(g_pointProgram) || input != READ_INPUT_COORDINATE0)
    {
        return NULL;
    }
    memcpy(g_pointProgram, &gxp_texture_f, size);
    input = READ_INPUT_POINT;
    memcpy(g_pointProgram + READ_INPUT_OFFSET, &input, sizeof(input));
    g_pointProgram[0x0C] ^= 0x5A; /* another binary GUID: the patcher may key on it */
    fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_pointProgram, "point_coord_f",
                                           SCE_GXM_OUTPUT_REGISTER_FORMAT_UCHAR4);
    return fragment;
}

static void check_point_coordinate(void)
{
    static const char *const CHECK = "point_coord_texture";
    static const uint32_t QUADRANTS[4] = {RGBA(255, 0, 0, 255), RGBA(0, 255, 0, 255), RGBA(0, 0, 255, 255),
                                          RGBA(255, 255, 0, 255)};
    /* 16 pixels wide around (48, 16): the size is the vertex's x, so w puts it at x 0.5, y 0.5 */
    static const float point[4] = {16.0f, 16.0f, 16.0f, 32.0f};
    static const int samples[4][2] = {{45, 13}, {51, 13}, {45, 19}, {51, 19}};
    SceUID uid = -1;
    uint32_t *data = (uint32_t *)gfx_alloc_gpu(POINT_TEXTURE_SIZE * POINT_TEXTURE_SIZE * 4, false, &uid);
    SceGxmFragmentProgram *fragment = point_fragment_program();
    Offscreen target;
    bool created = gfx_offscreen_create(&target, READ_SIZE, READ_SIZE, false);
    if (data != NULL && fragment != NULL && created)
    {
        for (int y = 0; y < POINT_TEXTURE_SIZE; y++)
        {
            for (int x = 0; x < POINT_TEXTURE_SIZE; x++)
            {
                data[y * POINT_TEXTURE_SIZE + x] =
                    QUADRANTS[(y >= POINT_TEXTURE_SIZE / 2 ? 2 : 0) + (x >= POINT_TEXTURE_SIZE / 2 ? 1 : 0)];
            }
        }
        SceGxmTexture texture;
        point_sampled(&texture, data, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, POINT_TEXTURE_SIZE, POINT_TEXTURE_SIZE);
        gfx_offscreen_begin(&target);
        gfx_clear(RGBA(0, 0, 0, 255));
        bool drawn = gfx_draw_points_with(fragment, point, 1, &texture);
        gfx_offscreen_end(&target);
        uint32_t pixels[4];
        bool pass = drawn;
        for (int quadrant = 0; quadrant < 4; quadrant++)
        {
            pixels[quadrant] = gfx_offscreen_pixel(&target, samples[quadrant][0], samples[quadrant][1]);
            pass = pass && pixels[quadrant] == QUADRANTS[quadrant];
        }
        uint32_t outside = gfx_offscreen_pixel(&target, 16, 48);
        pass = pass && outside == RGBA(0, 0, 0, 255);
        result_check(AREA, CHECK, pass, "drawn %d: TL %08X TR %08X BL %08X BR %08X outside %08X", drawn,
                     (unsigned int)pixels[0], (unsigned int)pixels[1], (unsigned int)pixels[2], (unsigned int)pixels[3],
                     (unsigned int)outside);
    }
    else
    {
        result_check(AREA, CHECK, false, "texture %d program %d target %d", data != NULL, fragment != NULL, created);
    }
    if (created)
    {
        gfx_offscreen_destroy(&target);
    }
    if (data != NULL)
    {
        gfx_free_gpu(uid, data);
    }
}

void test_graphics_reads_run(void)
{
    check_target_read("read_target_as_bytes", SCE_GXM_TEXTURE_FORMAT_U8_RRRR, PIXEL_BYTES);
    check_target_read("read_target_same_format", SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, 1);
    check_point_coordinate();
}
