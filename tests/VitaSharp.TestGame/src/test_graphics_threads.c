/*
 * Scenes recorded by three threads in turns, part of the gfx area.
 *
 * A game's job system may record each scene on a different thread (Killzone Mercenary's render job runs on whichever
 * job thread takes it): the GXM context is the same one, used by one thread at a time, and the scenes reach the GPU in
 * the order they were ended, whatever thread and core ended them. Three threads, each on a core of its own, pass a
 * token (one semaphore each) around; the one that has it records the next scene into one offscreen target, and the
 * last of every round also queues a display frame. Nothing waits for the GPU until every scene was recorded.
 * The target keeps the pixels a scene does not draw, so it holds the history of the scenes. Scene n of 48 draws:
 *   top band       only its own column: a column without its scene's colour is a scene that was lost
 *   middle band    from its own column to the right edge: each column keeps the colour of the last scene that drew it,
 *                  which is scene n only when the scenes ran in order
 *   bottom band    one added to the red of the whole band: the sum is the number of scenes that ran
 * Checks:
 *   gxm_threads_recorded       every scene began and ended on its thread without an error
 *   gxm_threads_no_scene_lost  the top band
 *   gxm_threads_order          the middle band
 *   gxm_threads_once           the bottom band
 * Each scene has its own vertices: they are never written again, since the GPU may still read them when the next
 * scene is recorded.
 */
#include <string.h>

#include <psp2/kernel/cpu.h>
#include <psp2/kernel/threadmgr.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define RECORDERS 3
#define ROUNDS 16
#define SCENES (RECORDERS * ROUNDS)
/* pixels; a column of 4 stays whole at three quarters of the resolution */
#define COLUMN_WIDTH 4
#define BAND_HEIGHT 16
#define TARGET_WIDTH (SCENES * COLUMN_WIDTH)
#define TARGET_HEIGHT (3 * BAND_HEIGHT)
#define RECT_VERTICES 6
/* the first scene clears the target with one more rectangle */
#define SCENE_RECTS 4
#define SCENE_VERTICES (SCENE_RECTS * RECT_VERTICES)
#define RECORDER_PRIORITY 0x10000100
#define RECORDER_STACK (64 * 1024)
/* how long a thread waits for its turn, and the run for a thread's end (guest time): far past a busy host's */
#define TURN_TIMEOUT_US 30000000
#define END_TIMEOUT_US 60000000

static Offscreen g_target;
static ColorVertex *g_vertices;
static SceUID g_turns[RECORDERS];
/* written by the thread whose turn it is, read after the threads ended */
static int g_nextScene;
static int g_recorded[RECORDERS];
static int g_firstError;

/* Scenes' colours differ by at least 5 in red and green; blue tells the thread. */
static uint32_t scene_color(int scene)
{
    return RGBA(10 + 5 * scene, 250 - 5 * scene, 60 * (scene % RECORDERS), 255);
}

static bool near_color(uint32_t pixel, uint32_t expected)
{
    int red = COLOR_R(pixel) - COLOR_R(expected);
    int green = COLOR_G(pixel) - COLOR_G(expected);
    int blue = COLOR_B(pixel) - COLOR_B(expected);
    return red >= -1 && red <= 1 && green >= -1 && green <= 1 && blue >= -1 && blue <= 1;
}

/* Draws a rectangle (pixels) from the vertices at `device`, which no other draw uses. */
static void draw_rect(ColorVertex *device, float left, float top, float right, float bottom, BlendMode blend,
                      uint32_t color)
{
    ColorVertex screen[RECT_VERTICES];
    const float xs[RECT_VERTICES] = {left, right, left, right, right, left};
    const float ys[RECT_VERTICES] = {top, top, bottom, top, bottom, bottom};
    for (int index = 0; index < RECT_VERTICES; index++)
    {
        screen[index].x = xs[index];
        screen[index].y = ys[index];
        screen[index].z = 0.5f;
        screen[index].color = color;
    }
    gfx_color_vertices_to_device(device, screen, RECT_VERTICES);
    gfx_set_blend(blend);
    gfx_draw_color_buffer(device, RECT_VERTICES, SCE_GXM_PRIMITIVE_TRIANGLES);
}

/* Records one scene; the result of sceGxmEndScene, which refuses the call when the scene did not begin. */
static int record_scene(int scene)
{
    ColorVertex *vertices = g_vertices + scene * SCENE_VERTICES;
    float column = (float)(scene * COLUMN_WIDTH);
    gfx_offscreen_begin(&g_target);
    if (scene == 0)
    {
        draw_rect(vertices + 3 * RECT_VERTICES, 0.0f, 0.0f, TARGET_WIDTH, TARGET_HEIGHT, BLEND_NONE,
                  RGBA(0, 0, 0, 255));
    }
    draw_rect(vertices, column, 0.0f, column + COLUMN_WIDTH, BAND_HEIGHT, BLEND_NONE, scene_color(scene));
    draw_rect(vertices + RECT_VERTICES, column, BAND_HEIGHT, TARGET_WIDTH, 2 * BAND_HEIGHT, BLEND_NONE,
              scene_color(scene));
    draw_rect(vertices + 2 * RECT_VERTICES, 0.0f, 2 * BAND_HEIGHT, TARGET_WIDTH, 3 * BAND_HEIGHT, BLEND_ADD,
              RGBA(1, 0, 0, 0));
    /* not gfx_offscreen_end: it waits for the GPU */
    return sceGxmEndScene(gfx_context(), NULL, NULL);
}

