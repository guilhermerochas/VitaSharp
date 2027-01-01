/*
 * Bench (area "bench"): a synthetic copy of the load a large game's drawing thread puts on the emulator in one frame,
 * to measure big performance changes (GXM work off the game's thread, the code generator, the garbage collector) on
 * the PC in minutes, without a game and without a phone (build/testgame-bench.sh reads the emulator's PERF lines).
 *
 * The defaults are the drawing thread of a football game measured on a phone (docs/notes/testgame-bench.md): per
 * frame, one scene with ~560 draws, 287 of them precomputed (sceGxmPrecomputed*StateSetAllUniformBuffers +
 * sceGxmDrawPrecomputed) each reading its own 16 KB uniform buffer (a bone palette), the others immediate
 * (sceGxmSetVertexStream, sceGxmSetVertexUniformBuffer, texture changes, default uniform buffers, shader patcher
 * lookups), and a float loop (VLDR / VMLA / VSTR, a skinning pass) of about 2 M guest cycles writing the palettes.
 *
 * The uniform buffer program is the precompiled texture vertex program with its matrix moved from the default
 * uniform buffer (container 14) to buffer 0, as an array: the emulator then sizes buffer 0 as a palette that may be
 * indexed past its end (16 KB) and copies it for every draw, while the program still reads the matrix from the
 * buffer's first 16 words, so the picture stays right. On a console the moved matrix is not preloaded: the bench is
 * not meant to be looked at there.
 *
 * ux0:data/VSTEST/bench.txt (optional, "key=value" words): frames, warmup, precomputed, immediate, palette_draws
 * (immediate draws reading a palette), share (consecutive draws reading the same palette: 1 = none share), queued (1 =
 * presented frames do not wait for the GPU, so scenes start while their buffer is still displayed), textures, skin
 * (vertices of the float loop), present (one frame in this many
 * is presented; the others draw off-screen without waiting, default 16; 1 = every frame, paced by the display as a
 * game). Without it (the regular automatic run) the bench draws 10 frames, every other one presented, so the area
 * stays a quick check that the path works: every GXM call returns 0.
 */
#include <malloc.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <psp2/io/fcntl.h>
#include <psp2/kernel/processmgr.h>
#include <psp2/kernel/sysmem.h>

#include "app.h"
#include "gfx.h"

#define AREA "bench"
#define BENCH_CONFIG_PATH "ux0:data/VSTEST/bench.txt"
#define PALETTE_BYTES (16 * 1024)
#define MAX_TEXTURES 16
#define TEXTURE_SIZE 64
#define STATE_COUNT 8
#define SKIN_BONES 64
#define GXP_PATCH_COPY_BYTES 1024

extern const SceGxmProgram gxp_texture_v;
extern const SceGxmProgram gxp_texture_f;

typedef struct BenchConfig
{
    int frames;
    int warmup;
    int precomputed;
    int immediate;
    int paletteDraws;
    int share;
    int queued;
    int textures;
    int skin;
    int present;
} BenchConfig;

typedef struct BenchVertex
{
    float x;
    float y;
    float z;
    float u;
    float v;
} BenchVertex;

static BenchConfig g_config;

static Offscreen g_offscreen;
static bool g_offscreenMade;
static int g_gxmErrors;
static int g_firstError;
static const char *g_firstErrorCall;

static SceGxmProgram *g_paletteGxp;
static SceGxmShaderPatcherId g_paletteVertexId;
static SceGxmShaderPatcherId g_plainVertexId;
static SceGxmShaderPatcherId g_fragmentId;
static SceGxmVertexProgram *g_paletteVertex;
static SceGxmVertexProgram *g_plainVertex;
static SceGxmFragmentProgram *g_paletteFragment;
static SceGxmFragmentProgram *g_plainFragment;
static const SceGxmProgramParameter *g_plainWvp;
static SceGxmVertexAttribute g_attributes[2];
static SceGxmVertexStream g_stream;
static int g_patcherCreates;

static SceUID g_meshUid = -1;
static BenchVertex *g_mesh;
static uint16_t *g_meshIndices;
static SceUID g_paletteUid = -1;
static uint8_t *g_palettes;
static SceUID g_textureUid = -1;
static uint32_t *g_texels;
static SceGxmTexture g_textures[MAX_TEXTURES];

static void *g_drawMemory;
static SceGxmPrecomputedDraw g_draw;
static SceGxmPrecomputedVertexState g_vertexStates[STATE_COUNT];
static SceGxmPrecomputedFragmentState g_fragmentStates[STATE_COUNT];
static void *g_stateMemory;

static float g_bones[SKIN_BONES][12];
static float *g_skinInput;
static float *g_skinOutput;
static volatile float g_skinSink;

static void gxm_result(const char *call, int result)
{
    if (result >= 0)
    {
        return;
    }
    if (g_gxmErrors == 0)
    {
        g_firstError = result;
        g_firstErrorCall = call;
        log_line("VSTEST bench: %s failed: 0x%08X", call, (unsigned int)result);
    }
    g_gxmErrors++;
}

