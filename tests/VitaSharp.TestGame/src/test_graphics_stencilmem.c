/*
 * A stencil plane written by a fragment program and force-loaded by the next scene, part of the gfx area.
 *
 * The S8 plane of a depth/stencil surface is plain memory: a program can store one byte per pixel there (USSE VLDST
 * stores through a uniform buffer pointer) and the next scene that loads the surface
 * (SCE_GXM_DEPTH_STENCIL_FORCE_LOAD) tests those values. Killzone Mercenary classifies its pixels this way and draws
 * its light shafts with one full-screen quad per class; when the stores did not reach the stencil only class 0 drew.
 *
 * Cases (a 64x64 target and a linear S8 plane; rows 0-31 get the value 1, rows 32-63 the value 2; the loading scene
 * draws one rectangle per value with the stencil function EQUAL):
 *   stencilmem_class1        the upper half shows the rectangle of value 1
 *   stencilmem_class2        the lower half shows the rectangle of value 2
 *   stencilmem_class0_none   neighbour: the rectangle of value 0, drawn last, shows nowhere
 *   stencilmem_reload        a second loading scene, without new stores, reads what the first one stored back
 *   stencilmem_fill_band     sceGxmTransferFill writes 0 into rows 48-63 after new stores: they show value 0
 *   stencilmem_fill_keeps    neighbour: the rows above the transfer's keep the stores
 *
 * The storing programs are built here: a uniform buffer "buf" (pointer in sa0) and 128 INT8 stores of an immediate.
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define PLANE_SIDE 64
#define PLANE_BYTES (PLANE_SIDE * PLANE_SIDE)
/* buffers of this size are read and written in place by the emulator, not copied per draw */
#define STORE_BUFFER_BYTES 0x40000u
#define STORES_PER_PROGRAM 128u
#define STORE_PROGRAM_CODE 0x100u
#define STORE_PROGRAM_BYTES (STORE_PROGRAM_CODE + STORES_PER_PROGRAM * 8u)
#define GXP_MAGIC 0x00505847u
#define GXP_FLAG_FRAGMENT 1u
#define GXP_PARAM_TYPE_F32 0u
#define GXP_CATEGORY_UNIFORM_BUFFER 4u
/* VLDST store, INT8, of an immediate at sa0 + index: the index at bit 7, the value at bit 0 */
#define STORE_BYTE_IMMEDIATE 0xF0270024A0000000ull
#define CHECK_COUNT 6
#define FILL_ROWS 16

typedef struct StoreProgram
{
    uint8_t bytes[STORE_PROGRAM_BYTES] __attribute__((aligned(16)));
    SceGxmFragmentProgram *fragment;
} StoreProgram;

static StoreProgram g_storeOne;
static StoreProgram g_storeTwo;

static void write32(uint8_t *bytes, uint32_t offset, uint32_t value)
{
    bytes[offset] = (uint8_t)value;
    bytes[offset + 1] = (uint8_t)(value >> 8);
    bytes[offset + 2] = (uint8_t)(value >> 16);
    bytes[offset + 3] = (uint8_t)(value >> 24);
}

/* A fragment program with one uniform buffer that stores "value" into its first 128 bytes. */
static void build_store_program(StoreProgram *program, uint32_t value)
{
    uint8_t *bytes = program->bytes;
    memset(bytes, 0, sizeof(program->bytes));
    write32(bytes, 0x00, GXP_MAGIC);
    write32(bytes, 0x08, STORE_PROGRAM_BYTES);
    write32(bytes, 0x0C, 0x53544D00u + value); /* a different binary GUID per program */
    write32(bytes, 0x14, GXP_FLAG_FRAGMENT);
    write32(bytes, 0x24, 1);           /* one parameter */
    write32(bytes, 0x28, 0xC0 - 0x28); /* the parameters */
    write32(bytes, 0x2C, 0xA0 - 0x2C); /* the varyings */
    bytes[0x30] = 4;                   /* primary registers */
    write32(bytes, 0x3C, STORES_PER_PROGRAM);
    write32(bytes, 0x40, STORE_PROGRAM_CODE - 0x40);
    write32(bytes, 0x78, 1); /* one uniform buffer, its pointer in sa0 */
    write32(bytes, 0x7C, 0xE0 - 0x7C);
    bytes[0xA0 + 10] = GXP_PARAM_TYPE_F32;
    bytes[0xA0 + 11] = 4;
    write32(bytes, 0xC0, 0xD0 - 0xC0);
    bytes[0xC4] = GXP_CATEGORY_UNIFORM_BUFFER;
    write32(bytes, 0xC8, STORE_BUFFER_BYTES);
    memcpy(bytes + 0xD0, "buf", 4);
    for (uint32_t index = 0; index < STORES_PER_PROGRAM; index++)
    {
        uint64_t instruction = STORE_BYTE_IMMEDIATE | ((uint64_t)index << 7) | value;
        write32(bytes, STORE_PROGRAM_CODE + index * 8, (uint32_t)instruction);
        write32(bytes, STORE_PROGRAM_CODE + index * 8 + 4, (uint32_t)(instruction >> 32));
    }
}

