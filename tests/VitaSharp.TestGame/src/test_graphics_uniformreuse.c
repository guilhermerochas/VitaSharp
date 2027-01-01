/*
 * Draws of one scene that share some of their uniform buffers and not others, part of the gfx area.
 *
 * Killzone: Mercenary changes the detail level of a model over a few frames by drawing both levels one after the other
 * with the same programs, view and bone palette, each with its own instance buffer. VitaSharp makes one copy of the
 * buffers two such draws have in common, and once left the second draw without the buffers it keeps apart (4 KB or
 * more): the second level's matrices were zero and the body vanished during the change.
 *
 * The fragment program here declares three 8 KB buffers and shows the word at +8 of buffer 0 as the colour. Buffers 1
 * and 2 are the same for every draw of the scene; four rectangles are drawn from left to right:
 *   uniform_reuse_first          buffer 0 is A: 11 22 33 44
 *   uniform_reuse_second         only buffer 0 changes, to B: 55 66 77 88
 *   uniform_reuse_same           B again, nothing changes: the same colour
 *   uniform_reuse_back           buffer 0 is A again: the first colour
 *
 * Then a scene held behind the display (into the buffer it shows) draws HELD_DRAWS rectangles, each with a buffer 0 of
 * its own holding green, as FIFA 13's match draws ~600 models in a scene kicked before the display released its buffer.
 * Every buffer is rewritten to red right after the kick (sceGxmEndScene), before the flip: the scene must draw what the
 * buffers held at its kick. VitaSharp copies such a scene's buffers at the kick, and may share the copies between the
 * game's thread and the GPU worker waiting for the display (VITASHARP_GXM_HELD_SHARE=1); the first, a middle and the last
 * rectangle are read (different chunks of 32 draws):
 *   held_kick_many_draws_shared        every rectangle green
 *   held_kick_many_draws_shared_last   the last rectangle green too
 *
 * These results were not confirmed on a Vita yet.
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define TARGET_SIZE 32
#define RECTANGLE_WIDTH 8
#define BUFFER_COUNT 3u
#define BUFFER_BYTES 8192u
#define WORD_A 0x44332211u
#define WORD_B 0x88776655u
#define VARYINGS_OFFSET 0xA0u
#define PARAMETERS_OFFSET 0xC0u
#define PARAMETER_BYTES 16u
#define NAME_OFFSET 0xF0u
#define DESCRIPTORS_OFFSET 0x100u
#define DESCRIPTOR_BYTES 8u
#define CODE_OFFSET 0x120u
#define CODE_COUNT 2u
#define PROGRAM_BYTES (CODE_OFFSET + CODE_COUNT * 8u)
#define GXP_MAGIC 0x00505847u
#define GXP_FLAG_FRAGMENT 1u
#define GXP_PARAM_TYPE_F32 0u
#define GXP_CATEGORY_UNIFORM_BUFFER 4u
#define CHECK_COUNT 4
/* held_kick_many_draws_shared: draws of the held scene, 4x8-pixel rectangles in rows of 32 inside a 128x32 band */
#define HELD_DRAWS 96
#define HELD_COLUMNS 32
#define HELD_WIDTH 4
#define HELD_HEIGHT 8

static uint8_t g_program[PROGRAM_BYTES] __attribute__((aligned(16)));
static SceGxmFragmentProgram *g_fragment;

static void write32(uint8_t *bytes, uint32_t offset, uint32_t value)
{
    memcpy(bytes + offset, &value, sizeof(value));
}