static int config_value(const char *text, const char *key, int fallback)
{
    char pattern[32];
    snprintf(pattern, sizeof(pattern), "%s=", key);
    const char *at = text;
    size_t length = strlen(pattern);
    while ((at = strstr(at, pattern)) != NULL)
    {
        if (at == text || at[-1] == ' ' || at[-1] == '\n' || at[-1] == '\r' || at[-1] == '\t')
        {
            return atoi(at + length);
        }
        at += length;
    }
    return fallback;
}

static void read_config(void)
{
    char text[256];
    memset(text, 0, sizeof(text));
    SceUID file = sceIoOpen(BENCH_CONFIG_PATH, SCE_O_RDONLY, 0);
    bool configured = file >= 0;
    if (configured)
    {
        sceIoRead(file, text, sizeof(text) - 1);
        sceIoClose(file);
    }
    g_config.frames = config_value(text, "frames", configured ? 600 : 10);
    g_config.warmup = config_value(text, "warmup", configured ? 60 : 2);
    g_config.precomputed = config_value(text, "precomputed", 287);
    g_config.immediate = config_value(text, "immediate", 273);
    g_config.paletteDraws = config_value(text, "palette_draws", 64);
    g_config.share = config_value(text, "share", 1);
    g_config.queued = config_value(text, "queued", 0);
    if (g_config.share < 1)
    {
        g_config.share = 1;
    }
    g_config.textures = config_value(text, "textures", 8);
    g_config.skin = config_value(text, "skin", 34000);
    g_config.present = config_value(text, "present", configured ? 16 : 2);
    if (g_config.textures < 1)
    {
        g_config.textures = 1;
    }
    if (g_config.textures > MAX_TEXTURES)
    {
        g_config.textures = MAX_TEXTURES;
    }
    if (g_config.present < 1)
    {
        g_config.present = 1;
    }
    if (g_config.paletteDraws > g_config.immediate)
    {
        g_config.paletteDraws = g_config.immediate;
    }
    log_line("VSTEST bench config%s: frames=%d warmup=%d precomputed=%d immediate=%d palette_draws=%d share=%d "
             "queued=%d textures=%d skin=%d present=%d",
             configured ? " (" BENCH_CONFIG_PATH ")" : " (defaults)", g_config.frames, g_config.warmup,
             g_config.precomputed, g_config.immediate, g_config.paletteDraws, g_config.share, g_config.queued,
             g_config.textures, g_config.skin, g_config.present);
}

/* The texture vertex program with its matrix parameter (wvp) and the matching container moved from the default
 * uniform buffer (14) to buffer 0, and no default uniform buffer left (header word 0x64). */
static bool make_palette_program(void)
{
    const uint8_t *source = (const uint8_t *)&gxp_texture_v;
    uint32_t size = sceGxmProgramGetSize(&gxp_texture_v);
    if (size == 0 || size > GXP_PATCH_COPY_BYTES)
    {
        log_line("VSTEST bench: texture_v is %u bytes", (unsigned int)size);
        return false;
    }
    g_paletteGxp = (SceGxmProgram *)memalign(16, GXP_PATCH_COPY_BYTES);
    if (g_paletteGxp == NULL)
    {
        return false;
    }
    uint8_t *copy = (uint8_t *)g_paletteGxp;
    memcpy(copy, source, size);
    uint32_t parameterCount;
    uint32_t parameterOffset;
    uint32_t containerCount;
    uint32_t containerOffset;
    memcpy(&parameterCount, copy + 0x24, 4);
    memcpy(&parameterOffset, copy + 0x28, 4);
    memcpy(&containerCount, copy + 0x90, 4);
    memcpy(&containerOffset, copy + 0x94, 4);
    uint8_t *parameters = copy + 0x28 + parameterOffset;
    uint8_t *containers = copy + 0x94 + containerOffset;
    bool movedParameter = false;
    bool movedContainer = false;
    for (uint32_t index = 0; index < parameterCount; index++)
    {
        uint8_t *parameter = parameters + index * 16;
        uint32_t nameOffset;
        memcpy(&nameOffset, parameter, 4);
        if (strcmp((const char *)parameter + nameOffset, "wvp") == 0 && (parameter[5] >> 4) == 14)
        {
            parameter[5] = (uint8_t)(parameter[5] & 0x0F);
            movedParameter = true;
        }
    }
    for (uint32_t index = 0; index < containerCount; index++)
    {
        uint8_t *container = containers + index * 8;
        if (container[0] == 14 && container[1] == 0)
        {
            container[0] = 0;
            movedContainer = true;
        }
    }
    memset(copy + 0x64, 0, 4);
    if (!movedParameter || !movedContainer)
    {
        log_line("VSTEST bench: texture_v layout not as expected (parameter %d, container %d)", movedParameter,
                 movedContainer);
        return false;
    }
    return true;
}