static bool prepare_programs(void)
{
    if (g_storeOne.fragment != NULL && g_storeTwo.fragment != NULL)
    {
        return true;
    }
    build_store_program(&g_storeOne, 1);
    build_store_program(&g_storeTwo, 2);
    g_storeOne.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_storeOne.bytes, "stencilmem_one",
                                                      SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    g_storeTwo.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_storeTwo.bytes, "stencilmem_two",
                                                      SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    return g_storeOne.fragment != NULL && g_storeTwo.fragment != NULL;
}

static void set_stencil_equal(unsigned int reference)
{
    SceGxmContext *context = gfx_context();
    sceGxmSetFrontStencilRef(context, reference);
    sceGxmSetBackStencilRef(context, reference);
    sceGxmSetFrontStencilFunc(context, SCE_GXM_STENCIL_FUNC_EQUAL, SCE_GXM_STENCIL_OP_KEEP, SCE_GXM_STENCIL_OP_KEEP,
                              SCE_GXM_STENCIL_OP_KEEP, 0xFF, 0xFF);
    sceGxmSetBackStencilFunc(context, SCE_GXM_STENCIL_FUNC_EQUAL, SCE_GXM_STENCIL_OP_KEEP, SCE_GXM_STENCIL_OP_KEEP,
                             SCE_GXM_STENCIL_OP_KEEP, 0xFF, 0xFF);
}

/* The scene that tests the stencil: value 1 red, value 2 green, then value 0 white. */
static void draw_classes(Offscreen *target, const SceGxmDepthStencilSurface *stencilSurface)
{
    SceGxmDepthStencilSurface ownSurface = target->depthSurface;
    target->depthSurface = *stencilSurface;
    gfx_offscreen_begin(target);
    gfx_set_blend(BLEND_NONE);
    set_stencil_equal(1);
    gfx_draw_rect(0, 0, PLANE_SIDE, PLANE_SIDE, RGBA(255, 0, 0, 255));
    set_stencil_equal(2);
    gfx_draw_rect(0, 0, PLANE_SIDE, PLANE_SIDE, RGBA(0, 255, 0, 255));
    set_stencil_equal(0);
    gfx_draw_rect(0, 0, PLANE_SIDE, PLANE_SIDE, RGBA(255, 255, 255, 255));
    gfx_offscreen_end(target);
    target->depthSurface = ownSurface;
}

static void store_classes(Offscreen *target, uint8_t *plane)
{
    gfx_offscreen_begin(target);
    for (uint32_t offset = 0; offset < PLANE_BYTES; offset += STORES_PER_PROGRAM)
    {
        SceGxmFragmentProgram *fragment = offset < PLANE_BYTES / 2 ? g_storeOne.fragment : g_storeTwo.fragment;
        sceGxmSetFragmentUniformBuffer(gfx_context(), 0, plane + offset);
        gfx_draw_rect_with(fragment, 0, 0, 4, 4);
    }
    gfx_offscreen_end(target);
}

static int count_colour(const Offscreen *target, int firstRow, int rows, uint32_t colour)
{
    int count = 0;
    for (int y = firstRow; y < firstRow + rows; y++)
    {
        for (int x = 0; x < PLANE_SIDE; x++)
        {
            if (gfx_offscreen_pixel(target, x, y) == colour)
            {
                count++;
            }
        }
    }
    return count;
}

