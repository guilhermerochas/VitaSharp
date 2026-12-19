/*
 * Raw sceGxm renderer: display buffers, shader patcher, the four shader pairs, offscreen targets with CPU
 * readback, and simple 2D drawing (rectangles, 8x8 bitmap text) in pixel coordinates of the current target.
 */
#ifndef VSTEST_GFX_H
#define VSTEST_GFX_H

#include "common.h"

#include <psp2/gxm.h>
#include <psp2/types.h>

#define DISPLAY_WIDTH 960
#define DISPLAY_HEIGHT 544
#define DISPLAY_STRIDE 960
#define DISPLAY_BUFFER_COUNT 3

/* Colours are packed as 0xAABBGGRR (byte 0 is red), the layout of U8U8U8U8_ABGR / A8B8G8R8. */
#define RGBA(r, g, b, a) \
    ((uint32_t)(r) | ((uint32_t)(g) << 8) | ((uint32_t)(b) << 16) | ((uint32_t)(a) << 24))
#define COLOR_R(c) ((int)((c) & 0xFF))
#define COLOR_G(c) ((int)(((c) >> 8) & 0xFF))
#define COLOR_B(c) ((int)(((c) >> 16) & 0xFF))
#define COLOR_A(c) ((int)(((c) >> 24) & 0xFF))

typedef struct ColorVertex
{
    float x;
    float y;
    float z;
    uint32_t color;
} ColorVertex;

typedef struct TextureVertex
{
    float x;
    float y;
    float z;
    float u;
    float v;
} TextureVertex;

typedef enum BlendMode
{
    BLEND_NONE = 0,
    BLEND_ALPHA,
    BLEND_ADD,
    BLEND_MULTIPLY,
    BLEND_MASK_RED,
    BLEND_MASK_NONE,
    BLEND_COUNT
} BlendMode;

typedef struct Offscreen
{
    int width;
    int height;
    bool msaa;
    int bytesPerPixel;
    SceUID colorUid;
    void *colorData;
    SceUID depthUid;
    void *depthData;
    SceGxmColorSurface colorSurface;
    SceGxmDepthStencilSurface depthSurface;
    SceGxmRenderTarget *renderTarget;
} Offscreen;

bool gfx_init(void);
void gfx_shutdown(void);
SceGxmContext *gfx_context(void);
/* The shader patcher the vita2d programs were registered with (for programs a case makes itself). */
SceGxmShaderPatcher *gfx_shader_patcher(void);

/* GPU-visible memory, mapped for reads and writes (cdram: video memory, else uncached main memory). */
void *gfx_alloc_gpu(size_t size, bool cdram, SceUID *uid);
void gfx_free_gpu(SceUID uid, void *data);

/* Per-frame scratch memory (vertices); reset after each finished scene. */
void *gfx_frame_alloc(size_t size, size_t alignment);

/* Display frame: begins the scene and clears it; frame_end also lets the common dialogs draw. */
void gfx_frame_begin(uint32_t clearColor);
void gfx_frame_end(void);
/* Ends and queues the frame without waiting for the GPU, as a game does (gfx_frame_end calls sceGxmFinish). */
void gfx_frame_end_queued(void);
uint64_t gfx_frame_count(void);

/* Scenes into the colour buffer the display shows now (its sync object): on the console the vertex phase of such a
 * scene runs at its end (the kick) and only the fragment phase waits for the display to flip away from the buffer
 * (gfx_flip_away, which queues the back buffer and waits for the GPU). gfx_front_pixels is that buffer's memory. */
void gfx_front_scene_begin(void);
void gfx_front_scene_end(void);
void gfx_flip_away(void);
const volatile uint32_t *gfx_front_pixels(void);

/* Colour vertices in pixel coordinates of the current target written to `out` in device coordinates, and triangles
 * drawn straight from such vertices in memory the caller keeps (no per-draw copy, as a game's static vertex buffer). */
void gfx_color_vertices_to_device(ColorVertex *out, const ColorVertex *vertices, int count);
void gfx_draw_color_buffer(const ColorVertex *deviceVertices, int count, SceGxmPrimitiveType primitive);
/* The same with the caller's own 16-bit index buffer (GPU memory the caller keeps). */
void gfx_draw_color_indexed(const ColorVertex *deviceVertices, const uint16_t *indices, int count,
                            SceGxmPrimitiveType primitive);

/* Offscreen target (A8B8G8R8 linear colour, S8D24 depth/stencil); begin/end wrap one scene and end waits for the GPU. */
bool gfx_offscreen_create(Offscreen *target, int width, int height, bool msaa);
void gfx_offscreen_destroy(Offscreen *target);
void gfx_offscreen_begin(Offscreen *target);
void gfx_offscreen_end(Offscreen *target);
uint32_t gfx_offscreen_pixel(const Offscreen *target, int x, int y);

/* Offscreen A8B8G8R8 target with a TILED colour surface (32x32-pixel tiles in memory; width a multiple of 32), for
 * render-to-texture through tiled textures. gfx_offscreen_pixel does not apply to it: sample it instead. */
bool gfx_offscreen_create_tiled(Offscreen *target, int width, int height);

/* Offscreen target of another linear colour format, 4 or 8 bytes per pixel (32-bit or 64-bit output registers),
 * single-sampled; gfx_offscreen_word reads the 32-bit words of a pixel (word 0 is the low address). */
bool gfx_offscreen_create_format(Offscreen *target, int width, int height, SceGxmColorFormat format,
                                 int bytesPerPixel);