static bool create_programs(void)
{
    SceGxmShaderPatcher *patcher = gfx_shader_patcher();
    gxm_result("sceGxmProgramCheck(palette)", sceGxmProgramCheck(g_paletteGxp));
    gxm_result("RegisterProgram(palette)", sceGxmShaderPatcherRegisterProgram(patcher, g_paletteGxp,
                                                                                &g_paletteVertexId));
    gxm_result("RegisterProgram(texture_v)", sceGxmShaderPatcherRegisterProgram(patcher, &gxp_texture_v,
                                                                                  &g_plainVertexId));
    gxm_result("RegisterProgram(texture_f)", sceGxmShaderPatcherRegisterProgram(patcher, &gxp_texture_f,
                                                                                  &g_fragmentId));
    const SceGxmProgramParameter *position = sceGxmProgramFindParameterByName(&gxp_texture_v, "aPosition");
    const SceGxmProgramParameter *coordinate = sceGxmProgramFindParameterByName(&gxp_texture_v, "aTexcoord");
    g_plainWvp = sceGxmProgramFindParameterByName(&gxp_texture_v, "wvp");
    if (position == NULL || coordinate == NULL || g_plainWvp == NULL || g_gxmErrors > 0)
    {
        return false;
    }
    g_attributes[0].streamIndex = 0;
    g_attributes[0].offset = 0;
    g_attributes[0].format = SCE_GXM_ATTRIBUTE_FORMAT_F32;
    g_attributes[0].componentCount = 3;
    g_attributes[0].regIndex = sceGxmProgramParameterGetResourceIndex(position);
    g_attributes[1].streamIndex = 0;
    g_attributes[1].offset = 3 * sizeof(float);
    g_attributes[1].format = SCE_GXM_ATTRIBUTE_FORMAT_F32;
    g_attributes[1].componentCount = 2;
    g_attributes[1].regIndex = sceGxmProgramParameterGetResourceIndex(coordinate);
    g_stream.stride = sizeof(BenchVertex);
    g_stream.indexSource = SCE_GXM_INDEX_SOURCE_INDEX_16BIT;
    gxm_result("CreateVertexProgram(palette)",
               sceGxmShaderPatcherCreateVertexProgram(patcher, g_paletteVertexId, g_attributes, 2, &g_stream, 1,
                                                      &g_paletteVertex));
    gxm_result("CreateVertexProgram(texture_v)",
               sceGxmShaderPatcherCreateVertexProgram(patcher, g_plainVertexId, g_attributes, 2, &g_stream, 1,
                                                      &g_plainVertex));
    gxm_result("CreateFragmentProgram(palette)",
               sceGxmShaderPatcherCreateFragmentProgram(patcher, g_fragmentId, SCE_GXM_OUTPUT_REGISTER_FORMAT_UCHAR4,
                                                        SCE_GXM_MULTISAMPLE_NONE, NULL, g_paletteGxp,
                                                        &g_paletteFragment));
    gxm_result("CreateFragmentProgram(texture_v)",
               sceGxmShaderPatcherCreateFragmentProgram(patcher, g_fragmentId, SCE_GXM_OUTPUT_REGISTER_FORMAT_UCHAR4,
                                                        SCE_GXM_MULTISAMPLE_NONE, NULL, &gxp_texture_v,
                                                        &g_plainFragment));
    return g_gxmErrors == 0;
}

/* A program lookup the game makes every frame: the patcher gives back the program it made (and counts a reference;
 * the references are released at the end of the bench). */
static void patcher_lookup(void)
{
    SceGxmShaderPatcher *patcher = gfx_shader_patcher();
    SceGxmVertexProgram *vertex = NULL;
    SceGxmFragmentProgram *fragment = NULL;
    gxm_result("CreateVertexProgram(lookup)",
               sceGxmShaderPatcherCreateVertexProgram(patcher, g_plainVertexId, g_attributes, 2, &g_stream, 1,
                                                      &vertex));
    gxm_result("CreateFragmentProgram(lookup)",
               sceGxmShaderPatcherCreateFragmentProgram(patcher, g_fragmentId, SCE_GXM_OUTPUT_REGISTER_FORMAT_UCHAR4,
                                                        SCE_GXM_MULTISAMPLE_NONE, NULL, &gxp_texture_v, &fragment));
    g_patcherCreates++;
}

static void release_lookups(void)
{
    SceGxmShaderPatcher *patcher = gfx_shader_patcher();
    for (int index = 0; index < g_patcherCreates; index++)
    {
        sceGxmShaderPatcherReleaseVertexProgram(patcher, g_plainVertex);
        sceGxmShaderPatcherReleaseFragmentProgram(patcher, g_plainFragment);
    }
    g_patcherCreates = 0;
}