/* The fragment program: the pointers to its three uniform buffers in sa0..sa2, an F32x4 colour. */
static bool build_program(void)
{
    /* VLDST r8 = [sa0 + 8]; VPCK.F32 pa0..pa3 = the bytes of r8 */
    static const uint64_t CODE[CODE_COUNT] = {0xE8270004A1000100ull, 0x400001BE001D8400ull};
    if (g_fragment != NULL)
    {
        return true;
    }
    uint8_t *bytes = g_program;
    memset(bytes, 0, sizeof(g_program));
    write32(bytes, 0x00, GXP_MAGIC);
    write32(bytes, 0x08, PROGRAM_BYTES);
    write32(bytes, 0x0C, 0x55524D00u); /* a binary GUID of its own */
    write32(bytes, 0x14, GXP_FLAG_FRAGMENT);
    write32(bytes, 0x24, BUFFER_COUNT);
    write32(bytes, 0x28, PARAMETERS_OFFSET - 0x28);
    write32(bytes, 0x2C, VARYINGS_OFFSET - 0x2C);
    bytes[0x30] = 4; /* primary registers */
    write32(bytes, 0x3C, CODE_COUNT);
    write32(bytes, 0x40, CODE_OFFSET - 0x40);
    write32(bytes, 0x78, BUFFER_COUNT);
    write32(bytes, 0x7C, DESCRIPTORS_OFFSET - 0x7C);
    bytes[VARYINGS_OFFSET + 10] = GXP_PARAM_TYPE_F32;
    bytes[VARYINGS_OFFSET + 11] = 4;
    memcpy(bytes + NAME_OFFSET, "buf", 4);
    for (uint32_t index = 0; index < BUFFER_COUNT; index++)
    {
        uint32_t parameter = PARAMETERS_OFFSET + index * PARAMETER_BYTES;
        write32(bytes, parameter, NAME_OFFSET - parameter);
        bytes[parameter + 4] = GXP_CATEGORY_UNIFORM_BUFFER;
        write32(bytes, parameter + 8, BUFFER_BYTES);
        write32(bytes, parameter + 12, index);
        /* the buffer's index, the secondary register of its pointer */
        write32(bytes, DESCRIPTORS_OFFSET + index * DESCRIPTOR_BYTES, index | (index << 16));
    }
    memcpy(bytes + CODE_OFFSET, CODE, sizeof(CODE));
    g_fragment = gfx_custom_fragment_program((const SceGxmProgram *)bytes, "uniform_reuse",
                                             SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    return g_fragment != NULL;
}

static void run_checks(Offscreen *target, uint8_t *memory, const char *const *checks)
{
    static const int INSTANCE_OF[CHECK_COUNT] = {0, 1, 1, 0};
    static const uint32_t EXPECTED[CHECK_COUNT] = {WORD_A, WORD_B, WORD_B, WORD_A};
    uint8_t *instances[2] = {memory, memory + BUFFER_BYTES};
    memset(memory, 0, 4 * BUFFER_BYTES);
    write32(instances[0], 8, WORD_A);
    write32(instances[1], 8, WORD_B);
    gfx_offscreen_begin(target);
    sceGxmSetFragmentUniformBuffer(gfx_context(), 1, memory + 2 * BUFFER_BYTES);
    sceGxmSetFragmentUniformBuffer(gfx_context(), 2, memory + 3 * BUFFER_BYTES);
    for (int index = 0; index < CHECK_COUNT; index++)
    {
        sceGxmSetFragmentUniformBuffer(gfx_context(), 0, instances[INSTANCE_OF[index]]);
        gfx_draw_rect_with(g_fragment, (float)(index * RECTANGLE_WIDTH), 0, RECTANGLE_WIDTH, TARGET_SIZE);
    }
    gfx_offscreen_end(target);
    for (int index = 0; index < CHECK_COUNT; index++)
    {
        int x = index * RECTANGLE_WIDTH + RECTANGLE_WIDTH / 2;
        uint32_t word = gfx_offscreen_word(target, x, TARGET_SIZE / 2, 0);
        result_check(AREA, checks[index], word == EXPECTED[index], "%08X want %08X", (unsigned int)word,
                     (unsigned int)EXPECTED[index]);
    }
}

/* The pixel of held draw `index`'s rectangle on the front buffer. */
static uint32_t held_pixel(const volatile uint32_t *front, int index)
{
    int x = (index % HELD_COLUMNS) * HELD_WIDTH + HELD_WIDTH / 2;
    int y = (index / HELD_COLUMNS) * HELD_HEIGHT + HELD_HEIGHT / 2;
    return front[y * DISPLAY_STRIDE + x];
}

static void run_held_checks(void)
{
    const uint32_t green = RGBA(0, 255, 0, 255);
    SceUID uid = -1;
    uint8_t *memory = (uint8_t *)gfx_alloc_gpu((HELD_DRAWS + 2) * BUFFER_BYTES, false, &uid);
    if (memory == NULL)
    {
        result_check(AREA, "held_kick_many_draws_shared", false, "cannot allocate the buffers");
        result_check(AREA, "held_kick_many_draws_shared_last", false, "cannot allocate the buffers");
        return;
    }
    memset(memory, 0, (HELD_DRAWS + 2) * BUFFER_BYTES);
    for (int index = 0; index < HELD_DRAWS; index++)
    {
        write32(memory + index * BUFFER_BYTES, 8, green);
    }

    /* a frame on the display: the next scene goes into the buffer it shows */
    gfx_frame_begin(RGBA(0, 0, 0, 255));
    gfx_frame_end();
    const volatile uint32_t *front = gfx_front_pixels();
    gfx_front_scene_begin();
    sceGxmSetRegionClip(gfx_context(), SCE_GXM_REGION_CLIP_OUTSIDE, 0, 0, HELD_COLUMNS * HELD_WIDTH - 1,
                        (HELD_DRAWS / HELD_COLUMNS) * HELD_HEIGHT - 1);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    sceGxmSetFragmentUniformBuffer(gfx_context(), 1, memory + HELD_DRAWS * BUFFER_BYTES);
    sceGxmSetFragmentUniformBuffer(gfx_context(), 2, memory + (HELD_DRAWS + 1) * BUFFER_BYTES);
    for (int index = 0; index < HELD_DRAWS; index++)
    {
        sceGxmSetFragmentUniformBuffer(gfx_context(), 0, memory + index * BUFFER_BYTES);
        gfx_draw_rect_with(g_fragment, (float)((index % HELD_COLUMNS) * HELD_WIDTH),
                           (float)((index / HELD_COLUMNS) * HELD_HEIGHT), HELD_WIDTH, HELD_HEIGHT);
    }
    gfx_front_scene_end();
    /* right after the kick: the next frame's contents */
    for (int index = 0; index < HELD_DRAWS; index++)
    {
        write32(memory + index * BUFFER_BYTES, 8, RGBA(255, 0, 0, 255));
    }
    gfx_flip_away();

    int wrong = 0;
    int firstWrong = -1;
    for (int index = 0; index < HELD_DRAWS - 1; index++)
    {
        if (held_pixel(front, index) != green)
        {
            wrong++;
            firstWrong = firstWrong < 0 ? index : firstWrong;
        }
    }
    result_check(AREA, "held_kick_many_draws_shared", wrong == 0, "%d of %d rectangles not green, first %d: %08X",
                 wrong, HELD_DRAWS - 1, firstWrong,
                 firstWrong < 0 ? (unsigned int)green : (unsigned int)held_pixel(front, firstWrong));
    uint32_t last = held_pixel(front, HELD_DRAWS - 1);
    result_check(AREA, "held_kick_many_draws_shared_last", last == green, "%08X want %08X", (unsigned int)last,
                 (unsigned int)green);
    gfx_free_gpu(uid, memory);
}

void test_graphics_uniformreuse_run(void)
{
    static const char *const CHECKS[CHECK_COUNT] = {"uniform_reuse_first", "uniform_reuse_second",
                                                    "uniform_reuse_same", "uniform_reuse_back"};
    Offscreen target;
    SceUID uid = -1;
    bool created = gfx_offscreen_create_format(&target, TARGET_SIZE, TARGET_SIZE, SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4);
    uint8_t *memory = (uint8_t *)gfx_alloc_gpu(4 * BUFFER_BYTES, false, &uid);
    if (created && memory != NULL && build_program())
    {
        run_checks(&target, memory, CHECKS);
        run_held_checks();
    }
    else
    {
        for (int index = 0; index < CHECK_COUNT; index++)
        {
            result_check(AREA, CHECKS[index], false, "target %d buffers %d program %d", created, memory != NULL,
                         g_fragment != NULL);
        }
        result_check(AREA, "held_kick_many_draws_shared", false, "no program");
        result_check(AREA, "held_kick_many_draws_shared_last", false, "no program");
    }
    if (memory != NULL)
    {
        gfx_free_gpu(uid, memory);
    }
    if (created)
    {
        gfx_offscreen_destroy(&target);
    }
}