static void run_checks(Offscreen *target, uint8_t *plane, const char *const *checks)
{
    const int half = PLANE_SIDE / 2;
    const int halfPixels = PLANE_BYTES / 2;
    SceGxmDepthStencilSurface surface;
    sceGxmDepthStencilSurfaceInit(&surface, SCE_GXM_DEPTH_STENCIL_FORMAT_S8, SCE_GXM_DEPTH_STENCIL_SURFACE_LINEAR,
                                  PLANE_SIDE, NULL, plane);
    sceGxmDepthStencilSurfaceSetBackgroundStencil(&surface, 0);
    /* a scene that knows the surface, as the game's previous frame */
    draw_classes(target, &surface);
    store_classes(target, plane);
    sceGxmDepthStencilSurfaceSetForceLoadMode(&surface, SCE_GXM_DEPTH_STENCIL_FORCE_LOAD_ENABLED);
    sceGxmDepthStencilSurfaceSetForceStoreMode(&surface, SCE_GXM_DEPTH_STENCIL_FORCE_STORE_ENABLED);
    draw_classes(target, &surface);
    int upper = count_colour(target, 0, half, RGBA(255, 0, 0, 255));
    int lower = count_colour(target, half, half, RGBA(0, 255, 0, 255));
    int background = count_colour(target, 0, PLANE_SIDE, RGBA(255, 255, 255, 255));
    result_check(AREA, checks[0], upper == halfPixels, "red %d want %d", upper, halfPixels);
    result_check(AREA, checks[1], lower == halfPixels, "green %d want %d", lower, halfPixels);
    result_check(AREA, checks[2], background == 0, "white %d want 0", background);
    draw_classes(target, &surface);
    upper = count_colour(target, 0, half, RGBA(255, 0, 0, 255));
    lower = count_colour(target, half, half, RGBA(0, 255, 0, 255));
    result_check(AREA, checks[3], upper == halfPixels && lower == halfPixels, "red %d green %d want %d", upper, lower,
                 halfPixels);

    /* a transfer into part of the plane after the stores: its rows change, the others keep the stores */
    const int firstFilled = PLANE_SIDE - FILL_ROWS;
    const int filledPixels = FILL_ROWS * PLANE_SIDE;
    store_classes(target, plane);
    sceGxmTransferFill(0, SCE_GXM_TRANSFER_FORMAT_U8_R, plane, 0, firstFilled, PLANE_SIDE, FILL_ROWS, PLANE_SIDE, NULL, 0,
                       NULL);
    sceGxmTransferFinish();
    draw_classes(target, &surface);
    int filled = count_colour(target, firstFilled, FILL_ROWS, RGBA(255, 255, 255, 255));
    upper = count_colour(target, 0, half, RGBA(255, 0, 0, 255));
    lower = count_colour(target, half, firstFilled - half, RGBA(0, 255, 0, 255));
    result_check(AREA, checks[4], filled == filledPixels, "white %d want %d", filled, filledPixels);
    result_check(AREA, checks[5], upper == halfPixels && lower == halfPixels - filledPixels,
                 "red %d want %d, green %d want %d", upper, halfPixels, lower, halfPixels - filledPixels);
}

void test_graphics_stencilmem_run(void)
{
    static const char *const CHECKS[CHECK_COUNT] = {"stencilmem_class1", "stencilmem_class2", "stencilmem_class0_none",
                                                    "stencilmem_reload", "stencilmem_fill_band",
                                                    "stencilmem_fill_keeps"};
    Offscreen target;
    SceUID planeUid = -1;
    bool created = gfx_offscreen_create(&target, PLANE_SIDE, PLANE_SIDE, false);
    uint8_t *plane = (uint8_t *)gfx_alloc_gpu(STORE_BUFFER_BYTES + PLANE_BYTES, true, &planeUid);
    if (created && plane != NULL && prepare_programs())
    {
        memset(plane, 0, STORE_BUFFER_BYTES + PLANE_BYTES);
        run_checks(&target, plane, CHECKS);
    }
    else
    {
        for (int index = 0; index < CHECK_COUNT; index++)
        {
            result_check(AREA, CHECKS[index], false, "target %d plane %d program %d", created, plane != NULL,
                         g_storeOne.fragment != NULL);
        }
    }
    if (plane != NULL)
    {
        gfx_free_gpu(planeUid, plane);
    }
    if (created)
    {
        gfx_offscreen_destroy(&target);
    }
}