static bool create_resources(void)
{
    /* one small quad per draw position: 64 quads in a grid, 4 vertices and 6 indices each */
    size_t meshBytes = 64 * 4 * sizeof(BenchVertex) + 64 * 6 * sizeof(uint16_t);
    uint8_t *mesh = (uint8_t *)gfx_alloc_gpu(meshBytes, false, &g_meshUid);
    if (mesh == NULL)
    {
        return false;
    }
    g_mesh = (BenchVertex *)mesh;
    g_meshIndices = (uint16_t *)(mesh + 64 * 4 * sizeof(BenchVertex));
    for (int quad = 0; quad < 64; quad++)
    {
        float x0 = -0.95f + 0.235f * (float)(quad % 8);
        float y0 = -0.95f + 0.235f * (float)(quad / 8);
        float size = 0.2f;
        BenchVertex *corner = &g_mesh[quad * 4];
        corner[0] = (BenchVertex){x0, y0, 0.5f, 0.0f, 0.0f};
        corner[1] = (BenchVertex){x0 + size, y0, 0.5f, 1.0f, 0.0f};
        corner[2] = (BenchVertex){x0, y0 + size, 0.5f, 0.0f, 1.0f};
        corner[3] = (BenchVertex){x0 + size, y0 + size, 0.5f, 1.0f, 1.0f};
        const uint16_t order[6] = {0, 1, 2, 1, 3, 2};
        for (int index = 0; index < 6; index++)
        {
            g_meshIndices[quad * 6 + index] = (uint16_t)(quad * 4 + order[index]);
        }
    }

    /* one 16 KB palette per precomputed draw and per palette-reading immediate draw, each one its own memory (no two
     * draws of a frame share a buffer, as the game's) */
    int palettes = g_config.precomputed + g_config.paletteDraws;
    g_palettes = (uint8_t *)gfx_alloc_gpu((size_t)(palettes > 0 ? palettes : 1) * PALETTE_BYTES, false,
                                          &g_paletteUid);
    if (g_palettes == NULL)
    {
        return false;
    }
    for (int index = 0; index < palettes; index++)
    {
        float *matrix = (float *)(g_palettes + (size_t)index * PALETTE_BYTES);
        memset(matrix, 0, PALETTE_BYTES);
        matrix[0] = 1.0f;
        matrix[5] = 1.0f;
        matrix[10] = 1.0f;
        matrix[15] = 1.0f;
    }

    g_texels = (uint32_t *)gfx_alloc_gpu((size_t)g_config.textures * TEXTURE_SIZE * TEXTURE_SIZE * 4, true,
                                                 &g_textureUid);
    uint32_t *texels = g_texels;
    if (texels == NULL)
    {
        return false;
    }
    for (int texture = 0; texture < g_config.textures; texture++)
    {
        uint32_t *data = texels + (size_t)texture * TEXTURE_SIZE * TEXTURE_SIZE;
        for (int texel = 0; texel < TEXTURE_SIZE * TEXTURE_SIZE; texel++)
        {
            data[texel] = RGBA(40 + texture * 13, (texel * 7) & 0xFF, 200 - texture * 9, 255);
        }
        gxm_result("sceGxmTextureInitLinear",
                   sceGxmTextureInitLinear(&g_textures[texture], data, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR,
                                           TEXTURE_SIZE, TEXTURE_SIZE, 0));
    }

    g_offscreenMade = gfx_offscreen_create(&g_offscreen, DISPLAY_WIDTH, DISPLAY_HEIGHT, false);
    if (!g_offscreenMade)
    {
        return false;
    }
    g_drawMemory = memalign(16, 64);
    g_stateMemory = memalign(16, 2 * STATE_COUNT * 256);
    if (g_drawMemory == NULL || g_stateMemory == NULL)
    {
        return false;
    }
    if (sceGxmGetPrecomputedDrawSize(g_paletteVertex) > 64
        || sceGxmGetPrecomputedVertexStateSize(g_paletteVertex) > 256
        || sceGxmGetPrecomputedFragmentStateSize(g_plainFragment) > 256)
    {
        log_line("VSTEST bench: precomputed sizes larger than expected");
        return false;
    }
    gxm_result("sceGxmPrecomputedDrawInit", sceGxmPrecomputedDrawInit(&g_draw, g_paletteVertex, g_drawMemory));
    const void *streams[1] = {g_mesh};
    gxm_result("sceGxmPrecomputedDrawSetAllVertexStreams", sceGxmPrecomputedDrawSetAllVertexStreams(&g_draw, streams));
    sceGxmPrecomputedDrawSetParams(&g_draw, SCE_GXM_PRIMITIVE_TRIANGLES, SCE_GXM_INDEX_FORMAT_U16, g_meshIndices, 6);
    uint8_t *stateMemory = (uint8_t *)g_stateMemory;
    for (int state = 0; state < STATE_COUNT; state++)
    {
        gxm_result("sceGxmPrecomputedVertexStateInit",
                   sceGxmPrecomputedVertexStateInit(&g_vertexStates[state], g_paletteVertex,
                                                    stateMemory + state * 256));
        gxm_result("sceGxmPrecomputedFragmentStateInit",
                   sceGxmPrecomputedFragmentStateInit(&g_fragmentStates[state], g_paletteFragment,
                                                      stateMemory + (STATE_COUNT + state) * 256));
        gxm_result("sceGxmPrecomputedFragmentStateSetAllTextures",
                   sceGxmPrecomputedFragmentStateSetAllTextures(&g_fragmentStates[state],
                                                                &g_textures[state % g_config.textures]));
    }

    size_t skinBytes = (size_t)(g_config.skin > 0 ? g_config.skin : 1) * 4 * sizeof(float);
    g_skinInput = (float *)memalign(16, skinBytes);
    g_skinOutput = (float *)memalign(16, skinBytes);
    if (g_skinInput == NULL || g_skinOutput == NULL)
    {
        return false;
    }
    for (int vertex = 0; vertex < g_config.skin; vertex++)
    {
        g_skinInput[vertex * 4 + 0] = (float)(vertex % 97) * 0.01f;
        g_skinInput[vertex * 4 + 1] = (float)(vertex % 89) * 0.02f;
        g_skinInput[vertex * 4 + 2] = (float)(vertex % 83) * 0.03f;
        g_skinInput[vertex * 4 + 3] = (float)(vertex % SKIN_BONES);
    }
    return g_gxmErrors == 0;
}

