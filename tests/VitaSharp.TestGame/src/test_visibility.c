/*
 * GXM visibility tests read by the CPU, their own area ("visibility") so that the run can be repeated alone at another
 * internal resolution (build/testgame-run: TESTGAME_ONLY_AREAS, TESTGAME_RES_SCALE).
 *
 * Killzone Mercenary tests about 70 boxes a frame in 128x64 pixels of a 384x192 target. A box of one pixel may lie
 * between the pixel centres at 0.75x: it answered 0 there and 1 at 1x.
 *
 * Cases (three frames; the last one's answers count):
 *   visibility_one_pixel_set        16 boxes of one pixel, at every phase of a 4x4 block, answer "visible"
 *   visibility_one_pixel_increment  the same boxes count one pixel each
 *   visibility_large_box            neighbour: a 20x10 box is visible and counts 200 pixels
 *   visibility_hidden               neighbour: boxes of one pixel and a large one behind an occluder answer 0
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "visibility"
#define TARGET_WIDTH 384
#define TARGET_HEIGHT 192
#define TESTED_WIDTH 128
#define TESTED_HEIGHT 64
#define PHASES 4
#define SMALL_BOXES (PHASES * PHASES)
/* the first index of each group of boxes */
#define SHOWN_SMALL 0
#define HIDDEN_SMALL SMALL_BOXES
#define SHOWN_LARGE (SMALL_BOXES * 2)
#define HIDDEN_LARGE (SMALL_BOXES * 2 + 1)
#define BOXES (SMALL_BOXES * 2 + 2)
#define LARGE_WIDTH 20
#define LARGE_HEIGHT 10
#define OCCLUDER_X 64
#define OCCLUDER_WIDTH 32
/* each GPU core adds to its own part of the buffer */
#define GPU_CORES 4
#define STRIDE 256
#define FRAMES 3

static void draw_box(int index, int x, int y, int width, int height)
{
    sceGxmSetFrontVisibilityTestIndex(gfx_context(), (unsigned int)index);
    gfx_draw_rect_z((float)x, (float)y, (float)width, (float)height, 0.5f, RGBA(255, 255, 255, 255));
}

/* One scene of tests; answers holds the sum of the cores for each box. */
static void run_tests(Offscreen *target, uint32_t *buffer, SceGxmVisibilityTestOp operation, uint32_t *answers)
{
    SceGxmContext *context = gfx_context();
    memset(buffer, 0, STRIDE * GPU_CORES);
    sceGxmSetVisibilityBuffer(context, buffer, STRIDE);
    gfx_offscreen_begin(target);
    gfx_set_blend(BLEND_NONE);
    sceGxmSetRegionClip(context, SCE_GXM_REGION_CLIP_OUTSIDE, 0, 0, TESTED_WIDTH - 1, TESTED_HEIGHT - 1);
    sceGxmSetFrontDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_ENABLED);
    gfx_draw_rect_z(OCCLUDER_X, 0, OCCLUDER_WIDTH, TESTED_HEIGHT, -0.5f, RGBA(0, 0, 0, 255));
    sceGxmSetFrontDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_DISABLED);
    sceGxmSetFrontDepthFunc(context, SCE_GXM_DEPTH_FUNC_LESS_EQUAL);
    sceGxmSetFrontVisibilityTestOp(context, operation);
    sceGxmSetFrontVisibilityTestEnable(context, SCE_GXM_VISIBILITY_TEST_ENABLED);
    for (int box = 0; box < SMALL_BOXES; box++)
    {
        draw_box(SHOWN_SMALL + box, 40 + box % PHASES, 20 + box / PHASES, 1, 1);
        draw_box(HIDDEN_SMALL + box, 72 + box % PHASES, 20 + box / PHASES, 1, 1);
    }
    draw_box(SHOWN_LARGE, 8, 32, LARGE_WIDTH, LARGE_HEIGHT);
    draw_box(HIDDEN_LARGE, 70, 32, LARGE_WIDTH, LARGE_HEIGHT);
    sceGxmSetFrontVisibilityTestEnable(context, SCE_GXM_VISIBILITY_TEST_DISABLED);
    gfx_offscreen_end(target);

    for (int box = 0; box < BOXES; box++)
    {
        answers[box] = 0;
        for (int core = 0; core < GPU_CORES; core++)
        {
            answers[box] += ((const volatile uint32_t *)buffer)[core * STRIDE / 4 + box];
        }
    }
}

static int small_boxes_answering(const uint32_t *answers, int first, uint32_t want)
{
    int count = 0;
    for (int box = 0; box < SMALL_BOXES; box++)
    {
        count += answers[first + box] == want;
    }
    return count;
}

void test_visibility_run(void)
{
    Offscreen target;
    SceUID bufferUid;
    uint32_t *buffer = (uint32_t *)gfx_alloc_gpu(STRIDE * GPU_CORES, false, &bufferUid);
    if (buffer == NULL || !gfx_offscreen_create(&target, TARGET_WIDTH, TARGET_HEIGHT, false))
    {
        result_check(AREA, "visibility_one_pixel_set", false, "no target");
        return;
    }
    uint32_t set[BOXES];
    uint32_t counted[BOXES];
    for (int frame = 0; frame < FRAMES; frame++)
    {
        run_tests(&target, buffer, SCE_GXM_VISIBILITY_TEST_OP_SET, set);
        run_tests(&target, buffer, SCE_GXM_VISIBILITY_TEST_OP_INCREMENT, counted);
    }
    sceGxmSetVisibilityBuffer(gfx_context(), NULL, 0);

    int visible = SMALL_BOXES - small_boxes_answering(set, SHOWN_SMALL, 0);
    result_check(AREA, "visibility_one_pixel_set", visible == SMALL_BOXES, "%d of %d visible", visible, SMALL_BOXES);
    int exact = small_boxes_answering(counted, SHOWN_SMALL, 1);
    result_check(AREA, "visibility_one_pixel_increment", exact == SMALL_BOXES, "%d of %d count one pixel", exact,
                 SMALL_BOXES);
    result_check(AREA, "visibility_large_box",
                 set[SHOWN_LARGE] != 0 && counted[SHOWN_LARGE] == LARGE_WIDTH * LARGE_HEIGHT, "set %u, counted %u want %d",
                 (unsigned int)set[SHOWN_LARGE], (unsigned int)counted[SHOWN_LARGE], LARGE_WIDTH * LARGE_HEIGHT);
    int hiddenSet = small_boxes_answering(set, HIDDEN_SMALL, 0);
    int hiddenCounted = small_boxes_answering(counted, HIDDEN_SMALL, 0);
    result_check(AREA, "visibility_hidden",
                 hiddenSet == SMALL_BOXES && hiddenCounted == SMALL_BOXES && set[HIDDEN_LARGE] == 0
                     && counted[HIDDEN_LARGE] == 0,
                 "%d and %d of %d hidden, large box %u and %u", hiddenSet, hiddenCounted, SMALL_BOXES,
                 (unsigned int)set[HIDDEN_LARGE], (unsigned int)counted[HIDDEN_LARGE]);
    gfx_offscreen_destroy(&target);
    gfx_free_gpu(bufferUid, buffer);
}