uint32_t gfx_offscreen_word(const Offscreen *target, int x, int y, int word);
/* The internal resolution of the run (VSTEST_RES_SCALE_PATH), 1 without the file (a console). */
float gfx_res_scale(void);

/* A fragment program from a GXP the caller keeps alive, made for the colour vertex program without blending (NULL on
 * failure; the failure is logged). The GXP is registered with the shader patcher on its first use. */
SceGxmFragmentProgram *gfx_custom_fragment_program(const SceGxmProgram *program, const char *name,
                                                   SceGxmOutputRegisterFormat outputFormat);
/* A rectangle drawn with the colour vertex program and the given fragment program. */
void gfx_draw_rect_with(SceGxmFragmentProgram *fragment, float x, float y, float width, float height);
/* The same rectangle "copies" times in ONE draw (two triangles a copy, all overlapping). */
void gfx_draw_rect_repeat_with(SceGxmFragmentProgram *fragment, float x, float y, float width, float height, int copies);

/* State of the current scene. */
void gfx_set_blend(BlendMode mode);
void gfx_reset_state(void);

/* Drawing in pixel coordinates of the current target; z is in normalised device units (-1 near .. 1 far). */
void gfx_clear(uint32_t color);
void gfx_draw_color(const ColorVertex *vertices, int count, SceGxmPrimitiveType primitive);
void gfx_draw_textured(const TextureVertex *vertices, int count, SceGxmPrimitiveType primitive,
                       const SceGxmTexture *texture, bool tinted, uint32_t tintColor);
void gfx_draw_rect(float x, float y, float width, float height, uint32_t color);
void gfx_draw_rect_z(float x, float y, float width, float height, float z, uint32_t color);
void gfx_draw_text(float x, float y, int scale, uint32_t color, const char *text);
void gfx_printf(float x, float y, int scale, uint32_t color, const char *format, ...)
    __attribute__((format(printf, 5, 6)));

/* Triangles in one-sample targets through a programmable-blending fragment program (it reads the surface colour, as a
 * game's blending program does) that outputs the vertex colour; false when the program could not be made. */
bool gfx_draw_color_fetch(const ColorVertex *vertices, int count);

/* A fragment program for the colour vertex program from a GXP the caller keeps alive (U8x4 output, no blending,
 * the current target's sample count; NULL on failure, which is logged), and a rectangle drawn with it at clip z. */
SceGxmFragmentProgram *gfx_color_program_from(const SceGxmProgram *program, const char *name);
void gfx_draw_rect_z_program(SceGxmFragmentProgram *fragment, float x, float y, float width, float height, float z,
                             uint32_t color);

/* Triangles whose vertex program copies the position (clip x, y, z, w) and texture coordinate (u, v, 0, 1) straight
 * from F32x4 attributes, 8 floats per vertex, with the plain texture fragment program: a post-processing quad placed by
 * its vertices; false when the program could not be made. */
bool gfx_draw_textured_clip(const float *vertices, int count, const SceGxmTexture *texture);
/* The same with the caller's own fragment program (gfx_custom_fragment_program). */
bool gfx_draw_textured_clip_with(SceGxmFragmentProgram *fragment, const float *vertices, int count,
                                 const SceGxmTexture *texture);
/* Draws triangles given in clip coordinates (x, y, z, w per vertex) in one colour through a vertex program with the
 * user clip planes `planes` (vertex outputs 1 bits 0-7) whose distances are the vertex components in plane order. */
bool gfx_draw_clip_planes(uint32_t planes, const float *clipVertices, int count, uint32_t color);
/* Draws points given in clip coordinates (x, y, z, w per vertex) with the given fragment program and texture in unit 0;
 * the size of each point in pixels is its x (before the division by w). */
bool gfx_draw_points_with(SceGxmFragmentProgram *fragment, const float *clipVertices, int count, const SceGxmTexture *texture);

/* The same triangles (only x, y, z and u, v read) through the precompiled texture vertex program, which transforms the
 * position by its uniform matrix (float4(position, 1) * wvp, identity here), as Table Top Tanks' bloom programs do. */
bool gfx_draw_textured_clip_matrix(const float *vertices, int count, const SceGxmTexture *texture);

/* sceGxmPrecomputedVertexStateSetAllUniformBuffers on a precomputed vertex state of the colour vertex program:
 * the results for a NULL state, a NULL array and a valid call with the 14 buffer pointers (false when the state
 * could not be made). */
bool gfx_precomputed_set_all_uniform_buffers(int results[3]);

/* One quad drawn with sceGxmDrawPrecomputed from a precomputed draw and a precomputed fragment state made once. */
typedef struct PrecomputedQuad
{
    SceGxmPrecomputedFragmentState state __attribute__((aligned(16)));
    SceGxmPrecomputedDraw draw __attribute__((aligned(16)));
    void *extra;
    SceUID extraUid;
} PrecomputedQuad;

/* Makes both for the textured programs and the current blending (inside a scene; false when a call failed). */
bool gfx_precomputed_quad_create(PrecomputedQuad *quad);

/* Writes the texture into the state and the six vertices' stream into the draw, and draws. The GPU reads both until it is
 * done: one call per scene, with sceGxmFinish between them. */
bool gfx_precomputed_quad_draw(PrecomputedQuad *quad, const TextureVertex *vertices, const SceGxmTexture *texture);

void gfx_precomputed_quad_free(PrecomputedQuad *quad);

#endif