/* The game's CPU side of a frame: bones animated (a few rotations) and vertices skinned by them (a 3x4 matrix each,
 * VLDR / VMLA / VSTR), and the result of the bones written to the first words of every palette. */
static void skin_frame(int frame)
{
    float angle = (float)frame * 0.01f;
    for (int bone = 0; bone < SKIN_BONES; bone++)
    {
        float cosine = 1.0f - angle * angle * 0.5f;
        float sine = angle - angle * angle * angle / 6.0f;
        float *matrix = g_bones[bone];
        matrix[0] = cosine;
        matrix[1] = -sine;
        matrix[2] = 0.0f;
        matrix[3] = (float)bone * 0.001f;
        matrix[4] = sine;
        matrix[5] = cosine;
        matrix[6] = 0.0f;
        matrix[7] = 0.0f;
        matrix[8] = 0.0f;
        matrix[9] = 0.0f;
        matrix[10] = 1.0f;
        matrix[11] = 0.0f;
        angle += 0.003f;
    }
    float sum = 0.0f;
    for (int vertex = 0; vertex < g_config.skin; vertex++)
    {
        const float *input = &g_skinInput[vertex * 4];
        const float *matrix = g_bones[(int)input[3] & (SKIN_BONES - 1)];
        float x = matrix[0] * input[0] + matrix[1] * input[1] + matrix[2] * input[2] + matrix[3];
        float y = matrix[4] * input[0] + matrix[5] * input[1] + matrix[6] * input[2] + matrix[7];
        float z = matrix[8] * input[0] + matrix[9] * input[1] + matrix[10] * input[2] + matrix[11];
        float *output = &g_skinOutput[vertex * 4];
        output[0] = x;
        output[1] = y;
        output[2] = z;
        sum += x + y + z;
    }
    g_skinSink = sum;
    int palettes = g_config.precomputed + g_config.paletteDraws;
    for (int index = 0; index < palettes; index++)
    {
        /* after the 4x4 matrix the program reads: the "bones" the hardware would index */
        float *palette = (float *)(g_palettes + (size_t)index * PALETTE_BYTES) + 16;
        memcpy(palette, g_bones[index & (SKIN_BONES - 1)], 12 * sizeof(float));
    }
}

