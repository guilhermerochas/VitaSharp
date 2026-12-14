/*
 * The light loop of a game that measures its own picture with the CPU, its own area ("exposure") so that the run can
 * be repeated alone at another internal resolution (build/testgame-run: TESTGAME_ONLY_AREAS, TESTGAME_RES_SCALE).
 *
 * Killzone Mercenary reduces its picture to 30x17 floats at (128, 162) of a 384x512 U8U8U8U8 target, one float per
 * pixel, reads them with the CPU and sets the exposure of the next frame from them. At 0.75x the right edge of that
 * block falls on half a pixel: its last column was never drawn, the CPU read the clear colour there (00 00 00 FF, the
 * float -1.7e38) and the game stayed dark.
 *
 * Cases (the "picture" is three parts of a known, dark luminance; four frames):
 *   exposure_block_values    every one of the 510 floats is the one drawn
 *   exposure_settles         the exposure is the one of the known luminance (0.5 % margin)
 *   exposure_next_frame      the picture drawn with that exposure has the expected brightness
 *   exposure_whole_pixels    neighbour: a 32x16 block at (128, 160), whose edges are whole pixels at 0.75x too
 */
#include <math.h>
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "exposure"
#define ATLAS_WIDTH 384
#define ATLAS_HEIGHT 512
#define CELL 64
#define PARTS 3
#define FRAMES 4
#define MIDDLE_GREY 0.18f
#define LOWEST_EXPOSURE 1.0f
#define HIGHEST_EXPOSURE 16.0f
#define MARGIN 0.005f

typedef struct Block
{
    int x;
    int y;
    int width;
    int height;
} Block;

static uint32_t float_bits(float value)
{
    uint32_t bits;
    memcpy(&bits, &value, sizeof(bits));
    return bits;
}

static float bits_float(uint32_t bits)
{
    float value;
    memcpy(&value, &bits, sizeof(value));
    return value;
}

/* A rectangle whose pixels hold the float's four bytes, with the region clip on its 64x64 cell. */
static void draw_value(int x, int y, int width, int height, float value)
{
    int cellX = x / CELL * CELL;
    int cellY = y / CELL * CELL;
    sceGxmSetRegionClip(gfx_context(), SCE_GXM_REGION_CLIP_OUTSIDE, cellX, cellY, cellX + CELL - 1, cellY + CELL - 1);
    gfx_draw_rect((float)x, (float)y, (float)width, (float)height, float_bits(value));
}

/* The luminance of each part of the block; returns how many of its values are not the ones drawn. */
static int read_block(const Offscreen *atlas, const Block *block, const float *luminance, double *average)
{
    int wrong = 0;
    double sum = 0;
    for (int row = 0; row < block->height; row++)
    {
        for (int column = 0; column < block->width; column++)
        {
            uint32_t bits = gfx_offscreen_word(atlas, block->x + column, block->y + row, 0);
            int part = column / (block->width / PARTS);
            if (part >= PARTS)
            {
                part = PARTS - 1;
            }
            if (bits != float_bits(luminance[part]))
            {
                wrong++;
            }
            sum += bits_float(bits);
        }
    }
    *average = sum / (block->width * block->height);
    return wrong;
}

static void draw_block(const Block *block, const float *luminance)
{
    int partWidth = block->width / PARTS;
    for (int part = 0; part < PARTS; part++)
    {
        int x = block->x + part * partWidth;
        int width = part == PARTS - 1 ? block->x + block->width - x : partWidth;
        draw_value(x, block->y, width, block->height, luminance[part]);
    }
}

void test_exposure_run(void)
{
    static const float LUMINANCE[PARTS] = {0.01f, 0.02f, 0.06f};
    static const Block HALF_PIXEL = {128, 162, 30, 17};
    static const Block WHOLE_PIXELS = {128, 160, 32, 16};
    Offscreen atlas;
    if (!gfx_offscreen_create(&atlas, ATLAS_WIDTH, ATLAS_HEIGHT, false))
    {
        result_check(AREA, "exposure_block_values", false, "no target");
        return;
    }
    float exposure = LOWEST_EXPOSURE;
    float shown = 0;
    int wrong = 0;
    double average = 0;
    for (int frame = 0; frame < FRAMES; frame++)
    {
        gfx_offscreen_begin(&atlas);
        gfx_clear(RGBA(0, 0, 0, 255));
        gfx_set_blend(BLEND_NONE);
        draw_block(&HALF_PIXEL, LUMINANCE);
        draw_value(0, 0, CELL, CELL, LUMINANCE[PARTS - 1] * exposure);
        gfx_offscreen_end(&atlas);
        wrong = read_block(&atlas, &HALF_PIXEL, LUMINANCE, &average);
        shown = bits_float(gfx_offscreen_word(&atlas, CELL / 2, CELL / 2, 0));
        exposure = LOWEST_EXPOSURE;
        if (average > 0)
        {
            exposure = fminf(fmaxf((float)(MIDDLE_GREY / average), LOWEST_EXPOSURE), HIGHEST_EXPOSURE);
        }
    }
    float expected = MIDDLE_GREY / ((LUMINANCE[0] + LUMINANCE[1] + LUMINANCE[2]) / PARTS);
    float expectedShown = LUMINANCE[PARTS - 1] * expected;
    result_check(AREA, "exposure_block_values", wrong == 0, "%d of %d values wrong, average %g", wrong,
                 HALF_PIXEL.width * HALF_PIXEL.height, average);
    result_check(AREA, "exposure_settles", fabsf(exposure - expected) <= expected * MARGIN, "exposure %g want %g",
                 (double)exposure, (double)expected);
    result_check(AREA, "exposure_next_frame", fabsf(shown - expectedShown) <= expectedShown * MARGIN, "shown %g want %g",
                 (double)shown, (double)expectedShown);

    gfx_offscreen_begin(&atlas);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    sceGxmSetRegionClip(gfx_context(), SCE_GXM_REGION_CLIP_OUTSIDE, CELL * 2, CELL * 2, CELL * 3 - 1, CELL * 3 - 1);
    gfx_draw_rect((float)WHOLE_PIXELS.x, (float)WHOLE_PIXELS.y, (float)WHOLE_PIXELS.width, (float)WHOLE_PIXELS.height,
                  float_bits(LUMINANCE[0]));
    gfx_offscreen_end(&atlas);
    static const float ONE_VALUE[PARTS] = {0.01f, 0.01f, 0.01f};
    wrong = read_block(&atlas, &WHOLE_PIXELS, ONE_VALUE, &average);
    result_check(AREA, "exposure_whole_pixels", wrong == 0, "%d of %d values wrong, average %g", wrong,
                 WHOLE_PIXELS.width * WHOLE_PIXELS.height, average);
    gfx_offscreen_destroy(&atlas);
}