static int recorder_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    int self = *(int *)argument;
    for (int round = 0; round < ROUNDS; round++)
    {
        SceUInt timeout = TURN_TIMEOUT_US;
        int result = sceKernelWaitSema(g_turns[self], 1, &timeout);
        if (result < 0)
        {
            return result; /* the threads after this one give up at their own timeout */
        }
        result = record_scene(g_nextScene);
        g_nextScene++;
        if (result >= 0)
        {
            g_recorded[self]++;
        }
        else if (g_firstError == 0)
        {
            g_firstError = result;
        }
        if (self == RECORDERS - 1)
        {
            gfx_frame_begin(RGBA(0, 0, 0, 255));
            gfx_frame_end_queued();
        }
        sceKernelSignalSema(g_turns[(self + 1) % RECORDERS], 1);
    }
    return 0;
}

/* Runs the three threads to their end; false when one could not be made or did not end. */
static bool run_recorders(void)
{
    static const int cores[RECORDERS] = {SCE_KERNEL_CPU_MASK_USER_0, SCE_KERNEL_CPU_MASK_USER_1,
                                         SCE_KERNEL_CPU_MASK_USER_2};
    SceUID threads[RECORDERS];
    bool complete = true;
    for (int index = 0; index < RECORDERS; index++)
    {
        g_turns[index] = sceKernelCreateSema("vstest_turn", 0, 0, 1, NULL);
        threads[index] = sceKernelCreateThread("vstest_recorder", recorder_thread, RECORDER_PRIORITY, RECORDER_STACK,
                                               0, cores[index], NULL);
        complete = complete && g_turns[index] >= 0 && threads[index] >= 0;
    }
    bool started = complete;
    for (int index = 0; index < RECORDERS && started; index++)
    {
        sceKernelStartThread(threads[index], sizeof(index), &index);
    }
    if (started)
    {
        sceKernelSignalSema(g_turns[0], 1);
    }
    for (int index = 0; index < RECORDERS; index++)
    {
        if (started)
        {
            int status = -1;
            SceUInt timeout = END_TIMEOUT_US;
            int result = sceKernelWaitThreadEnd(threads[index], &status, &timeout);
            complete = complete && result >= 0 && status == 0;
        }
        if (threads[index] >= 0)
        {
            sceKernelDeleteThread(threads[index]);
        }
    }
    for (int index = 0; index < RECORDERS; index++)
    {
        if (g_turns[index] >= 0)
        {
            sceKernelDeleteSema(g_turns[index]);
        }
    }
    return complete;
}

/* Checks the middle pixel of each scene's column in the band at `top`. */
static void check_columns(const char *check, int top)
{
    int wrong = 0;
    int first = -1;
    uint32_t found = 0;
    for (int scene = 0; scene < SCENES; scene++)
    {
        uint32_t pixel = gfx_offscreen_pixel(&g_target, scene * COLUMN_WIDTH + COLUMN_WIDTH / 2, top + BAND_HEIGHT / 2);
        if (near_color(pixel, scene_color(scene)))
        {
            continue;
        }
        if (first < 0)
        {
            first = scene;
            found = pixel;
        }
        wrong++;
    }
    result_check(AREA, check, wrong == 0, "%d of %d scenes wrong, first %d: 0x%08X", wrong, SCENES, first,
                 (unsigned int)found);
}

void test_graphics_threads_run(void)
{
    g_nextScene = 0;
    g_firstError = 0;
    memset(g_recorded, 0, sizeof(g_recorded));
    SceUID uid = -1;
    g_vertices = (ColorVertex *)gfx_alloc_gpu(SCENES * SCENE_VERTICES * sizeof(ColorVertex), false, &uid);
    bool created = gfx_offscreen_create(&g_target, TARGET_WIDTH, TARGET_HEIGHT, false);
    if (g_vertices == NULL || !created)
    {
        result_add(AREA, "gxm_threads_recorded", RESULT_FAIL, "cannot make the target or the vertices");
    }
    else
    {
        bool complete = run_recorders();
        sceGxmFinish(gfx_context());
        result_check(AREA, "gxm_threads_recorded",
                     complete && g_recorded[0] == ROUNDS && g_recorded[1] == ROUNDS && g_recorded[2] == ROUNDS,
                     "threads ended %d, scenes %d + %d + %d of %d each, first error 0x%08X", complete, g_recorded[0],
                     g_recorded[1], g_recorded[2], ROUNDS, (unsigned int)g_firstError);
        check_columns("gxm_threads_no_scene_lost", 0);
        check_columns("gxm_threads_order", BAND_HEIGHT);
        uint32_t sum = gfx_offscreen_pixel(&g_target, TARGET_WIDTH / 2, 2 * BAND_HEIGHT + BAND_HEIGHT / 2);
        result_check(AREA, "gxm_threads_once", COLOR_R(sum) == SCENES, "%d scenes added one, expected %d",
                     COLOR_R(sum), SCENES);
    }
    gfx_offscreen_destroy(&g_target);
    gfx_free_gpu(uid, g_vertices);
    g_vertices = NULL;
}