static void identity_default_buffer(void)
{
    void *buffer = NULL;
    gxm_result("sceGxmReserveVertexDefaultUniformBuffer",
               sceGxmReserveVertexDefaultUniformBuffer(gfx_context(), &buffer));
    if (buffer != NULL)
    {
        static const float identity[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
        sceGxmSetUniformDataF(buffer, g_plainWvp, 0, 16, identity);
    }
    gxm_result("sceGxmReserveFragmentDefaultUniformBuffer",
               sceGxmReserveFragmentDefaultUniformBuffer(gfx_context(), &buffer));
}

static void draw_frame(int frame)
{
    SceGxmContext *context = gfx_context();
    skin_frame(frame);
    /* frames not presented draw into an off-screen target and end their scene without waiting for the GPU: the
     * thread then never blocks (no sceGxmFinish, no display queue), so its time is what it costs */
    bool present = frame % g_config.present == 0;
    if (present)
    {
        gfx_frame_begin(0xFF202020u);
    }
    else
    {
        gfx_offscreen_begin(&g_offscreen);
    }
    gfx_set_blend(BLEND_NONE);

    int palette = 0;
    const void *buffers[14];
    memset(buffers, 0, sizeof(buffers));
    for (int draw = 0; draw < g_config.precomputed; draw++)
    {
        int state = (draw / 36) % STATE_COUNT;
        if (draw % 36 == 0)
        {
            sceGxmSetPrecomputedVertexState(context, &g_vertexStates[state]);
            sceGxmSetPrecomputedFragmentState(context, &g_fragmentStates[state]);
        }
        buffers[0] = g_palettes + (size_t)(palette / g_config.share) * PALETTE_BYTES;
        palette++;
        gxm_result("sceGxmPrecomputedVertexStateSetAllUniformBuffers",
                   sceGxmPrecomputedVertexStateSetAllUniformBuffers(&g_vertexStates[state], buffers));
        gxm_result("sceGxmPrecomputedFragmentStateSetAllUniformBuffers",
                   sceGxmPrecomputedFragmentStateSetAllUniformBuffers(&g_fragmentStates[state], buffers));
        /* the draw's quad: the precomputed draw always draws the first one; the palette moves nothing, so the
         * precomputed draws stack on quad 0 (what they cost does not depend on where they land) */
        gxm_result("sceGxmDrawPrecomputed", sceGxmDrawPrecomputed(context, &g_draw));
    }
    sceGxmSetPrecomputedVertexState(context, NULL);
    sceGxmSetPrecomputedFragmentState(context, NULL);

    /* immediate draws: a program lookup every ~3 draws, a texture change every ~3, the process time every ~3.5
     * (the game's own timing), palette draws first, then draws through the default uniform buffer */
    bool paletteProgram = false;
    bool plainProgram = false;
    for (int draw = 0; draw < g_config.immediate; draw++)
    {
        bool readsPalette = draw < g_config.paletteDraws;
        if (draw % 10 < 3)
        {
            patcher_lookup();
        }
        if (draw % 7 < 2)
        {
            sceKernelGetProcessTimeWide();
        }
        if (readsPalette && !paletteProgram)
        {
            sceGxmSetVertexProgram(context, g_paletteVertex);
            sceGxmSetFragmentProgram(context, g_paletteFragment);
            paletteProgram = true;
        }
        if (!readsPalette && !plainProgram)
        {
            sceGxmSetVertexProgram(context, g_plainVertex);
            sceGxmSetFragmentProgram(context, g_plainFragment);
            plainProgram = true;
        }
        if (draw % 14 < 5)
        {
            gxm_result("sceGxmSetFragmentTexture",
                       sceGxmSetFragmentTexture(context, 0, &g_textures[(draw / 3) % g_config.textures]));
        }
        if (draw % 5 < 4)
        {
            const void *buffer = g_palettes + (size_t)(readsPalette ? palette / g_config.share : 0) * PALETTE_BYTES;
            gxm_result("sceGxmSetVertexUniformBuffer", sceGxmSetVertexUniformBuffer(context, 0, buffer));
        }
        if (readsPalette)
        {
            palette++;
        }
        else if ((draw - g_config.paletteDraws) % 3 == 0)
        {
            /* a new default uniform buffer every third draw (the others keep the last one), as the game reserves
             * about a third as many as it draws */
            identity_default_buffer();
        }
        int quad = 1 + draw % 63;
        gxm_result("sceGxmSetVertexStream", sceGxmSetVertexStream(context, 0, g_mesh));
        gxm_result("sceGxmDraw", sceGxmDraw(context, SCE_GXM_PRIMITIVE_TRIANGLES, SCE_GXM_INDEX_FORMAT_U16,
                                            &g_meshIndices[quad * 6], 6));
    }
    if (present && g_config.queued)
    {
        gfx_frame_end_queued();
    }
    else if (present)
    {
        gfx_frame_end();
    }
    else
    {
        sceGxmEndScene(context, NULL, NULL);
    }
}

/* ---- uniform blocks read by several draws: what each draw shows when the next one binds the same buffer, another
 * one, or the same one rewritten */

#define BLOCK_CHECK_CLEAR 0xFFFF00FFu
#define QUAD_PITCH 0.235f
#define QUADS_PER_ROW 8
#define SHIFT_COLUMNS 4
#define BLOCK_TARGET_SIZE 128
/* draws of the many-draws scene: past 256, the slices the emulator hands out from one run of its uniform memory */
#define MANY_DRAWS 700

/* A target small enough for the emulator to copy its pixels back at the scene's end, as the other areas' targets. */
static Offscreen g_blockTarget;

/* The matrix at the start of a palette: identity, or a move of SHIFT_COLUMNS quads to the right (the program keeps
 * the translation in elements 12-14). */
static void set_palette_matrix(int palette, bool shifted)
{
    float *matrix = (float *)(g_palettes + (size_t)palette * PALETTE_BYTES);
    memset(matrix, 0, 16 * sizeof(float));
    matrix[0] = 1.0f;
    matrix[5] = 1.0f;
    matrix[10] = 1.0f;
    matrix[15] = 1.0f;
    matrix[12] = shifted ? QUAD_PITCH * SHIFT_COLUMNS : 0.0f;
}

static void block_scene_begin(void)
{
    SceGxmContext *context = gfx_context();
    gfx_offscreen_begin(&g_blockTarget);
    gfx_clear(BLOCK_CHECK_CLEAR);
    gfx_set_blend(BLEND_NONE);
    sceGxmSetVertexProgram(context, g_paletteVertex);
    sceGxmSetFragmentProgram(context, g_paletteFragment);
    gxm_result("sceGxmSetFragmentTexture", sceGxmSetFragmentTexture(context, 0, &g_textures[0]));
    gxm_result("sceGxmSetVertexStream", sceGxmSetVertexStream(context, 0, g_mesh));
}

static void block_draw(int quad, int palette)
{
    SceGxmContext *context = gfx_context();
    const void *buffer = g_palettes + (size_t)palette * PALETTE_BYTES;
    gxm_result("sceGxmSetVertexUniformBuffer", sceGxmSetVertexUniformBuffer(context, 0, buffer));
    gxm_result("sceGxmSetFragmentUniformBuffer", sceGxmSetFragmentUniformBuffer(context, 0, buffer));
    gxm_result("sceGxmDraw", sceGxmDraw(context, SCE_GXM_PRIMITIVE_TRIANGLES, SCE_GXM_INDEX_FORMAT_U16,
                                        &g_meshIndices[quad * 6], 6));
}

/* The columns of the mesh's first row a quad was drawn in (bit 0 = the leftmost). */
static unsigned int block_columns(void)
{
    unsigned int columns = 0;
    float y = -0.95f + 0.1f;
    int pixelY = (int)((1.0f - y) * 0.5f * BLOCK_TARGET_SIZE);
    for (int column = 0; column < QUADS_PER_ROW; column++)
    {
        float x = -0.95f + QUAD_PITCH * (float)column + 0.1f;
        int pixelX = (int)((x + 1.0f) * 0.5f * BLOCK_TARGET_SIZE);
        if (gfx_offscreen_pixel(&g_blockTarget, pixelX, pixelY) != BLOCK_CHECK_CLEAR)
        {
            columns |= 1u << column;
        }
    }
    return columns;
}

static void uniform_block_checks(void)
{
    if (!gfx_offscreen_create(&g_blockTarget, BLOCK_TARGET_SIZE, BLOCK_TARGET_SIZE, false))
    {
        result_check(AREA, "uniform_blocks_target", false, "no target");
        return;
    }
    /* two draws of one buffer, then two of another */
    set_palette_matrix(0, false);
    set_palette_matrix(1, true);
    block_scene_begin();
    block_draw(0, 0);
    block_draw(1, 0);
    block_draw(2, 1);
    block_draw(3, 1);
    gfx_offscreen_end(&g_blockTarget);
    unsigned int columns = block_columns();
    result_check(AREA, "uniform_blocks_same_then_other", columns == 0xC3, "columns 0x%02X, expected 0xC3", columns);

    /* the buffer rewritten between two draws: the hardware reads it when the scene runs, so both draws move */
    block_scene_begin();
    block_draw(0, 0);
    set_palette_matrix(0, true);
    block_draw(1, 0);
    gfx_offscreen_end(&g_blockTarget);
    columns = block_columns();
    result_check(AREA, "uniform_blocks_rewritten_in_scene", columns == 0x30, "columns 0x%02X, expected 0x30", columns);

    /* the next scene binds the same buffer with other contents, and other buffers in turn */
    set_palette_matrix(0, false);
    block_scene_begin();
    block_draw(0, 0);
    block_draw(1, 1);
    block_draw(2, 0);
    block_draw(3, 1);
    gfx_offscreen_end(&g_blockTarget);
    columns = block_columns();
    result_check(AREA, "uniform_blocks_next_scene", columns == 0xA5, "columns 0x%02X, expected 0xA5", columns);

    /* context state kept and changed between draws: a draw with no setter before it uses the state of the previous
     * one, a region clip of everything set between two draws hides only the next one, and the clip set back lets the
     * last draw (again with no binding setter) through */
    block_scene_begin();
    block_draw(0, 0);
    SceGxmContext *context = gfx_context();
    gxm_result("sceGxmDraw", sceGxmDraw(context, SCE_GXM_PRIMITIVE_TRIANGLES, SCE_GXM_INDEX_FORMAT_U16,
                                        &g_meshIndices[1 * 6], 6));
    sceGxmSetRegionClip(context, SCE_GXM_REGION_CLIP_ALL, 0, 0, BLOCK_TARGET_SIZE - 1, BLOCK_TARGET_SIZE - 1);
    gxm_result("sceGxmDraw", sceGxmDraw(context, SCE_GXM_PRIMITIVE_TRIANGLES, SCE_GXM_INDEX_FORMAT_U16,
                                        &g_meshIndices[2 * 6], 6));
    sceGxmSetRegionClip(context, SCE_GXM_REGION_CLIP_OUTSIDE, 0, 0, BLOCK_TARGET_SIZE - 1, BLOCK_TARGET_SIZE - 1);
    gxm_result("sceGxmDraw", sceGxmDraw(context, SCE_GXM_PRIMITIVE_TRIANGLES, SCE_GXM_INDEX_FORMAT_U16,
                                        &g_meshIndices[3 * 6], 6));
    gfx_offscreen_end(&g_blockTarget);
    columns = block_columns();
    result_check(AREA, "context_state_between_draws", columns == 0x0B, "columns 0x%02X, expected 0x0B", columns);

    /* many draws in one scene (more than the emulator serves from one run of its uniform memory), each reading its own
     * buffer: quads 0 and 1 with the unmoved buffer, and every 100th draw quad 2 with the moved one. A draw that read
     * another draw's uniforms would light column 2, 4 or 5 */
    set_palette_matrix(0, false);
    set_palette_matrix(1, true);
    block_scene_begin();
    for (int draw = 0; draw < MANY_DRAWS; draw++)
    {
        if (draw % 100 == 99)
        {
            block_draw(2, 1);
        }
        else
        {
            block_draw(draw & 1, 0);
        }
    }
    gfx_offscreen_end(&g_blockTarget);
    columns = block_columns();
    result_check(AREA, "uniform_blocks_many_draws_in_scene", columns == 0x43, "%d draws, columns 0x%02X, expected 0x43",
                 MANY_DRAWS, columns);
    set_palette_matrix(1, false);
    gfx_offscreen_destroy(&g_blockTarget);
}

/* ---- texture descriptors of alternating materials: draws that switch between two textures (A, B, A, B, as a game's
 * materials) show each texture, and a texture the CPU rewrites before the next scene shows its new contents in that
 * scene, while the other one keeps its own (the emulator may keep the descriptor sets of both materials across
 * scenes; the rewrite must still reach the draws that bind the kept set) */

/* The pixel in the middle of the quad drawn at a column of the mesh's first row. */
static uint32_t block_pixel(int column)
{
    float y = -0.95f + 0.1f;
    int pixelY = (int)((1.0f - y) * 0.5f * BLOCK_TARGET_SIZE);
    float x = -0.95f + QUAD_PITCH * (float)column + 0.1f;
    int pixelX = (int)((x + 1.0f) * 0.5f * BLOCK_TARGET_SIZE);
    return gfx_offscreen_pixel(&g_blockTarget, pixelX, pixelY);
}

static void fill_texture(int texture, uint32_t colour)
{
    uint32_t *data = g_texels + (size_t)texture * TEXTURE_SIZE * TEXTURE_SIZE;
    for (int texel = 0; texel < TEXTURE_SIZE * TEXTURE_SIZE; texel++)
    {
        data[texel] = colour;
    }
}

/* One scene of four draws on columns 0-3 alternating texture 0 and texture 1. */
static void alternating_scene(void)
{
    SceGxmContext *context = gfx_context();
    block_scene_begin();
    for (int quad = 0; quad < 4; quad++)
    {
        gxm_result("sceGxmSetFragmentTexture", sceGxmSetFragmentTexture(context, 0, &g_textures[quad % 2]));
        block_draw(quad, 0);
    }
    gfx_offscreen_end(&g_blockTarget);
}

static void alternating_texture_checks(void)
{
    if (g_config.textures < 2 || !gfx_offscreen_create(&g_blockTarget, BLOCK_TARGET_SIZE, BLOCK_TARGET_SIZE, false))
    {
        result_check(AREA, "texture_sets_alternating", false, "no target or fewer than 2 textures");
        return;
    }
    set_palette_matrix(0, false);
    fill_texture(0, RGBA(255, 0, 0, 255));
    fill_texture(1, RGBA(0, 0, 255, 255));
    alternating_scene();
    uint32_t a0 = block_pixel(0), b0 = block_pixel(1), a1 = block_pixel(2), b1 = block_pixel(3);
    result_check(AREA, "texture_sets_alternating", a0 == a1 && b0 == b1 && a0 != b0 && a0 != BLOCK_CHECK_CLEAR,
                 "A %08X %08X, B %08X %08X", (unsigned int)a0, (unsigned int)a1, (unsigned int)b0, (unsigned int)b1);

    /* the same scene again, with texture 0 rewritten by the CPU in between */
    fill_texture(0, RGBA(0, 255, 0, 255));
    alternating_scene();
    uint32_t a2 = block_pixel(0), b2 = block_pixel(1), a3 = block_pixel(2), b3 = block_pixel(3);
    result_check(AREA, "texture_sets_rewritten_between_scenes", a2 == a3 && a2 != a0 && a2 != b2 && b2 == b0 && b3 == b0,
                 "A before %08X, after %08X %08X; B before %08X, after %08X %08X", (unsigned int)a0, (unsigned int)a2,
                 (unsigned int)a3, (unsigned int)b0, (unsigned int)b2, (unsigned int)b3);
    gfx_offscreen_destroy(&g_blockTarget);
}

static void free_resources(void)
{
    if (g_offscreenMade)
    {
        sceGxmFinish(gfx_context());
        gfx_offscreen_destroy(&g_offscreen);
        g_offscreenMade = false;
    }
    gfx_free_gpu(g_meshUid, g_mesh);
    gfx_free_gpu(g_paletteUid, g_palettes);
    gfx_free_gpu(g_textureUid, g_texels);
    g_meshUid = -1;
    g_paletteUid = -1;
    g_textureUid = -1;
    free(g_skinInput);
    free(g_skinOutput);
    free(g_drawMemory);
    free(g_stateMemory);
    g_skinInput = NULL;
    g_skinOutput = NULL;
    g_drawMemory = NULL;
    g_stateMemory = NULL;
}

void test_bench_run(void)
{
    results_clear_area(AREA);
    g_gxmErrors = 0;
    g_firstError = 0;
    g_firstErrorCall = "";
    read_config();
    if (!make_palette_program() || !create_programs() || !create_resources())
    {
        result_check(AREA, "bench_setup", false, "first error %s 0x%08X", g_firstErrorCall,
                     (unsigned int)g_firstError);
        free_resources();
        return;
    }
    result_check(AREA, "bench_setup", true, "programs and resources made");
    for (int frame = 0; frame < g_config.warmup; frame++)
    {
        draw_frame(frame);
    }
    /* the frames after this line are the measured ones: build/testgame-bench.sh starts the emulator's PERF window
     * at the presented frame it names */
    log_line("VSTEST bench measure from frame %llu", (unsigned long long)gfx_frame_count());
    uint64_t start = time_now_us();
    for (int frame = 0; frame < g_config.frames; frame++)
    {
        draw_frame(g_config.warmup + frame);
    }
    uint64_t elapsed = time_now_us() - start;
    log_line("VSTEST bench measured %d frames in %llu us", g_config.frames, (unsigned long long)elapsed);
    sceGxmFinish(gfx_context());
    uniform_block_checks();
    alternating_texture_checks();
    release_lookups();
    int frames = g_config.frames > 0 ? g_config.frames : 1;
    result_add(AREA, "bench_frame_time", RESULT_SKIP, "measured: %.2f ms/frame (guest clock) over %d frames",
               (double)elapsed / 1000.0 / (double)frames, g_config.frames);
    result_check(AREA, "bench_draws", g_gxmErrors == 0,
                 "%d frames of %d precomputed + %d immediate draws, %d GXM errors (first %s 0x%08X)",
                 g_config.frames + g_config.warmup, g_config.precomputed, g_config.immediate, g_gxmErrors,
                 g_firstErrorCall, (unsigned int)g_firstError);
    free_resources();
}
