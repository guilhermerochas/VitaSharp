/*
 * Graphics (sceGxm, drawn offscreen and read back by the CPU after sceGxmFinish):
 * clears, primitives (triangles, strips, fans, lines), vertex colour interpolation, culling, texture formats in
 * linear / strided / swizzled / tiled layouts (raw, packed, float, palette and block-compressed), samplers (filters,
 * address modes, mipmaps), blending and colour masks, depth, stencil, render-to-texture and 4x MSAA.
 *
 * Swizzled layout: Morton order with y in bit 0 and x in bit 1 (as Vita3K decodes it). Tiled layout: 32x32 texel
 * tiles stored row by row, texels inside a tile row by row. Both are what this test expects and are confirmed or
 * refuted by running it on a real console.
 */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define TEX_SIZE 64
#define BLOCK_SIZE 16
#define BLOCKS_PER_ROW (TEX_SIZE / BLOCK_SIZE)
#define BLOCK_COUNT (BLOCKS_PER_ROW * BLOCKS_PER_ROW)
#define STRIDED_TEXELS 80
#define TEXTURE_MEMORY_SIZE (TEX_SIZE * STRIDED_TEXELS * 8 + 4096)

typedef enum TextureLayout
{
    LAYOUT_LINEAR = 0,
    LAYOUT_STRIDED,
    LAYOUT_SWIZZLED,
    LAYOUT_TILED
} TextureLayout;

typedef enum TexelKind
{
    KIND_ABGR8 = 0,
    KIND_ARGB8,
    KIND_X8_1BGR,
    KIND_BGR8,
    KIND_565_RGB,
    KIND_565_BGR,
    KIND_4444_ARGB,
    KIND_1555_ARGB,
    KIND_2101010_ABGR,
    KIND_U8_1RRR,
    KIND_U8U8_00GR,
    KIND_F16X4_ABGR,
    KIND_P8_ABGR,
    KIND_P4_ABGR,
    KIND_BC1,
    KIND_BC2,
    KIND_BC3,
    KIND_ETC1
} TexelKind;

typedef struct TextureCase
{
    const char *name;
    SceGxmTextureFormat format;
    TexelKind kind;
    TextureLayout layout;
} TextureCase;

static const TextureCase TEXTURE_CASES[] = {
    {"tex_ABGR8_linear", SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, KIND_ABGR8, LAYOUT_LINEAR},
    {"tex_ABGR8_strided", SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, KIND_ABGR8, LAYOUT_STRIDED},
    {"tex_ABGR8_swizzled", SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, KIND_ABGR8, LAYOUT_SWIZZLED},
    {"tex_ABGR8_tiled", SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, KIND_ABGR8, LAYOUT_TILED},
    {"tex_ARGB8_linear", SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ARGB, KIND_ARGB8, LAYOUT_LINEAR},
    {"tex_X8_1BGR_linear", SCE_GXM_TEXTURE_FORMAT_X8U8U8U8_1BGR, KIND_X8_1BGR, LAYOUT_LINEAR},
    {"tex_U8U8U8_BGR_linear", SCE_GXM_TEXTURE_FORMAT_U8U8U8_BGR, KIND_BGR8, LAYOUT_LINEAR},
    {"tex_565_RGB_linear", SCE_GXM_TEXTURE_FORMAT_U5U6U5_RGB, KIND_565_RGB, LAYOUT_LINEAR},
    {"tex_565_RGB_swizzled", SCE_GXM_TEXTURE_FORMAT_U5U6U5_RGB, KIND_565_RGB, LAYOUT_SWIZZLED},
    {"tex_565_RGB_tiled", SCE_GXM_TEXTURE_FORMAT_U5U6U5_RGB, KIND_565_RGB, LAYOUT_TILED},
    {"tex_565_BGR_linear", SCE_GXM_TEXTURE_FORMAT_U5U6U5_BGR, KIND_565_BGR, LAYOUT_LINEAR},
    {"tex_4444_ARGB_linear", SCE_GXM_TEXTURE_FORMAT_U4U4U4U4_ARGB, KIND_4444_ARGB, LAYOUT_LINEAR},
    {"tex_1555_ARGB_linear", SCE_GXM_TEXTURE_FORMAT_U1U5U5U5_ARGB, KIND_1555_ARGB, LAYOUT_LINEAR},
    {"tex_2101010_ABGR_linear", SCE_GXM_TEXTURE_FORMAT_U2U10U10U10_ABGR, KIND_2101010_ABGR, LAYOUT_LINEAR},
    {"tex_U8_1RRR_linear", SCE_GXM_TEXTURE_FORMAT_U8_1RRR, KIND_U8_1RRR, LAYOUT_LINEAR},
    {"tex_U8_1RRR_swizzled", SCE_GXM_TEXTURE_FORMAT_U8_1RRR, KIND_U8_1RRR, LAYOUT_SWIZZLED},
    {"tex_U8_1RRR_tiled", SCE_GXM_TEXTURE_FORMAT_U8_1RRR, KIND_U8_1RRR, LAYOUT_TILED},
    {"tex_U8U8_00GR_linear", SCE_GXM_TEXTURE_FORMAT_U8U8_00GR, KIND_U8U8_00GR, LAYOUT_LINEAR},
    {"tex_F16x4_ABGR_linear", SCE_GXM_TEXTURE_FORMAT_F16F16F16F16_ABGR, KIND_F16X4_ABGR, LAYOUT_LINEAR},
    {"tex_F16x4_ABGR_swizzled", SCE_GXM_TEXTURE_FORMAT_F16F16F16F16_ABGR, KIND_F16X4_ABGR, LAYOUT_SWIZZLED},
    {"tex_P8_ABGR_linear", SCE_GXM_TEXTURE_FORMAT_P8_ABGR, KIND_P8_ABGR, LAYOUT_LINEAR},
    {"tex_P8_ABGR_swizzled", SCE_GXM_TEXTURE_FORMAT_P8_ABGR, KIND_P8_ABGR, LAYOUT_SWIZZLED},
    {"tex_P4_ABGR_linear", SCE_GXM_TEXTURE_FORMAT_P4_ABGR, KIND_P4_ABGR, LAYOUT_LINEAR},
    {"tex_UBC1_linear", SCE_GXM_TEXTURE_FORMAT_UBC1_ABGR, KIND_BC1, LAYOUT_LINEAR},
    {"tex_UBC1_swizzled", SCE_GXM_TEXTURE_FORMAT_UBC1_ABGR, KIND_BC1, LAYOUT_SWIZZLED},
    {"tex_UBC2_linear", SCE_GXM_TEXTURE_FORMAT_UBC2_ABGR, KIND_BC2, LAYOUT_LINEAR},
    {"tex_UBC3_linear", SCE_GXM_TEXTURE_FORMAT_UBC3_ABGR, KIND_BC3, LAYOUT_LINEAR},
    {"tex_ETC1_linear", SCE_GXM_TEXTURE_FORMAT_ETC1_1BGR, KIND_ETC1, LAYOUT_LINEAR},
};

/* 16 block colours (RGBA); the grey and two-channel formats use a ramp instead. */
static const uint8_t BLOCK_COLORS[BLOCK_COUNT][4] = {
    {255, 0, 0, 255},     {0, 255, 0, 255},     {0, 0, 255, 255},   {255, 255, 0, 255},
    {255, 0, 255, 255},   {0, 255, 255, 255},   {255, 255, 255, 255}, {0, 0, 0, 255},
    {128, 0, 0, 128},     {0, 128, 0, 128},     {0, 0, 128, 128},   {128, 128, 0, 255},
    {128, 0, 128, 255},   {0, 128, 128, 255},   {128, 128, 128, 128}, {64, 192, 32, 255},
};

static SceUID g_textureUid = -1;
static uint8_t *g_textureMemory;
static uint8_t g_linearElements[TEX_SIZE * TEX_SIZE * 8];

static bool uses_ramp(TexelKind kind)
{
    return kind == KIND_U8_1RRR || kind == KIND_U8U8_00GR;
}

static void source_color(TexelKind kind, int block, uint8_t rgba[4])
{
    if (uses_ramp(kind))
    {
        rgba[0] = (uint8_t)(block * 17);
        rgba[1] = (uint8_t)(255 - block * 17);
        rgba[2] = 0;
        rgba[3] = 255;
        return;
    }
    memcpy(rgba, BLOCK_COLORS[block], 4);
}

static int quantize(int value, int bits)
{
    int maximum = (1 << bits) - 1;
    return (value * maximum + 127) / 255;
}

static int expand(int quantized, int bits)
{
    int maximum = (1 << bits) - 1;
    return (quantized * 255 + maximum / 2) / maximum;
}

static uint16_t float_to_half(float value)
{
    uint32_t bits;
    memcpy(&bits, &value, sizeof(bits));
    uint32_t sign = (bits >> 16) & 0x8000u;
    int exponent = (int)((bits >> 23) & 0xFF) - 127 + 15;
    uint32_t mantissa = bits & 0x7FFFFFu;
    if (exponent <= 0)
    {
        return (uint16_t)sign;
    }
    if (exponent >= 31)
    {
        return (uint16_t)(sign | 0x7C00u);
    }
    return (uint16_t)(sign | ((uint32_t)exponent << 10) | (mantissa >> 13));
}

static uint16_t pack_565(const uint8_t rgba[4], bool redHigh)
{
    int r = quantize(rgba[0], 5);
    int g = quantize(rgba[1], 6);
    int b = quantize(rgba[2], 5);
    if (redHigh)
    {
        return (uint16_t)((r << 11) | (g << 5) | b);
    }
    return (uint16_t)((b << 11) | (g << 5) | r);
}

static void expected_565(const uint8_t rgba[4], uint8_t out[4])
{
    out[0] = (uint8_t)expand(quantize(rgba[0], 5), 5);
    out[1] = (uint8_t)expand(quantize(rgba[1], 6), 6);
    out[2] = (uint8_t)expand(quantize(rgba[2], 5), 5);
    out[3] = 255;
}

static int etc1_base(int value)
{
    int quantized = quantize(value, 4);
    return (quantized << 4) | quantized;
}

/* Bytes per element: a texel, or a 4x4 block for the compressed formats; 0 for P4 (two texels per byte). */
static int element_bytes(TexelKind kind)
{
    switch (kind)
    {
        case KIND_ABGR8:
        case KIND_ARGB8:
        case KIND_X8_1BGR:
        case KIND_2101010_ABGR:
            return 4;
        case KIND_BGR8:
            return 3;
        case KIND_565_RGB:
        case KIND_565_BGR:
        case KIND_4444_ARGB:
        case KIND_1555_ARGB:
        case KIND_U8U8_00GR:
            return 2;
        case KIND_U8_1RRR:
        case KIND_P8_ABGR:
            return 1;
        case KIND_F16X4_ABGR:
            return 8;
        case KIND_BC1:
        case KIND_ETC1:
            return 8;
        case KIND_BC2:
        case KIND_BC3:
            return 16;
        case KIND_P4_ABGR:
            return 0;
    }
    return 4;
}

static bool is_block_compressed(TexelKind kind)
{
    return kind == KIND_BC1 || kind == KIND_BC2 || kind == KIND_BC3 || kind == KIND_ETC1;
}

static void put16(uint8_t *out, uint16_t value)
{
    out[0] = (uint8_t)(value & 0xFF);
    out[1] = (uint8_t)(value >> 8);
}

static void put32(uint8_t *out, uint32_t value)
{
    out[0] = (uint8_t)(value & 0xFF);
    out[1] = (uint8_t)((value >> 8) & 0xFF);
    out[2] = (uint8_t)((value >> 16) & 0xFF);
    out[3] = (uint8_t)(value >> 24);
}

/* Encodes one texel (or one solid 4x4 block) of the given colour. */
static void encode_element(TexelKind kind, const uint8_t rgba[4], int paletteIndex, uint8_t *out)
{
    uint32_t r = rgba[0];
    uint32_t g = rgba[1];
    uint32_t b = rgba[2];
    uint32_t a = rgba[3];
    switch (kind)
    {
        case KIND_ABGR8:
            put32(out, r | (g << 8) | (b << 16) | (a << 24));
            break;
        case KIND_ARGB8:
            put32(out, b | (g << 8) | (r << 16) | (a << 24));
            break;
        case KIND_X8_1BGR:
            put32(out, r | (g << 8) | (b << 16));
            break;
        case KIND_BGR8:
            out[0] = (uint8_t)r;
            out[1] = (uint8_t)g;
            out[2] = (uint8_t)b;
            break;
        case KIND_565_RGB:
            put16(out, pack_565(rgba, true));
            break;
        case KIND_565_BGR:
            put16(out, pack_565(rgba, false));
            break;
        case KIND_4444_ARGB:
            put16(out, (uint16_t)((quantize((int)a, 4) << 12) | (quantize((int)r, 4) << 8) |
                                  (quantize((int)g, 4) << 4) | quantize((int)b, 4)));
            break;
        case KIND_1555_ARGB:
            put16(out, (uint16_t)((quantize((int)a, 1) << 15) | (quantize((int)r, 5) << 10) |
                                  (quantize((int)g, 5) << 5) | quantize((int)b, 5)));
            break;
        case KIND_2101010_ABGR:
            put32(out, ((uint32_t)quantize((int)a, 2) << 30) | ((uint32_t)quantize((int)b, 10) << 20) |
                           ((uint32_t)quantize((int)g, 10) << 10) | (uint32_t)quantize((int)r, 10));
            break;
        case KIND_U8_1RRR:
            out[0] = (uint8_t)r;
            break;
        case KIND_U8U8_00GR:
            out[0] = (uint8_t)r;
            out[1] = (uint8_t)g;
            break;
        case KIND_F16X4_ABGR:
            put16(out + 0, float_to_half((float)r / 255.0f));
            put16(out + 2, float_to_half((float)g / 255.0f));
            put16(out + 4, float_to_half((float)b / 255.0f));
            put16(out + 6, float_to_half((float)a / 255.0f));
            break;
        case KIND_P8_ABGR:
            out[0] = (uint8_t)paletteIndex;
            break;
        case KIND_P4_ABGR:
            break;
        case KIND_BC1:
        {
            uint16_t color = pack_565(rgba, true);
            put16(out + 0, color);
            put16(out + 2, color);
            put32(out + 4, 0);
            break;
        }
        case KIND_BC2:
        {
            uint8_t alphaNibble = (uint8_t)quantize((int)a, 4);
            uint8_t alphaByte = (uint8_t)((alphaNibble << 4) | alphaNibble);
            memset(out, alphaByte, 8);
            uint16_t color = pack_565(rgba, true);
            put16(out + 8, color);
            put16(out + 10, color);
            put32(out + 12, 0);
            break;
        }
        case KIND_BC3:
        {
            out[0] = (uint8_t)a;
            out[1] = (uint8_t)a;
            memset(out + 2, 0, 6);
            uint16_t color = pack_565(rgba, true);
            put16(out + 8, color);
            put16(out + 10, color);
            put32(out + 12, 0);
            break;
        }
        case KIND_ETC1:
        {
            /* Individual mode, both halves the same 4-bit colour, codeword 0, every pixel index 0 (+2). The SGX reads
               each 32-bit word of the Khronos block little-endian (vitaGL byte-swaps each word when it uploads ETC1):
               the colour word R, G, B, flags is stored flags, B, G, R. */
            int qr = quantize((int)r, 4);
            int qg = quantize((int)g, 4);
            int qb = quantize((int)b, 4);
            out[3] = (uint8_t)((qr << 4) | qr);
            out[2] = (uint8_t)((qg << 4) | qg);
            out[1] = (uint8_t)((qb << 4) | qb);
            out[0] = 0;
            out[4] = 0;
            out[5] = 0;
            out[6] = 0;
            out[7] = 0;
            break;
        }
    }
}

static int clamp_byte(int value)
{
    if (value < 0)
    {
        return 0;
    }
    if (value > 255)
    {
        return 255;
    }
    return value;
}

/* The colour the GPU should return for a texel encoded from rgba. */
static void expected_color(TexelKind kind, const uint8_t rgba[4], uint8_t out[4])
{
    switch (kind)
    {
        case KIND_ABGR8:
        case KIND_ARGB8:
        case KIND_P8_ABGR:
        case KIND_P4_ABGR:
        case KIND_F16X4_ABGR:
            memcpy(out, rgba, 4);
            break;
        case KIND_X8_1BGR:
        case KIND_BGR8:
            out[0] = rgba[0];
            out[1] = rgba[1];
            out[2] = rgba[2];
            out[3] = 255;
            break;
        case KIND_565_RGB:
        case KIND_565_BGR:
        case KIND_BC1:
            expected_565(rgba, out);
            break;
        case KIND_BC2:
            expected_565(rgba, out);
            out[3] = (uint8_t)expand(quantize(rgba[3], 4), 4);
            break;
        case KIND_BC3:
            expected_565(rgba, out);
            out[3] = rgba[3];
            break;
        case KIND_4444_ARGB:
            for (int channel = 0; channel < 4; channel++)
            {
                out[channel] = (uint8_t)expand(quantize(rgba[channel], 4), 4);
            }
            break;
        case KIND_1555_ARGB:
            for (int channel = 0; channel < 3; channel++)
            {
                out[channel] = (uint8_t)expand(quantize(rgba[channel], 5), 5);
            }
            out[3] = (uint8_t)expand(quantize(rgba[3], 1), 1);
            break;
        case KIND_2101010_ABGR:
            for (int channel = 0; channel < 3; channel++)
            {
                out[channel] = (uint8_t)expand(quantize(rgba[channel], 10), 10);
            }
            out[3] = (uint8_t)expand(quantize(rgba[3], 2), 2);
            break;
        case KIND_U8_1RRR:
            out[0] = rgba[0];
            out[1] = rgba[0];
            out[2] = rgba[0];
            out[3] = 255;
            break;
        case KIND_U8U8_00GR:
            out[0] = rgba[0];
            out[1] = rgba[1];
            out[2] = 0;
            out[3] = 0;
            break;
        case KIND_ETC1:
            out[0] = (uint8_t)clamp_byte(etc1_base(rgba[0]) + 2);
            out[1] = (uint8_t)clamp_byte(etc1_base(rgba[1]) + 2);
            out[2] = (uint8_t)clamp_byte(etc1_base(rgba[2]) + 2);
            out[3] = 255;
            break;
    }
}

static int tolerance_for(TexelKind kind)
{
    if (kind == KIND_F16X4_ABGR || kind == KIND_ETC1)
    {
        return 8;
    }
    return 4;
}

static uint32_t part1by1(uint32_t value)
{
    value &= 0x0000FFFFu;
    value = (value ^ (value << 8)) & 0x00FF00FFu;
    value = (value ^ (value << 4)) & 0x0F0F0F0Fu;
    value = (value ^ (value << 2)) & 0x33333333u;
    value = (value ^ (value << 1)) & 0x55555555u;
    return value;
}

/* Element index of (x, y) in a square power-of-two swizzled image: y in bit 0, x in bit 1. */
static uint32_t morton_index(uint32_t x, uint32_t y)
{
    return part1by1(y) | (part1by1(x) << 1);
}

static uint32_t tiled_index(uint32_t x, uint32_t y, uint32_t widthElements)
{
    uint32_t tilesPerRow = (widthElements + 31) / 32;
    uint32_t tile = (x / 32) + (y / 32) * tilesPerRow;
    uint32_t inside = (x % 32) + (y % 32) * 32;
    return tile * 1024 + inside;
}

/* Builds the texture memory for a case; returns false when the case cannot be built. */
static bool build_texture(const TextureCase *testCase, SceGxmTexture *texture, uint32_t *palette)
{
    TexelKind kind = testCase->kind;
    memset(g_textureMemory, 0, TEXTURE_MEMORY_SIZE);
    bool compressed = is_block_compressed(kind);
    int elementSize = element_bytes(kind);
    int elementsPerRow = compressed ? TEX_SIZE / 4 : TEX_SIZE;
    int elementTexels = compressed ? 4 : 1;

    if (kind == KIND_P8_ABGR || kind == KIND_P4_ABGR)
    {
        for (int block = 0; block < BLOCK_COUNT; block++)
        {
            uint8_t rgba[4];
            source_color(kind, block, rgba);
            palette[block] = RGBA(rgba[0], rgba[1], rgba[2], rgba[3]);
        }
    }

    if (kind == KIND_P4_ABGR)
    {
        for (int y = 0; y < TEX_SIZE; y++)
        {
            for (int x = 0; x < TEX_SIZE; x++)
            {
                int block = (y / BLOCK_SIZE) * BLOCKS_PER_ROW + (x / BLOCK_SIZE);
                uint8_t *byte = &g_textureMemory[(y * TEX_SIZE + x) / 2];
                if ((x & 1) == 0)
                {
                    *byte = (uint8_t)((*byte & 0xF0) | block);
                }
                else
                {
                    *byte = (uint8_t)((*byte & 0x0F) | (block << 4));
                }
            }
        }
    }
    else
    {
        for (int elementY = 0; elementY < elementsPerRow; elementY++)
        {
            for (int elementX = 0; elementX < elementsPerRow; elementX++)
            {
                int texelX = elementX * elementTexels;
                int texelY = elementY * elementTexels;
                int block = (texelY / BLOCK_SIZE) * BLOCKS_PER_ROW + (texelX / BLOCK_SIZE);
                uint8_t rgba[4];
                source_color(kind, block, rgba);
                uint8_t *linear = &g_linearElements[(elementY * elementsPerRow + elementX) * elementSize];
                encode_element(kind, rgba, block, linear);
            }
        }
        int strideElements = testCase->layout == LAYOUT_STRIDED ? STRIDED_TEXELS : elementsPerRow;
        for (int elementY = 0; elementY < elementsPerRow; elementY++)
        {
            for (int elementX = 0; elementX < elementsPerRow; elementX++)
            {
                uint32_t destination;
                if (testCase->layout == LAYOUT_SWIZZLED)
                {
                    destination = morton_index((uint32_t)elementX, (uint32_t)elementY);
                }
                else if (testCase->layout == LAYOUT_TILED)
                {
                    destination = tiled_index((uint32_t)elementX, (uint32_t)elementY, (uint32_t)elementsPerRow);
                }
                else
                {
                    destination = (uint32_t)(elementY * strideElements + elementX);
                }
                memcpy(&g_textureMemory[destination * (uint32_t)elementSize],
                       &g_linearElements[(elementY * elementsPerRow + elementX) * elementSize], (size_t)elementSize);
            }
        }
    }

    int initResult;
    if (testCase->layout == LAYOUT_SWIZZLED)
    {
        initResult = sceGxmTextureInitSwizzled(texture, g_textureMemory, testCase->format, TEX_SIZE, TEX_SIZE, 0);
    }
    else if (testCase->layout == LAYOUT_TILED)
    {
        initResult = sceGxmTextureInitTiled(texture, g_textureMemory, testCase->format, TEX_SIZE, TEX_SIZE, 0);
    }
    else if (testCase->layout == LAYOUT_STRIDED)
    {
        initResult = sceGxmTextureInitLinearStrided(texture, g_textureMemory, testCase->format, TEX_SIZE, TEX_SIZE,
                                                    STRIDED_TEXELS * (unsigned int)elementSize);
    }
    else
    {
        initResult = sceGxmTextureInitLinear(texture, g_textureMemory, testCase->format, TEX_SIZE, TEX_SIZE, 0);
    }
    if (initResult < 0)
    {
        result_add(AREA, testCase->name, RESULT_FAIL, "texture init 0x%08X", (unsigned int)initResult);
        return false;
    }
    if (kind == KIND_P8_ABGR || kind == KIND_P4_ABGR)
    {
        sceGxmTextureSetPalette(texture, palette);
    }
    sceGxmTextureSetMinFilter(texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(texture, SCE_GXM_TEXTURE_FILTER_POINT);
    return true;
}

static void draw_textured_quad(float x, float y, float width, float height, float u0, float v0, float u1,
                               float v1, const SceGxmTexture *texture)
{
    TextureVertex vertices[6];
    vertices[0] = (TextureVertex){x, y, 0.0f, u0, v0};
    vertices[1] = (TextureVertex){x + width, y, 0.0f, u1, v0};
    vertices[2] = (TextureVertex){x, y + height, 0.0f, u0, v1};
    vertices[3] = (TextureVertex){x + width, y, 0.0f, u1, v0};
    vertices[4] = (TextureVertex){x + width, y + height, 0.0f, u1, v1};
    vertices[5] = (TextureVertex){x, y + height, 0.0f, u0, v1};
    gfx_draw_textured(vertices, 6, SCE_GXM_PRIMITIVE_TRIANGLES, texture, false, 0);
}

static bool color_near(uint32_t actual, int r, int g, int b, int a, int tolerance)
{
    return abs(COLOR_R(actual) - r) <= tolerance && abs(COLOR_G(actual) - g) <= tolerance &&
           abs(COLOR_B(actual) - b) <= tolerance && (a < 0 || abs(COLOR_A(actual) - a) <= tolerance);
}

static void run_texture_case(Offscreen *target, const TextureCase *testCase, uint32_t *palette)
{
    SceGxmTexture texture;
    if (!build_texture(testCase, &texture, palette))
    {
        return;
    }
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(1, 2, 3, 4));
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
    gfx_offscreen_end(target);

    int mismatches = 0;
    int firstBlock = -1;
    uint32_t firstActual = 0;
    uint8_t firstWanted[4] = {0, 0, 0, 0};
    for (int block = 0; block < BLOCK_COUNT; block++)
    {
        int x = (block % BLOCKS_PER_ROW) * BLOCK_SIZE + BLOCK_SIZE / 2;
        int y = (block / BLOCKS_PER_ROW) * BLOCK_SIZE + BLOCK_SIZE / 2;
        uint8_t rgba[4];
        uint8_t wanted[4];
        source_color(testCase->kind, block, rgba);
        expected_color(testCase->kind, rgba, wanted);
        uint32_t actual = gfx_offscreen_pixel(target, x, y);
        if (!color_near(actual, wanted[0], wanted[1], wanted[2], wanted[3], tolerance_for(testCase->kind)))
        {
            if (firstBlock < 0)
            {
                firstBlock = block;
                firstActual = actual;
                memcpy(firstWanted, wanted, 4);
            }
            mismatches++;
        }
    }
    if (mismatches == 0)
    {
        result_add(AREA, testCase->name, RESULT_OK, "16/16 blocks");
    }
    else
    {
        result_add(AREA, testCase->name, RESULT_FAIL, "%d/16 wrong; b%d got %08X want %02X%02X%02X%02X", mismatches,
                   firstBlock, (unsigned int)firstActual, firstWanted[3], firstWanted[2], firstWanted[1],
                   firstWanted[0]);
    }
}

/*
 * PVRTC 4 bpp (PowerVR's format, as the SGX543 samples it): a 64-bit word per 4x4 block, the low 32 bits two
 * modulation bits per texel (texel (x, y) at bit 2 * (y * 4 + x)), the high 32 bits the colours: bit 0 the modulation
 * mode, bits 1-15 colour A (opaque flag in bit 15, RGB554), bits 16-31 colour B (opaque flag in bit 31, RGB555).
 * Every block carries the same colours, so the bilinear blend of the neighbouring blocks' colours gives those colours
 * at every texel whatever the block order is, and the four modulation values of the standard mode (A, 5/8 A + 3/8 B,
 * 3/8 A + 5/8 B, B) are checked one per texel column.
 */
#define PVRTC_A_RED 31
#define PVRTC_A_GREEN 16
#define PVRTC_A_BLUE4 0
#define PVRTC_B_RED 0
#define PVRTC_B_GREEN 8
#define PVRTC_B_BLUE 31

static void check_pvrtc(Offscreen *target)
{
    memset(g_textureMemory, 0, TEXTURE_MEMORY_SIZE);
    uint32_t modulation = 0;
    for (int y = 0; y < 4; y++)
    {
        for (int x = 0; x < 4; x++)
        {
            modulation |= (uint32_t)x << (2 * (y * 4 + x));
        }
    }
    uint32_t colourA = 0x8000u | (PVRTC_A_RED << 10) | (PVRTC_A_GREEN << 5) | (PVRTC_A_BLUE4 << 1);
    uint32_t colourB = 0x8000u | (PVRTC_B_RED << 10) | (PVRTC_B_GREEN << 5) | PVRTC_B_BLUE;
    uint32_t colours = (colourB << 16) | colourA;
    int blockCount = (TEX_SIZE / 4) * (TEX_SIZE / 4);
    for (int block = 0; block < blockCount; block++)
    {
        memcpy(&g_textureMemory[block * 8], &modulation, 4);
        memcpy(&g_textureMemory[block * 8 + 4], &colours, 4);
    }

    SceGxmTexture texture;
    int initResult =
        sceGxmTextureInitSwizzled(&texture, g_textureMemory, SCE_GXM_TEXTURE_FORMAT_PVRT4BPP_ABGR, TEX_SIZE, TEX_SIZE, 0);
    if (initResult < 0)
    {
        result_add(AREA, "tex_PVRT4BPP_swizzled", RESULT_FAIL, "texture init 0x%08X", (unsigned int)initResult);
        return;
    }
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(1, 2, 3, 4));
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
    gfx_offscreen_end(target);

    /* the colours as 8-bit values; blue of A has 4 bits, widened to 5 by repeating its top bit */
    float aRed = PVRTC_A_RED * 255.0f / 31.0f;
    float aGreen = PVRTC_A_GREEN * 255.0f / 31.0f;
    float aBlue = ((PVRTC_A_BLUE4 << 1) | (PVRTC_A_BLUE4 >> 3)) * 255.0f / 31.0f;
    float bRed = PVRTC_B_RED * 255.0f / 31.0f;
    float bGreen = PVRTC_B_GREEN * 255.0f / 31.0f;
    float bBlue = PVRTC_B_BLUE * 255.0f / 31.0f;
    static const int WEIGHTS[4] = {0, 3, 5, 8};
    int mismatches = 0;
    int checked = 0;
    uint32_t firstActual = 0;
    int firstWanted[3] = {0, 0, 0};
    int firstX = -1;
    int firstY = -1;
    for (int blockY = 0; blockY < TEX_SIZE / 4; blockY += 5)
    {
        for (int blockX = 0; blockX < TEX_SIZE / 4; blockX += 3)
        {
            for (int column = 0; column < 4; column++)
            {
                float weight = WEIGHTS[column] / 8.0f;
                int wanted[3] = {
                    (int)(aRed + (bRed - aRed) * weight + 0.5f),
                    (int)(aGreen + (bGreen - aGreen) * weight + 0.5f),
                    (int)(aBlue + (bBlue - aBlue) * weight + 0.5f),
                };
                int x = blockX * 4 + column;
                int y = blockY * 4 + 1;
                uint32_t actual = gfx_offscreen_pixel(target, x, y);
                checked++;
                if (!color_near(actual, wanted[0], wanted[1], wanted[2], 255, 10))
                {
                    if (firstX < 0)
                    {
                        firstX = x;
                        firstY = y;
                        firstActual = actual;
                        memcpy(firstWanted, wanted, sizeof(firstWanted));
                    }
                    mismatches++;
                }
            }
        }
    }
    if (mismatches == 0)
    {
        result_add(AREA, "tex_PVRT4BPP_swizzled", RESULT_OK, "%d/%d texels (4 modulation weights)", checked, checked);
    }
    else
    {
        result_add(AREA, "tex_PVRT4BPP_swizzled", RESULT_FAIL, "%d/%d wrong; (%d,%d) got %08X want FF%02X%02X%02X",
                   mismatches, checked, firstX, firstY, (unsigned int)firstActual, firstWanted[2], firstWanted[1],
                   firstWanted[0]);
    }
}

/*
 * YUV 4:2:0 (video frames): a 64x64 luma plane, then the chroma at half size in each direction, either interleaved
 * in one plane (P2, U then V; V then U for YVU) or in two planes (P3, the U plane then the V plane; V first for YVU).
 * The texture unit converts to RGB with the colour space converter the format names; CSC0 starts as BT.601 standard
 * (studio range: luma 16-235, chroma 16-240), libgxm's default until sceGxmSetYuvProfile changes it. Each 16x16 block
 * carries its own luma and chroma.
 */
typedef struct YuvCase
{
    const char *name;
    SceGxmTextureFormat format;
    bool threePlanes;
    bool vFirst;
} YuvCase;

static const YuvCase YUV_CASES[] = {
    {"tex_YUV420P2_CSC0", SCE_GXM_TEXTURE_FORMAT_YUV420P2_CSC0, false, false},
    {"tex_YVU420P2_CSC0", SCE_GXM_TEXTURE_FORMAT_YVU420P2_CSC0, false, true},
    {"tex_YUV420P3_CSC0", SCE_GXM_TEXTURE_FORMAT_YUV420P3_CSC0, true, false},
    {"tex_YVU420P3_CSC0", SCE_GXM_TEXTURE_FORMAT_YVU420P3_CSC0, true, true},
};

static void yuv_block_samples(int block, int *luma, int *blueDifference, int *redDifference)
{
    *luma = 40 + block * 12;
    *blueDifference = 64 + (block % 4) * 40;
    *redDifference = 200 - (block / 4) * 40;
}

static int round_to_byte(float value)
{
    return clamp_byte((int)floorf(value + 0.5f));
}

/* Draws the YUV texture at g_textureMemory (64x64, format) and checks each 16x16 block against its BT.601 colour. */
static void draw_yuv_blocks(Offscreen *target, const char *name, SceGxmTextureFormat format)
{
    SceGxmTexture texture;
    int initResult = sceGxmTextureInitLinear(&texture, g_textureMemory, format, TEX_SIZE, TEX_SIZE, 0);
    if (initResult < 0)
    {
        result_add(AREA, name, RESULT_FAIL, "texture init 0x%08X", (unsigned int)initResult);
        return;
    }
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(1, 2, 3, 4));
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
    gfx_offscreen_end(target);

    int mismatches = 0;
    int firstBlock = -1;
    uint32_t firstActual = 0;
    int firstWanted[3] = {0, 0, 0};
    for (int block = 0; block < BLOCK_COUNT; block++)
    {
        int luma;
        int blueDifference;
        int redDifference;
        yuv_block_samples(block, &luma, &blueDifference, &redDifference);
        float scaledLuma = 1.164f * (float)(luma - 16);
        float blue = (float)(blueDifference - 128);
        float red = (float)(redDifference - 128);
        int wanted[3] = {
            round_to_byte(scaledLuma + 1.596f * red),
            round_to_byte(scaledLuma - 0.391f * blue - 0.813f * red),
            round_to_byte(scaledLuma + 2.018f * blue),
        };
        int x = (block % BLOCKS_PER_ROW) * BLOCK_SIZE + BLOCK_SIZE / 2;
        int y = (block / BLOCKS_PER_ROW) * BLOCK_SIZE + BLOCK_SIZE / 2;
        uint32_t actual = gfx_offscreen_pixel(target, x, y);
        if (!color_near(actual, wanted[0], wanted[1], wanted[2], 255, 4))
        {
            if (firstBlock < 0)
            {
                firstBlock = block;
                firstActual = actual;
                memcpy(firstWanted, wanted, sizeof(firstWanted));
            }
            mismatches++;
        }
    }
    if (mismatches == 0)
    {
        result_add(AREA, name, RESULT_OK, "16/16 blocks");
    }
    else
    {
        result_add(AREA, name, RESULT_FAIL, "%d/16 wrong; b%d got %08X want FF%02X%02X%02X", mismatches,
                   firstBlock, (unsigned int)firstActual, firstWanted[2], firstWanted[1], firstWanted[0]);
    }
}

static void run_yuv_case(Offscreen *target, const YuvCase *testCase)
{
    memset(g_textureMemory, 0, TEXTURE_MEMORY_SIZE);
    const int chromaSize = TEX_SIZE / 2;
    uint8_t *lumaPlane = g_textureMemory;
    uint8_t *chromaPlanes = g_textureMemory + TEX_SIZE * TEX_SIZE;
    for (int y = 0; y < TEX_SIZE; y++)
    {
        for (int x = 0; x < TEX_SIZE; x++)
        {
            int luma;
            int blueDifference;
            int redDifference;
            yuv_block_samples((y / BLOCK_SIZE) * BLOCKS_PER_ROW + (x / BLOCK_SIZE), &luma, &blueDifference,
                              &redDifference);
            lumaPlane[y * TEX_SIZE + x] = (uint8_t)luma;
        }
    }
    for (int y = 0; y < chromaSize; y++)
    {
        for (int x = 0; x < chromaSize; x++)
        {
            int luma;
            int blueDifference;
            int redDifference;
            yuv_block_samples((y * 2 / BLOCK_SIZE) * BLOCKS_PER_ROW + (x * 2 / BLOCK_SIZE), &luma, &blueDifference,
                              &redDifference);
            uint8_t first = (uint8_t)(testCase->vFirst ? redDifference : blueDifference);
            uint8_t second = (uint8_t)(testCase->vFirst ? blueDifference : redDifference);
            if (testCase->threePlanes)
            {
                chromaPlanes[y * chromaSize + x] = first;
                chromaPlanes[chromaSize * chromaSize + y * chromaSize + x] = second;
            }
            else
            {
                chromaPlanes[y * TEX_SIZE + x * 2] = first;
                chromaPlanes[y * TEX_SIZE + x * 2 + 1] = second;
            }
        }
    }

    draw_yuv_blocks(target, testCase->name, testCase->format);
}

/*
 * YUV 4:2:2 packed (a video decoder's frames, as FIFA Street 2's Vita port shows its movies): two texels share a U and
 * a V in each 4-byte group. libgxm names the order from the most significant byte of the little-endian word down, as
 * every packed format (U8U8U8U8_ABGR has red in byte 0), so memory holds the name reversed, with the first texel's
 * luma in the low half: VYUY is Y0 U Y1 V (the decoders' YUY2), YVYU U Y0 V Y1, UYVY Y0 V Y1 U, YUYV V Y0 U Y1. The
 * blocks are those of the YUV 4:2:0 cases.
 */
typedef struct Yuv422Case
{
    const char *name;
    SceGxmTextureFormat format;
    uint8_t lumaAt;
    uint8_t blueAt;
    uint8_t redAt;
} Yuv422Case;

static const Yuv422Case YUV422_CASES[] = {
    {"tex_YUYV422_CSC0", SCE_GXM_TEXTURE_FORMAT_YUYV422_CSC0, 1, 2, 0},
    {"tex_YVYU422_CSC0", SCE_GXM_TEXTURE_FORMAT_YVYU422_CSC0, 1, 0, 2},
    {"tex_UYVY422_CSC0", SCE_GXM_TEXTURE_FORMAT_UYVY422_CSC0, 0, 3, 1},
    {"tex_VYUY422_CSC0", SCE_GXM_TEXTURE_FORMAT_VYUY422_CSC0, 0, 1, 3},
};

static void run_yuv422_case(Offscreen *target, const Yuv422Case *testCase)
{
    memset(g_textureMemory, 0, TEXTURE_MEMORY_SIZE);
    for (int y = 0; y < TEX_SIZE; y++)
    {
        for (int x = 0; x < TEX_SIZE; x += 2)
        {
            int luma;
            int blueDifference;
            int redDifference;
            yuv_block_samples((y / BLOCK_SIZE) * BLOCKS_PER_ROW + (x / BLOCK_SIZE), &luma, &blueDifference,
                              &redDifference);
            uint8_t *group = g_textureMemory + (y * TEX_SIZE + x) * 2;
            group[testCase->lumaAt] = (uint8_t)luma;
            group[testCase->lumaAt + 2] = (uint8_t)luma;
            group[testCase->blueAt] = (uint8_t)blueDifference;
            group[testCase->redAt] = (uint8_t)redDifference;
        }
    }

    draw_yuv_blocks(target, testCase->name, testCase->format);
}

/*
 * A 48x24 movie picture, whose sides are not powers of two, through sceGxmTextureInitLinear. With a mip count of 1 the
 * luma level takes its power-of-two size (64x32) and the chroma starts after it (Resident Evil Code: Veronica X's movie,
 * green while the chroma was read right after the luma rows); with 0 the chroma follows the luma rows. The samples are
 * BT.601 red; the rest of the memory is zero, which shows as green.
 */
static void run_yuv_planes_case(Offscreen *target, const char *name, bool threePlanes, unsigned int mipCount)
{
    const int width = 48;
    const int height = 24;
    const int chromaSamples = (width / 2) * (height / 2);
    const int chromaOffset = mipCount == 0 ? width * height : 64 * 32;
    const int secondPlane = mipCount == 0 ? chromaSamples : 32 * 16;
    memset(g_textureMemory, 0, TEXTURE_MEMORY_SIZE);
    memset(g_textureMemory, 81, width * height);
    uint8_t *chroma = g_textureMemory + chromaOffset;
    for (int sample = 0; sample < chromaSamples; sample++)
    {
        chroma[threePlanes ? sample : sample * 2] = 90;
        chroma[threePlanes ? secondPlane + sample : sample * 2 + 1] = 240;
    }

    SceGxmTexture texture;
    SceGxmTextureFormat format =
        threePlanes ? SCE_GXM_TEXTURE_FORMAT_YUV420P3_CSC0 : SCE_GXM_TEXTURE_FORMAT_YUV420P2_CSC0;
    int initResult = sceGxmTextureInitLinear(&texture, g_textureMemory, format, width, height, mipCount);
    if (initResult < 0)
    {
        result_add(AREA, name, RESULT_FAIL, "texture init 0x%08X", (unsigned int)initResult);
        return;
    }
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(1, 2, 3, 4));
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, width, height, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
    gfx_offscreen_end(target);
    uint32_t top = gfx_offscreen_pixel(target, 2, 2);
    uint32_t bottom = gfx_offscreen_pixel(target, width - 3, height - 3);
    result_check(AREA, name, color_near(top, 255, 0, 0, 255, 4) && color_near(bottom, 255, 0, 0, 255, 4),
                 "top %08X bottom %08X, want FF0000FF", (unsigned int)top, (unsigned int)bottom);
}

static void check_yuv420(Offscreen *target)
{
    for (size_t index = 0; index < ARRAY_COUNT(YUV_CASES); index++)
    {
        run_yuv_case(target, &YUV_CASES[index]);
    }
    for (size_t index = 0; index < ARRAY_COUNT(YUV422_CASES); index++)
    {
        run_yuv422_case(target, &YUV422_CASES[index]);
    }
    run_yuv_planes_case(target, "tex_YUV420P2_npot_mip0", false, 0);
    run_yuv_planes_case(target, "tex_YUV420P2_npot_mip1", false, 1);
    run_yuv_planes_case(target, "tex_YUV420P3_npot_mip0", true, 0);
    run_yuv_planes_case(target, "tex_YUV420P3_npot_mip1", true, 1);
}

static void check_textures(Offscreen *target)
{
    /* The palette lives after the texel data in the same GPU block (64-byte aligned). */
    uint32_t *palette = (uint32_t *)(g_textureMemory + TEXTURE_MEMORY_SIZE - 1024);
    for (size_t index = 0; index < ARRAY_COUNT(TEXTURE_CASES); index++)
    {
        run_texture_case(target, &TEXTURE_CASES[index], palette);
    }
    check_pvrtc(target);
    check_yuv420(target);
    result_add(AREA, "tex_cube", RESULT_SKIP,
               "needs a samplerCUBE fragment program; no freely distributable shader compiler builds one");
}

/*
 * A programmable-blending draw behind nearer geometry (Persona 4 Golden's Velvet Room: the clouds outside the car,
 * depth LESS without depth write, drawn after the walls). Two walls near (z -0.5, depth write) down the left and right
 * sides, then a full-target triangle farther away (z 0.25) with depth LESS and no write: the walls keep their colour on
 * both sides and the far draw fills only the window between them. With pixel interlock (desktop NVIDIA/Intel) the
 * colour store used to run before the depth test, and the clouds covered both walls. The same scene with the plain
 * colour program is the neighbour that must not change.
 */
static void check_blended_behind_walls(Offscreen *target)
{
    const uint32_t wall = RGBA(255, 0, 0, 255);
    const uint32_t cloud = RGBA(0, 0, 255, 255);
    uint32_t left[2], window[2], right[2];
    bool drawn[2] = {true, true};
    for (int fetch = 0; fetch < 2; fetch++)
    {
        gfx_offscreen_begin(target);
        gfx_clear(RGBA(0, 0, 0, 255));
        gfx_set_blend(BLEND_NONE);
        sceGxmSetFrontDepthWriteEnable(gfx_context(), SCE_GXM_DEPTH_WRITE_ENABLED);
        gfx_draw_rect_z(0, 0, 16, TEX_SIZE, -0.5f, wall);
        gfx_draw_rect_z(TEX_SIZE - 16, 0, 16, TEX_SIZE, -0.5f, wall);
        sceGxmSetFrontDepthFunc(gfx_context(), SCE_GXM_DEPTH_FUNC_LESS);
        sceGxmSetFrontDepthWriteEnable(gfx_context(), SCE_GXM_DEPTH_WRITE_DISABLED);
        ColorVertex behind[3] = {
            {0, 0, 0.25f, cloud},
            {2 * TEX_SIZE, 0, 0.25f, cloud},
            {0, 2 * TEX_SIZE, 0.25f, cloud},
        };
        if (fetch)
        {
            drawn[fetch] = gfx_draw_color_fetch(behind, 3);
        }
        else
        {
            gfx_draw_color(behind, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
        }
        gfx_offscreen_end(target);
        left[fetch] = gfx_offscreen_pixel(target, 8, 32);
        window[fetch] = gfx_offscreen_pixel(target, 32, 32);
        right[fetch] = gfx_offscreen_pixel(target, TEX_SIZE - 8, 32);
    }
    for (int fetch = 0; fetch < 2; fetch++)
    {
        const char *name = fetch ? "fetch_behind_walls" : "plain_behind_walls";
        if (!drawn[fetch])
        {
            result_add(AREA, name, RESULT_FAIL, "the programmable-blending program could not be made");
            continue;
        }
        bool ok = color_near(left[fetch], 255, 0, 0, 255, 0) && color_near(right[fetch], 255, 0, 0, 255, 0) &&
                  color_near(window[fetch], 0, 0, 255, 255, 0);
        result_check(AREA, name, ok, "left %08X window %08X right %08X", (unsigned int)left[fetch],
                     (unsigned int)window[fetch], (unsigned int)right[fetch]);
    }
}

static void check_clear_and_primitives(Offscreen *target)
{
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(255, 0, 255, 255));
    gfx_offscreen_end(target);
    uint32_t corner = gfx_offscreen_pixel(target, 0, 0);
    uint32_t opposite = gfx_offscreen_pixel(target, TEX_SIZE - 1, TEX_SIZE - 1);
    result_check(AREA, "clear_readback", color_near(corner, 255, 0, 255, 255, 0) &&
                                            color_near(opposite, 255, 0, 255, 255, 0),
                 "%08X %08X", (unsigned int)corner, (unsigned int)opposite);

    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    ColorVertex triangle[3] = {
        {8, 8, 0, RGBA(255, 0, 0, 255)},
        {56, 8, 0, RGBA(255, 0, 0, 255)},
        {8, 56, 0, RGBA(255, 0, 0, 255)},
    };
    gfx_draw_color(triangle, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
    gfx_offscreen_end(target);
    uint32_t inside = gfx_offscreen_pixel(target, 16, 16);
    uint32_t outside = gfx_offscreen_pixel(target, 50, 50);
    result_check(AREA, "triangle_flat", color_near(inside, 255, 0, 0, 255, 0) && color_near(outside, 0, 0, 0, 255, 0),
                 "in %08X out %08X", (unsigned int)inside, (unsigned int)outside);

    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    ColorVertex gouraud[3] = {
        {0, 0, 0, RGBA(255, 0, 0, 255)},
        {96, 0, 0, RGBA(0, 255, 0, 255)},
        {0, 96, 0, RGBA(0, 0, 255, 255)},
    };
    gfx_draw_color(gouraud, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
    gfx_offscreen_end(target);
    uint32_t centroid = gfx_offscreen_pixel(target, 32, 32);
    result_check(AREA, "vertex_color_interpolation", color_near(centroid, 85, 85, 85, 255, 12), "%08X",
                 (unsigned int)centroid);

    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    ColorVertex strip[4] = {
        {16, 16, 0, RGBA(0, 255, 0, 255)},
        {48, 16, 0, RGBA(0, 255, 0, 255)},
        {16, 48, 0, RGBA(0, 255, 0, 255)},
        {48, 48, 0, RGBA(0, 255, 0, 255)},
    };
    gfx_draw_color(strip, 4, SCE_GXM_PRIMITIVE_TRIANGLE_STRIP);
    gfx_offscreen_end(target);
    uint32_t stripCenter = gfx_offscreen_pixel(target, 40, 40);
    uint32_t stripOutside = gfx_offscreen_pixel(target, 8, 8);
    result_check(AREA, "triangle_strip", color_near(stripCenter, 0, 255, 0, 255, 0) &&
                                            color_near(stripOutside, 0, 0, 0, 255, 0),
                 "%08X %08X", (unsigned int)stripCenter, (unsigned int)stripOutside);

    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    ColorVertex fan[5] = {
        {32, 32, 0, RGBA(0, 0, 255, 255)},
        {8, 8, 0, RGBA(0, 0, 255, 255)},
        {56, 8, 0, RGBA(0, 0, 255, 255)},
        {56, 56, 0, RGBA(0, 0, 255, 255)},
        {8, 56, 0, RGBA(0, 0, 255, 255)},
    };
    gfx_draw_color(fan, 5, SCE_GXM_PRIMITIVE_TRIANGLE_FAN);
    gfx_offscreen_end(target);
    uint32_t fanRight = gfx_offscreen_pixel(target, 50, 32);
    uint32_t fanLeft = gfx_offscreen_pixel(target, 14, 32);
    result_check(AREA, "triangle_fan", color_near(fanRight, 0, 0, 255, 255, 0) && color_near(fanLeft, 0, 0, 0, 255, 0),
                 "right %08X left %08X", (unsigned int)fanRight, (unsigned int)fanLeft);

    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    sceGxmSetFrontPolygonMode(gfx_context(), SCE_GXM_POLYGON_MODE_LINE);
    sceGxmSetBackPolygonMode(gfx_context(), SCE_GXM_POLYGON_MODE_LINE);
    sceGxmSetFrontPointLineWidth(gfx_context(), 1);
    sceGxmSetBackPointLineWidth(gfx_context(), 1);
    ColorVertex line[2] = {
        {4, 32.5f, 0, RGBA(255, 255, 255, 255)},
        {60, 32.5f, 0, RGBA(255, 255, 255, 255)},
    };
    gfx_draw_color(line, 2, SCE_GXM_PRIMITIVE_LINES);
    gfx_offscreen_end(target);
    int litPixels = 0;
    for (int y = 30; y <= 34; y++)
    {
        for (int x = 0; x < TEX_SIZE; x++)
        {
            if (COLOR_R(gfx_offscreen_pixel(target, x, y)) > 128)
            {
                litPixels++;
            }
        }
    }
    result_check(AREA, "lines", litPixels >= 50 && litPixels <= 120, "%d lit pixels (56 expected)", litPixels);

    bool visible[2][2];
    const SceGxmCullMode modes[2] = {SCE_GXM_CULL_CW, SCE_GXM_CULL_CCW};
    for (int mode = 0; mode < 2; mode++)
    {
        gfx_offscreen_begin(target);
        gfx_clear(RGBA(0, 0, 0, 255));
        gfx_set_blend(BLEND_NONE);
        sceGxmSetCullMode(gfx_context(), modes[mode]);
        ColorVertex first[3] = {
            {2, 2, 0, RGBA(255, 255, 255, 255)},
            {30, 2, 0, RGBA(255, 255, 255, 255)},
            {2, 30, 0, RGBA(255, 255, 255, 255)},
        };
        ColorVertex second[3] = {
            {34, 2, 0, RGBA(255, 255, 255, 255)},
            {34, 30, 0, RGBA(255, 255, 255, 255)},
            {62, 2, 0, RGBA(255, 255, 255, 255)},
        };
        gfx_draw_color(first, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
        gfx_draw_color(second, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
        gfx_offscreen_end(target);
        visible[mode][0] = COLOR_R(gfx_offscreen_pixel(target, 8, 8)) > 128;
        visible[mode][1] = COLOR_R(gfx_offscreen_pixel(target, 40, 8)) > 128;
    }
    bool cullOk = visible[0][0] != visible[0][1] && visible[1][0] != visible[1][1] && visible[0][0] != visible[1][0];
    result_check(AREA, "cull_cw_ccw", cullOk, "CW keeps %d%d, CCW keeps %d%d", visible[0][0], visible[0][1],
                 visible[1][0], visible[1][1]);

    // region clip: OUTSIDE keeps the pixels inside the rectangle (inclusive bounds), ALL keeps none
    const SceGxmRegionClipMode clipModes[2] = {SCE_GXM_REGION_CLIP_OUTSIDE, SCE_GXM_REGION_CLIP_ALL};
    uint32_t clipLeft[2], clipRight[2];
    for (int mode = 0; mode < 2; mode++)
    {
        gfx_offscreen_begin(target);
        gfx_clear(RGBA(0, 0, 0, 255));
        gfx_set_blend(BLEND_NONE);
        sceGxmSetRegionClip(gfx_context(), clipModes[mode], 32, 0, TEX_SIZE - 1, TEX_SIZE - 1);
        ColorVertex cover[3] = {
            {0, 0, 0, RGBA(255, 255, 0, 255)},
            {2 * TEX_SIZE, 0, 0, RGBA(255, 255, 0, 255)},
            {0, 2 * TEX_SIZE, 0, RGBA(255, 255, 0, 255)},
        };
        gfx_draw_color(cover, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
        gfx_offscreen_end(target);
        clipLeft[mode] = gfx_offscreen_pixel(target, 16, 16);
        clipRight[mode] = gfx_offscreen_pixel(target, 48, 16);
    }
    result_check(AREA, "region_clip_outside", color_near(clipLeft[0], 0, 0, 0, 255, 0) &&
                                                  color_near(clipRight[0], 255, 255, 0, 255, 0),
                 "left %08X right %08X", (unsigned int)clipLeft[0], (unsigned int)clipRight[0]);
    result_check(AREA, "region_clip_all", color_near(clipLeft[1], 0, 0, 0, 255, 0) &&
                                              color_near(clipRight[1], 0, 0, 0, 255, 0),
                 "left %08X right %08X", (unsigned int)clipLeft[1], (unsigned int)clipRight[1]);

    // region clip INSIDE clips the pixels inside the rectangle (inclusive bounds) and keeps the ones around it, OUTSIDE
    // the other way round. A rectangle in the middle (16, 16)-(47, 47) of the surface leaves four bands of drawn pixels
    // for INSIDE: probes above, below, left and right of it and one in it.
    const SceGxmRegionClipMode insideModes[2] = {SCE_GXM_REGION_CLIP_INSIDE, SCE_GXM_REGION_CLIP_OUTSIDE};
    uint32_t insideProbe[2][5];
    const int probeX[5] = {32, 32, 8, 56, 32};
    const int probeY[5] = {8, 56, 32, 32, 32};
    for (int mode = 0; mode < 2; mode++)
    {
        gfx_offscreen_begin(target);
        gfx_clear(RGBA(0, 0, 0, 255));
        gfx_set_blend(BLEND_NONE);
        sceGxmSetRegionClip(gfx_context(), insideModes[mode], 16, 16, 47, 47);
        ColorVertex cover[3] = {
            {0, 0, 0, RGBA(255, 255, 0, 255)},
            {2 * TEX_SIZE, 0, 0, RGBA(255, 255, 0, 255)},
            {0, 2 * TEX_SIZE, 0, RGBA(255, 255, 0, 255)},
        };
        gfx_draw_color(cover, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
        gfx_offscreen_end(target);
        for (int probe = 0; probe < 5; probe++)
        {
            insideProbe[mode][probe] = gfx_offscreen_pixel(target, probeX[probe], probeY[probe]);
        }
    }
    // the following checks draw with the whole target as the region again
    sceGxmSetRegionClip(gfx_context(), SCE_GXM_REGION_CLIP_OUTSIDE, 0, 0, TEX_SIZE - 1, TEX_SIZE - 1);
    bool aroundDrawn = true;
    for (int probe = 0; probe < 4; probe++)
    {
        aroundDrawn = aroundDrawn && color_near(insideProbe[0][probe], 255, 255, 0, 255, 0);
    }
    result_check(AREA, "region_clip_inside",
                 aroundDrawn && color_near(insideProbe[0][4], 0, 0, 0, 255, 0), "above %08X below %08X left %08X right %08X in %08X",
                 (unsigned int)insideProbe[0][0], (unsigned int)insideProbe[0][1], (unsigned int)insideProbe[0][2],
                 (unsigned int)insideProbe[0][3], (unsigned int)insideProbe[0][4]);
    // the neighbour that must not change: OUTSIDE with the same rectangle keeps only the pixels inside it
    bool aroundClipped = true;
    for (int probe = 0; probe < 4; probe++)
    {
        aroundClipped = aroundClipped && color_near(insideProbe[1][probe], 0, 0, 0, 255, 0);
    }
    result_check(AREA, "region_clip_inside_neighbour_outside",
                 aroundClipped && color_near(insideProbe[1][4], 255, 255, 0, 255, 0), "above %08X in %08X",
                 (unsigned int)insideProbe[1][0], (unsigned int)insideProbe[1][4]);

    // near and far planes (the colour program's position is the clip position, w 1). The vertex epilogue clips only the
    // far plane (NearPlaneClipTests.TheVertexEpilogueClipsOnlyTheFarPlane): z in [0, w] is drawn, z > w is clipped at
    // the far plane, and z < 0 is drawn too (the z < 0 clip of 580f464b, The Amazing Spider-Man's quad at the eye,
    // cut Zero Time Dilemma's scenes and was taken out again)
    const float depths[3] = {0.5f, -0.5f, 1.5f};
    uint32_t depthPixel[3];
    for (int index = 0; index < 3; index++)
    {
        gfx_offscreen_begin(target);
        gfx_clear(RGBA(0, 0, 0, 255));
        gfx_set_blend(BLEND_NONE);
        ColorVertex plane[3] = {
            {0, 0, depths[index], RGBA(0, 255, 255, 255)},
            {2 * TEX_SIZE, 0, depths[index], RGBA(0, 255, 255, 255)},
            {0, 2 * TEX_SIZE, depths[index], RGBA(0, 255, 255, 255)},
        };
        gfx_draw_color(plane, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
        gfx_offscreen_end(target);
        depthPixel[index] = gfx_offscreen_pixel(target, 16, 16);
    }
    result_check(AREA, "clip_inside_drawn", color_near(depthPixel[0], 0, 255, 255, 255, 0), "%08X",
                 (unsigned int)depthPixel[0]);
    result_check(AREA, "clip_near_plane", color_near(depthPixel[1], 0, 255, 255, 255, 0), "%08X",
                 (unsigned int)depthPixel[1]);
    result_check(AREA, "clip_far_plane", color_near(depthPixel[2], 0, 0, 0, 255, 0), "%08X", (unsigned int)depthPixel[2]);

    check_blended_behind_walls(target);

    // A draw partly outside the target (clipped: only its inside part is drawn) and one wholly outside it (every
    // vertex left of the view volume: fully clipped, nothing drawn). The F8 capture counts the second one as a fully
    // clipped draw ([clip] lines of the detailed log); here the pixels must stay what the console draws. The
    // hypotenuse x + y = 16.5 passes through no pixel centre: exactly 136 pixels are covered.
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    ColorVertex partly[3] = {
        {-32, -32, 0, RGBA(0, 255, 0, 255)},
        {48.5f, -32, 0, RGBA(0, 255, 0, 255)},
        {-32, 48.5f, 0, RGBA(0, 255, 0, 255)},
    };
    ColorVertex beyondLeft[3] = {
        {-200, 8, 0, RGBA(255, 0, 0, 255)},
        {-100, 8, 0, RGBA(255, 0, 0, 255)},
        {-200, 56, 0, RGBA(255, 0, 0, 255)},
    };
    gfx_draw_color(partly, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
    gfx_draw_color(beyondLeft, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
    gfx_offscreen_end(target);
    int greenPixels = 0;
    int redPixels = 0;
    int misplaced = 0;
    for (int y = 0; y < TEX_SIZE; y++)
    {
        for (int x = 0; x < TEX_SIZE; x++)
        {
            uint32_t pixel = gfx_offscreen_pixel(target, x, y);
            bool green = COLOR_G(pixel) > 128;
            if (green)
            {
                greenPixels++;
            }

            if (COLOR_R(pixel) > 128)
            {
                redPixels++;
            }

            if (green != (x + y <= 15))
            {
                misplaced++;
            }
        }
    }
    result_check(AREA, "draw_partly_outside", greenPixels == 136 && misplaced == 0,
                 "%d covered pixels (136 expected), %d misplaced", greenPixels, misplaced);
    result_check(AREA, "draw_fully_clipped", redPixels == 0, "%d pixels of the draw outside the view volume (0 expected)",
                 redPixels);
}

static void build_sampler_texture(SceGxmTexture *texture)
{
    uint32_t *texels = (uint32_t *)g_textureMemory;
    memset(g_textureMemory, 0, TEXTURE_MEMORY_SIZE);
    for (int y = 0; y < 8; y++)
    {
        for (int x = 0; x < 8; x++)
        {
            texels[y * 8 + x] = x < 4 ? RGBA(0, 0, 0, 255) : RGBA(255, 255, 255, 255);
        }
    }
    sceGxmTextureInitLinear(texture, texels, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, 8, 8, 0);
}

static void check_samplers(Offscreen *target)
{
    SceGxmTexture texture;
    build_sampler_texture(&texture);

    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    gfx_offscreen_begin(target);
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
    gfx_offscreen_end(target);
    int pointLeft = COLOR_R(gfx_offscreen_pixel(target, 31, 10));
    int pointRight = COLOR_R(gfx_offscreen_pixel(target, 32, 10));
    result_check(AREA, "sampler_point", pointLeft == 0 && pointRight == 255, "x31 %d x32 %d", pointLeft, pointRight);

    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_LINEAR);
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_LINEAR);
    gfx_offscreen_begin(target);
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
    gfx_offscreen_end(target);
    int linearLeft = COLOR_R(gfx_offscreen_pixel(target, 31, 10));
    int linearRight = COLOR_R(gfx_offscreen_pixel(target, 32, 10));
    result_check(AREA, "sampler_linear", linearLeft >= 96 && linearLeft <= 128 && linearRight >= 128 &&
                                            linearRight <= 160,
                 "x31 %d x32 %d (112, 143 expected)", linearLeft, linearRight);

    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    const SceGxmTextureAddrMode modes[3] = {SCE_GXM_TEXTURE_ADDR_REPEAT, SCE_GXM_TEXTURE_ADDR_MIRROR,
                                            SCE_GXM_TEXTURE_ADDR_CLAMP};
    const char *names[3] = {"sampler_addr_repeat", "sampler_addr_mirror", "sampler_addr_clamp"};
    const int wantedAt39[3] = {0, 255, 255};
    const int wantedAt55[3] = {255, 0, 255};
    for (int mode = 0; mode < 3; mode++)
    {
        sceGxmTextureSetUAddrMode(&texture, modes[mode]);
        gfx_offscreen_begin(target);
        gfx_set_blend(BLEND_NONE);
        draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 2.0f, 1.0f, &texture);
        gfx_offscreen_end(target);
        int at39 = COLOR_R(gfx_offscreen_pixel(target, 39, 10));
        int at55 = COLOR_R(gfx_offscreen_pixel(target, 55, 10));
        result_check(AREA, names[mode], at39 == wantedAt39[mode] && at55 == wantedAt55[mode],
                     "u1.23 %d u1.73 %d (want %d %d)", at39, at55, wantedAt39[mode], wantedAt55[mode]);
    }

    /* Mipmaps: 16x16 red level 0, 8x8 green level 1 straight after it. */
    uint32_t *levels = (uint32_t *)g_textureMemory;
    for (int index = 0; index < 16 * 16; index++)
    {
        levels[index] = RGBA(255, 0, 0, 255);
    }
    for (int index = 0; index < 8 * 8; index++)
    {
        levels[256 + index] = RGBA(0, 255, 0, 255);
    }
    SceGxmTexture mipTexture;
    sceGxmTextureInitLinear(&mipTexture, levels, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, 16, 16, 2);
    sceGxmTextureSetMinFilter(&mipTexture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&mipTexture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMipFilter(&mipTexture, SCE_GXM_TEXTURE_MIP_FILTER_ENABLED);
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, 16, 16, 0.0f, 0.0f, 1.0f, 1.0f, &mipTexture);
    draw_textured_quad(32, 0, 8, 8, 0.0f, 0.0f, 1.0f, 1.0f, &mipTexture);
    gfx_offscreen_end(target);
    uint32_t level0 = gfx_offscreen_pixel(target, 8, 8);
    uint32_t level1 = gfx_offscreen_pixel(target, 36, 4);
    /* the internal resolution moves both: level 1 from 2^0.5 texels per attachment pixel on */
    int green0 = 1.0f / gfx_res_scale() > 1.4142f ? 255 : 0;
    int green1 = 2.0f / gfx_res_scale() > 1.4142f ? 255 : 0;
    result_check(AREA, "mipmap_levels",
                 color_near(level0, 255 - green0, green0, 0, 255, 2) && color_near(level1, 255 - green1, green1, 0, 255, 2),
                 "1:1 %08X 1:2 %08X", (unsigned int)level0, (unsigned int)level1);
}

static void check_blending(Offscreen *target)
{
    typedef struct BlendCase
    {
        const char *name;
        BlendMode mode;
        uint32_t background;
        uint32_t source;
        int wanted[3];
    } BlendCase;
    const BlendCase cases[] = {
        {"blend_alpha", BLEND_ALPHA, RGBA(0, 0, 255, 255), RGBA(255, 0, 0, 128), {128, 0, 127}},
        {"blend_add", BLEND_ADD, RGBA(0, 0, 255, 255), RGBA(0, 128, 0, 255), {0, 128, 255}},
        {"blend_multiply", BLEND_MULTIPLY, RGBA(255, 0, 255, 255), RGBA(128, 128, 128, 255), {128, 0, 128}},
        {"color_mask_red", BLEND_MASK_RED, RGBA(0, 0, 0, 255), RGBA(255, 255, 255, 255), {255, 0, 0}},
        {"color_mask_none", BLEND_MASK_NONE, RGBA(10, 20, 30, 255), RGBA(255, 255, 255, 255), {10, 20, 30}},
    };
    for (size_t index = 0; index < ARRAY_COUNT(cases); index++)
    {
        gfx_offscreen_begin(target);
        gfx_clear(cases[index].background);
        gfx_set_blend(cases[index].mode);
        gfx_draw_rect(8, 8, 48, 48, cases[index].source);
        gfx_offscreen_end(target);
        uint32_t pixel = gfx_offscreen_pixel(target, 32, 32);
        result_check(AREA, cases[index].name,
                     color_near(pixel, cases[index].wanted[0], cases[index].wanted[1], cases[index].wanted[2], -1, 3),
                     "%08X want %d,%d,%d", (unsigned int)pixel, cases[index].wanted[0], cases[index].wanted[1],
                     cases[index].wanted[2]);
    }
}

static void check_depth_stencil(Offscreen *target)
{
    SceGxmContext *context = gfx_context();
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    sceGxmSetFrontDepthFunc(context, SCE_GXM_DEPTH_FUNC_LESS);
    sceGxmSetBackDepthFunc(context, SCE_GXM_DEPTH_FUNC_LESS);
    sceGxmSetFrontDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_ENABLED);
    sceGxmSetBackDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_ENABLED);
    gfx_draw_rect_z(0, 0, 64, 64, 0.0f, RGBA(0, 255, 0, 255));
    gfx_draw_rect_z(0, 0, 64, 32, 0.5f, RGBA(255, 0, 0, 255));
    gfx_draw_rect_z(0, 32, 64, 32, -0.5f, RGBA(0, 0, 255, 255));
    gfx_offscreen_end(target);
    uint32_t farRejected = gfx_offscreen_pixel(target, 32, 16);
    uint32_t nearAccepted = gfx_offscreen_pixel(target, 32, 48);
    result_check(AREA, "depth_less", color_near(farRejected, 0, 255, 0, 255, 0) &&
                                        color_near(nearAccepted, 0, 0, 255, 255, 0),
                 "far %08X near %08X", (unsigned int)farRejected, (unsigned int)nearAccepted);

    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    sceGxmSetFrontDepthFunc(context, SCE_GXM_DEPTH_FUNC_LESS);
    sceGxmSetFrontDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_ENABLED);
    gfx_draw_rect_z(0, 0, 64, 64, 0.0f, RGBA(0, 255, 0, 255));
    sceGxmSetFrontDepthFunc(context, SCE_GXM_DEPTH_FUNC_GREATER);
    gfx_draw_rect_z(0, 0, 32, 64, 0.5f, RGBA(255, 0, 0, 255));
    sceGxmSetFrontDepthFunc(context, SCE_GXM_DEPTH_FUNC_LESS);
    sceGxmSetFrontDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_DISABLED);
    gfx_draw_rect_z(32, 0, 32, 64, -0.5f, RGBA(0, 0, 255, 255));
    gfx_draw_rect_z(32, 0, 32, 32, -0.2f, RGBA(255, 255, 0, 255));
    gfx_offscreen_end(target);
    uint32_t greater = gfx_offscreen_pixel(target, 16, 32);
    uint32_t noWriteTop = gfx_offscreen_pixel(target, 48, 16);
    uint32_t noWriteBottom = gfx_offscreen_pixel(target, 48, 48);
    result_check(AREA, "depth_greater", color_near(greater, 255, 0, 0, 255, 0), "%08X", (unsigned int)greater);
    result_check(AREA, "depth_write_disabled", color_near(noWriteTop, 255, 255, 0, 255, 0) &&
                                                  color_near(noWriteBottom, 0, 0, 255, 255, 0),
                 "top %08X bottom %08X", (unsigned int)noWriteTop, (unsigned int)noWriteBottom);

    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 255, 255));
    sceGxmSetFrontStencilRef(context, 1);
    sceGxmSetBackStencilRef(context, 1);
    sceGxmSetFrontStencilFunc(context, SCE_GXM_STENCIL_FUNC_ALWAYS, SCE_GXM_STENCIL_OP_KEEP, SCE_GXM_STENCIL_OP_KEEP,
                              SCE_GXM_STENCIL_OP_REPLACE, 0xFF, 0xFF);
    sceGxmSetBackStencilFunc(context, SCE_GXM_STENCIL_FUNC_ALWAYS, SCE_GXM_STENCIL_OP_KEEP, SCE_GXM_STENCIL_OP_KEEP,
                             SCE_GXM_STENCIL_OP_REPLACE, 0xFF, 0xFF);
    gfx_set_blend(BLEND_MASK_NONE);
    gfx_draw_rect(0, 0, 32, 64, RGBA(255, 255, 255, 255));
    sceGxmSetFrontStencilFunc(context, SCE_GXM_STENCIL_FUNC_EQUAL, SCE_GXM_STENCIL_OP_KEEP, SCE_GXM_STENCIL_OP_KEEP,
                              SCE_GXM_STENCIL_OP_KEEP, 0xFF, 0xFF);
    sceGxmSetBackStencilFunc(context, SCE_GXM_STENCIL_FUNC_EQUAL, SCE_GXM_STENCIL_OP_KEEP, SCE_GXM_STENCIL_OP_KEEP,
                             SCE_GXM_STENCIL_OP_KEEP, 0xFF, 0xFF);
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect(0, 0, 64, 64, RGBA(255, 0, 0, 255));
    gfx_offscreen_end(target);
    uint32_t masked = gfx_offscreen_pixel(target, 16, 32);
    uint32_t unmasked = gfx_offscreen_pixel(target, 48, 32);
    result_check(AREA, "stencil_replace_equal", color_near(masked, 255, 0, 0, 255, 0) &&
                                                   color_near(unmasked, 0, 0, 255, 255, 0),
                 "inside %08X outside %08X", (unsigned int)masked, (unsigned int)unmasked);
}

// The GXM near and far planes with the viewport's depth transform (zScale 0.5, zOffset 0.5: screen z = 0.5 z + 0.5).
// The Amazing Spider-Man parks an invisible quad that writes depth between the eye and the near plane (screen z below
// 0): the console clips it, so the interface drawn behind it shows (with depth clamped instead it got depth 0 and hid
// the lower half of the loading screen and the pause menu). The neighbours: geometry just inside the near plane is
// drawn, geometry past the far plane is not.
static void check_near_plane(Offscreen *target)
{
    SceGxmContext *context = gfx_context();
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 255, 255));
    sceGxmSetFrontDepthFunc(context, SCE_GXM_DEPTH_FUNC_ALWAYS);
    sceGxmSetBackDepthFunc(context, SCE_GXM_DEPTH_FUNC_ALWAYS);
    sceGxmSetFrontDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_ENABLED);
    sceGxmSetBackDepthWriteEnable(context, SCE_GXM_DEPTH_WRITE_ENABLED);
    gfx_set_blend(BLEND_MASK_NONE);
    gfx_draw_rect_z(0, 0, 64, 64, -1.5f, RGBA(255, 255, 255, 255));
    sceGxmSetFrontDepthFunc(context, SCE_GXM_DEPTH_FUNC_LESS);
    sceGxmSetBackDepthFunc(context, SCE_GXM_DEPTH_FUNC_LESS);
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect_z(0, 0, 64, 64, 0.0f, RGBA(0, 255, 0, 255));
    gfx_offscreen_end(target);
    uint32_t behindEyeQuad = gfx_offscreen_pixel(target, 32, 48);
    result_check(AREA, "near_plane_eye_quad_clipped", color_near(behindEyeQuad, 0, 255, 0, 255, 0), "%08X",
                 (unsigned int)behindEyeQuad);

    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 255, 255));
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect_z(0, 0, 32, 64, -0.9f, RGBA(255, 0, 0, 255));
    gfx_draw_rect_z(32, 0, 32, 64, 1.5f, RGBA(255, 255, 0, 255));
    gfx_offscreen_end(target);
    uint32_t insideNear = gfx_offscreen_pixel(target, 16, 32);
    uint32_t pastFar = gfx_offscreen_pixel(target, 48, 32);
    result_check(AREA, "near_plane_inside_drawn", color_near(insideNear, 255, 0, 0, 255, 0), "%08X",
                 (unsigned int)insideNear);
    result_check(AREA, "far_plane_clipped", color_near(pastFar, 0, 0, 255, 255, 0), "%08X", (unsigned int)pastFar);
}

static void check_render_to_texture(Offscreen *target)
{
    Offscreen source;
    if (!gfx_offscreen_create(&source, TEX_SIZE, TEX_SIZE, false))
    {
        result_add(AREA, "render_to_texture", RESULT_FAIL, "cannot create source target");
        return;
    }
    gfx_offscreen_begin(&source);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect(0, 0, 32, 32, RGBA(255, 0, 0, 255));
    gfx_draw_rect(32, 0, 32, 32, RGBA(0, 255, 0, 255));
    gfx_draw_rect(0, 32, 32, 32, RGBA(0, 0, 255, 255));
    gfx_draw_rect(32, 32, 32, 32, RGBA(255, 255, 255, 255));
    gfx_offscreen_end(&source);

    SceGxmTexture texture;
    sceGxmTextureInitLinear(&texture, source.colorData, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, TEX_SIZE, TEX_SIZE, 0);
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(9, 9, 9, 255));
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
    gfx_offscreen_end(target);
    bool quadrants = color_near(gfx_offscreen_pixel(target, 16, 16), 255, 0, 0, 255, 0) &&
                     color_near(gfx_offscreen_pixel(target, 48, 16), 0, 255, 0, 255, 0) &&
                     color_near(gfx_offscreen_pixel(target, 16, 48), 0, 0, 255, 255, 0) &&
                     color_near(gfx_offscreen_pixel(target, 48, 48), 255, 255, 255, 255, 0);
    result_check(AREA, "render_to_texture", quadrants, "%08X %08X %08X %08X",
                 (unsigned int)gfx_offscreen_pixel(target, 16, 16), (unsigned int)gfx_offscreen_pixel(target, 48, 16),
                 (unsigned int)gfx_offscreen_pixel(target, 16, 48), (unsigned int)gfx_offscreen_pixel(target, 48, 48));
    gfx_offscreen_destroy(&source);
}

// Post-processing chains keep several passes in one tiled surface and sample each part as a tiled texture over whole
// 32-row tile rows (Table Top Tanks: bright pass, horizontal and vertical blur in the three 256x128 thirds of one
// 256x384 surface). A tiled texture over the bottom tile row of a 64x64 tiled surface reads those rows (blue | white);
// the neighbour over the top rows, at the surface's own address, reads red | green.
static void check_render_to_texture_tiled_rows(Offscreen *target)
{
    Offscreen source;
    if (!gfx_offscreen_create_tiled(&source, TEX_SIZE, TEX_SIZE))
    {
        result_add(AREA, "render_to_texture_tiled_rows", RESULT_FAIL, "cannot create tiled source target");
        return;
    }
    gfx_offscreen_begin(&source);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect(0, 0, 32, 32, RGBA(255, 0, 0, 255));
    gfx_draw_rect(32, 0, 32, 32, RGBA(0, 255, 0, 255));
    gfx_draw_rect(0, 32, 32, 32, RGBA(0, 0, 255, 255));
    gfx_draw_rect(32, 32, 32, 32, RGBA(255, 255, 255, 255));
    gfx_offscreen_end(&source);

    const char *names[2] = {"render_to_texture_tiled_top_rows", "render_to_texture_tiled_rows"};
    for (int half = 0; half < 2; half++)
    {
        SceGxmTexture texture;
        uint8_t *rows = (uint8_t *)source.colorData + (size_t)half * 32 * TEX_SIZE * 4;
        sceGxmTextureInitTiled(&texture, rows, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, TEX_SIZE, 32, 0);
        sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
        sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
        gfx_offscreen_begin(target);
        gfx_clear(RGBA(9, 9, 9, 255));
        gfx_set_blend(BLEND_NONE);
        draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
        gfx_offscreen_end(target);
        uint32_t left = gfx_offscreen_pixel(target, 16, 32);
        uint32_t right = gfx_offscreen_pixel(target, 48, 32);
        bool ok = half == 0 ? color_near(left, 255, 0, 0, 255, 0) && color_near(right, 0, 255, 0, 255, 0)
                            : color_near(left, 0, 0, 255, 255, 0) && color_near(right, 255, 255, 255, 255, 0);
        result_check(AREA, names[half], ok, "left %08X right %08X", (unsigned int)left, (unsigned int)right);
    }
    gfx_offscreen_destroy(&source);
}

/* The word the CPU writes into a surface's memory between two scenes (fila 0++g). */
#define CPU_REWRITE_WORD 0xFF10C020u
#define CPU_REWRITE_ROWS 48

/* Words of the first `rows` rows of a TEX_SIZE-wide surface, outside the 16x16 rectangle at (8, 8), that differ from
 * `word`; the first one in *firstIndex. */
static int count_words_outside_rect(const volatile uint32_t *pixels, int rows, uint32_t word, int *firstIndex)
{
    int changed = 0;
    *firstIndex = -1;
    for (int y = 0; y < rows; y++)
    {
        for (int x = 0; x < TEX_SIZE; x++)
        {
            if (x >= 8 && x < 24 && y >= 8 && y < 24)
            {
                continue;
            }
            if (pixels[y * TEX_SIZE + x] != word)
            {
                if (*firstIndex < 0)
                {
                    *firstIndex = y * TEX_SIZE + x;
                }
                changed++;
            }
        }
    }
    return changed;
}

static void report_rewrite(const char *check, const volatile uint32_t *pixels, int rows, uint32_t word)
{
    int firstIndex;
    int changed = count_words_outside_rect(pixels, rows, word, &firstIndex);
    if (changed == 0)
    {
        result_add(AREA, check, RESULT_OK, "every word outside the rectangle is %08X", (unsigned int)word);
    }
    else
    {
        result_add(AREA, check, RESULT_FAIL, "%d words changed; want %08X, first %08X", changed, (unsigned int)word,
                   (unsigned int)pixels[firstIndex]);
    }
}

/*
 * The Vita's GPU has no surface cache: a scene's tiles load what the colour surface's memory holds when it begins.
 * Each case renders a 64x64 ABGR surface (a clear), then a scene draws a 16x16 rectangle and every other word must be
 * what memory held when that scene began:
 *   surface_gpu_kept          no CPU write in between: the clear (the neighbour that must not change);
 *   surface_cpu_rewrite       the CPU rewrote the whole surface: the same surface's next scene loads it;
 *   surface_cpu_rewrite_smaller the CPU rewrote the first 48 rows and a 64x48 surface is created over that memory.
 * VitaSharp kept the older rendering in the last two (all 2,816 words of the 64x48 case outside the rectangle: the
 * swizzle cases of fix/argbswap found it in the memory render_to_texture had just returned).
 */
static void check_surface_cpu_rewrite(void)
{
    Offscreen surface;
    if (!gfx_offscreen_create(&surface, TEX_SIZE, TEX_SIZE, false))
    {
        result_add(AREA, "surface_gpu_kept", RESULT_FAIL, "cannot create the surface");
        return;
    }
    volatile uint32_t *pixels = (volatile uint32_t *)surface.colorData;

    gfx_offscreen_begin(&surface);
    gfx_clear(RGBA(255, 0, 0, 255));
    gfx_offscreen_end(&surface);
    uint32_t cleared = pixels[TEX_SIZE * TEX_SIZE - 1];
    gfx_offscreen_begin(&surface);
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect(8, 8, 16, 16, RGBA(0, 0, 255, 255));
    gfx_offscreen_end(&surface);
    report_rewrite("surface_gpu_kept", pixels, TEX_SIZE, cleared);

    for (int index = 0; index < TEX_SIZE * TEX_SIZE; index++)
    {
        pixels[index] = CPU_REWRITE_WORD;
    }
    gfx_offscreen_begin(&surface);
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect(8, 8, 16, 16, RGBA(0, 0, 255, 255));
    gfx_offscreen_end(&surface);
    report_rewrite("surface_cpu_rewrite", pixels, TEX_SIZE, CPU_REWRITE_WORD);

    gfx_offscreen_begin(&surface);
    gfx_clear(RGBA(255, 0, 0, 255));
    gfx_offscreen_end(&surface);
    for (int index = 0; index < TEX_SIZE * CPU_REWRITE_ROWS; index++)
    {
        pixels[index] = CPU_REWRITE_WORD;
    }
    Offscreen smaller;
    if (!gfx_offscreen_create(&smaller, TEX_SIZE, CPU_REWRITE_ROWS, false))
    {
        result_add(AREA, "surface_cpu_rewrite_smaller", RESULT_FAIL, "cannot create the 64x48 surface");
        gfx_offscreen_destroy(&surface);
        return;
    }
    /* the 64x48 surface over the 64x64 one's memory (its own stays unused) */
    sceGxmColorSurfaceInit(&smaller.colorSurface, SCE_GXM_COLOR_FORMAT_A8B8G8R8, SCE_GXM_COLOR_SURFACE_LINEAR,
                           SCE_GXM_COLOR_SURFACE_SCALE_NONE, SCE_GXM_OUTPUT_REGISTER_SIZE_32BIT, TEX_SIZE,
                           CPU_REWRITE_ROWS, TEX_SIZE, surface.colorData);
    gfx_offscreen_begin(&smaller);
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect(8, 8, 16, 16, RGBA(0, 0, 255, 255));
    gfx_offscreen_end(&smaller);
    report_rewrite("surface_cpu_rewrite_smaller", pixels, CPU_REWRITE_ROWS, CPU_REWRITE_WORD);
    gfx_offscreen_destroy(&smaller);
    gfx_offscreen_destroy(&surface);
}

/* The middle pixel of `target` after one scene that covers it with `texture`. */
static uint32_t draw_whole_texture(Offscreen *target, const SceGxmTexture *texture)
{
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(9, 9, 9, 255));
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, texture);
    gfx_offscreen_end(target);
    return gfx_offscreen_pixel(target, TEX_SIZE / 2, TEX_SIZE / 2);
}

/*
 * One SceGxmTexture drawn again with the same control words after the memory it reads changed: the GPU reads memory, so
 * every draw shows what it holds then (an emulator that keeps a draw's texture bindings must see the change).
 *   texture_rewrite_same_set     the CPU rewrites the texels before each of four draws;
 *   texture_unchanged_same_set   the neighbour: drawn twice with nothing in between, the same colour;
 *   texture_rendered_same_set    a scene renders into the texture's memory after a draw that read the CPU's texels.
 */
static void check_texture_rewrite_same_set(Offscreen *target)
{
    /* memory no scene ever rendered into (that is texture_rendered_same_set's) */
    volatile uint32_t *texels = (volatile uint32_t *)g_textureMemory;
    SceGxmTexture texture;
    sceGxmTextureInitLinear(&texture, g_textureMemory, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, TEX_SIZE, TEX_SIZE, 0);
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);

    const uint32_t words[4] = {RGBA(255, 0, 0, 255), RGBA(0, 255, 0, 255), RGBA(0, 0, 255, 255), RGBA(255, 0, 0, 255)};
    uint32_t shown[4];
    bool rewritten = true;
    for (int pass = 0; pass < 4; pass++)
    {
        for (int index = 0; index < TEX_SIZE * TEX_SIZE; index++)
        {
            texels[index] = words[pass];
        }
        shown[pass] = draw_whole_texture(target, &texture);
        rewritten = rewritten && shown[pass] == words[pass];
    }
    result_check(AREA, "texture_rewrite_same_set", rewritten, "%08X %08X %08X %08X", (unsigned int)shown[0],
                 (unsigned int)shown[1], (unsigned int)shown[2], (unsigned int)shown[3]);

    uint32_t again = draw_whole_texture(target, &texture);
    result_check(AREA, "texture_unchanged_same_set", again == words[3], "%08X", (unsigned int)again);

    Offscreen source;
    if (!gfx_offscreen_create(&source, TEX_SIZE, TEX_SIZE, false))
    {
        result_add(AREA, "texture_rendered_same_set", RESULT_FAIL, "cannot create the surface");
        return;
    }
    sceGxmTextureSetData(&texture, source.colorData);
    for (int index = 0; index < TEX_SIZE * TEX_SIZE; index++)
    {
        ((volatile uint32_t *)source.colorData)[index] = words[0];
    }
    draw_whole_texture(target, &texture);
    gfx_offscreen_begin(&source);
    gfx_clear(RGBA(0, 255, 255, 255));
    gfx_offscreen_end(&source);
    uint32_t rendered = draw_whole_texture(target, &texture);
    result_check(AREA, "texture_rendered_same_set", color_near(rendered, 0, 255, 255, 255, 0), "%08X",
                 (unsigned int)rendered);
    gfx_offscreen_destroy(&source);
}

static void fill_words(void *memory, int firstRow, uint32_t word)
{
    volatile uint32_t *words = (volatile uint32_t *)memory;
    for (int index = firstRow * TEX_SIZE; index < TEX_SIZE * TEX_SIZE; index++)
    {
        words[index] = word;
    }
}

/*
 * A texture over the memory of an older render target. The target's scene is finished and its pixels are in memory, then
 * the CPU writes there: a texture fetch reads memory, so the draw shows what was written last.
 *   texture_over_old_target           the CPU rewrites the whole target;
 *   texture_over_old_target_part      only rows 32-63: those show the CPU's words, the rows above the rendering;
 *   texture_over_old_target_rendered  the neighbour: a scene renders into the target after the CPU, the rendering shows;
 *   texture_over_freed_target         the target is destroyed and its memory allocated again for the texture, as a game
 *                                     does between two screens.
 */
static void check_texture_over_old_target(Offscreen *target)
{
    Offscreen surface;
    if (!gfx_offscreen_create(&surface, TEX_SIZE, TEX_SIZE, false))
    {
        result_add(AREA, "texture_over_old_target", RESULT_FAIL, "cannot create the surface");
        return;
    }
    const uint32_t rendered = RGBA(0, 255, 255, 255);
    const uint32_t renderedAgain = RGBA(255, 0, 255, 255);
    SceGxmTexture texture;
    sceGxmTextureInitLinear(&texture, surface.colorData, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, TEX_SIZE, TEX_SIZE, 0);
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);

    gfx_offscreen_begin(&surface);
    gfx_clear(rendered);
    gfx_offscreen_end(&surface);
    uint32_t before = draw_whole_texture(target, &texture);
    fill_words(surface.colorData, 0, CPU_REWRITE_WORD);
    uint32_t after = draw_whole_texture(target, &texture);
    result_check(AREA, "texture_over_old_target", before == rendered && after == CPU_REWRITE_WORD,
                 "rendered %08X want %08X, rewritten %08X want %08X", (unsigned int)before, (unsigned int)rendered,
                 (unsigned int)after, (unsigned int)CPU_REWRITE_WORD);

    gfx_offscreen_begin(&surface);
    gfx_clear(rendered);
    gfx_offscreen_end(&surface);
    fill_words(surface.colorData, TEX_SIZE / 2, CPU_REWRITE_WORD);
    draw_whole_texture(target, &texture);
    uint32_t upper = gfx_offscreen_pixel(target, TEX_SIZE / 2, TEX_SIZE / 8);
    uint32_t lower = gfx_offscreen_pixel(target, TEX_SIZE / 2, TEX_SIZE * 7 / 8);
    result_check(AREA, "texture_over_old_target_part", upper == rendered && lower == CPU_REWRITE_WORD,
                 "row 8 %08X want %08X, row 56 %08X want %08X", (unsigned int)upper, (unsigned int)rendered,
                 (unsigned int)lower, (unsigned int)CPU_REWRITE_WORD);

    gfx_offscreen_begin(&surface);
    gfx_clear(renderedAgain);
    gfx_offscreen_end(&surface);
    uint32_t again = draw_whole_texture(target, &texture);
    result_check(AREA, "texture_over_old_target_rendered", again == renderedAgain, "%08X want %08X",
                 (unsigned int)again, (unsigned int)renderedAgain);

    void *oldMemory = surface.colorData;
    gfx_offscreen_destroy(&surface);
    SceUID uid = -1;
    void *memory = gfx_alloc_gpu(TEX_SIZE * TEX_SIZE * 4, false, &uid);
    if (memory == NULL)
    {
        result_add(AREA, "texture_over_freed_target", RESULT_FAIL, "cannot allocate the texture");
        return;
    }
    fill_words(memory, 0, CPU_REWRITE_WORD);
    sceGxmTextureSetData(&texture, memory);
    uint32_t reused = draw_whole_texture(target, &texture);
    result_check(AREA, "texture_over_freed_target", reused == CPU_REWRITE_WORD, "%08X want %08X (%s memory)",
                 (unsigned int)reused, (unsigned int)CPU_REWRITE_WORD, memory == oldMemory ? "the target's" : "other");
    gfx_free_gpu(uid, memory);
}

/* U8U8U8U8 colour surfaces in each swizzle (SCE_GXM_COLOR_SWIZZLE4_*, gxm.h names the bytes from the top bits down:
 * ABGR = bytes R,G,B,A; ARGB = A8R8G8B8, bytes B,G,R,A; RGBA = bytes A,B,G,R; BGRA = bytes A,R,G,B). */
typedef struct SurfaceSwizzleCase
{
    const char *name;
    SceGxmColorFormat colorFormat;
    SceGxmTextureFormat textureFormat;
    uint32_t red; /* opaque red as the 32-bit word this swizzle stores */
} SurfaceSwizzleCase;

static const SurfaceSwizzleCase SURFACE_SWIZZLE_CASES[] = {
    {"surface_abgr", SCE_GXM_COLOR_FORMAT_U8U8U8U8_ABGR, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR, 0xFF0000FFu},
    {"surface_argb", SCE_GXM_COLOR_FORMAT_U8U8U8U8_ARGB, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ARGB, 0xFFFF0000u},
    {"surface_rgba", SCE_GXM_COLOR_FORMAT_U8U8U8U8_RGBA, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_RGBA, 0xFF0000FFu},
    {"surface_bgra", SCE_GXM_COLOR_FORMAT_U8U8U8U8_BGRA, SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_BGRA, 0x0000FFFFu},
};

/* The words the CPU writes into each surface before its scene (bytes whose B/R swap or reversal shows). */
static const uint32_t SURFACE_PATTERN[] = {0xFFFF7C00u, 0x12345678u, 0x7E01FC00u, 0x80003C00u};

/* 64x48: the surfaces are smaller than the other offscreen targets (and check_surface_swizzles keeps a spacer block
 * over the memory render_to_texture just freed). */
#define SURFACE_ROWS 48

/*
 * A scene that draws one opaque red rectangle over a surface the CPU filled: every pixel it did not draw keeps the
 * word the CPU wrote (the tiles load and store the memory as it is: _load_store), the rectangle holds red in the
 * swizzle's byte order (_draw), and the surface sampled as the texture of the same swizzle shows red (_texture).
 * A U8U8U8U8_ARGB surface came back with bytes 0 and 2 swapped (FFFF7C00 -> FF007CFF) before fix/argbswap.
 */
static void run_surface_swizzle_case(Offscreen *target, const SurfaceSwizzleCase *testCase)
{
    char check[64];
    Offscreen surface;
    if (!gfx_offscreen_create_format(&surface, TEX_SIZE, SURFACE_ROWS, testCase->colorFormat, 4))
    {
        snprintf(check, sizeof(check), "%s_load_store", testCase->name);
        result_add(AREA, check, RESULT_FAIL, "cannot create the surface");
        return;
    }
    volatile uint32_t *pixels = (volatile uint32_t *)surface.colorData;
    for (int index = 0; index < TEX_SIZE * SURFACE_ROWS; index++)
    {
        pixels[index] = SURFACE_PATTERN[index % ARRAY_COUNT(SURFACE_PATTERN)];
    }
    gfx_offscreen_begin(&surface);
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect(8, 8, 16, 16, RGBA(255, 0, 0, 255));
    gfx_offscreen_end(&surface);

    int changed = 0;
    int firstIndex = -1;
    for (int y = 0; y < SURFACE_ROWS; y++)
    {
        for (int x = 0; x < TEX_SIZE; x++)
        {
            if (x >= 8 && x < 24 && y >= 8 && y < 24)
            {
                continue;
            }
            int index = y * TEX_SIZE + x;
            if (pixels[index] != SURFACE_PATTERN[index % ARRAY_COUNT(SURFACE_PATTERN)])
            {
                if (firstIndex < 0)
                {
                    firstIndex = index;
                }
                changed++;
            }
        }
    }
    snprintf(check, sizeof(check), "%s_load_store", testCase->name);
    if (firstIndex < 0)
    {
        result_add(AREA, check, RESULT_OK, "every untouched word kept");
    }
    else
    {
        result_add(AREA, check, RESULT_FAIL, "%d words changed; %08X -> %08X", changed,
                   (unsigned int)SURFACE_PATTERN[firstIndex % ARRAY_COUNT(SURFACE_PATTERN)],
                   (unsigned int)pixels[firstIndex]);
    }
    uint32_t drawn = pixels[16 * TEX_SIZE + 16];
    snprintf(check, sizeof(check), "%s_draw", testCase->name);
    result_check(AREA, check, drawn == testCase->red, "%08X want %08X", (unsigned int)drawn, (unsigned int)testCase->red);

    SceGxmTexture texture;
    sceGxmTextureInitLinear(&texture, surface.colorData, testCase->textureFormat, TEX_SIZE, SURFACE_ROWS, 0);
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(9, 9, 9, 255));
    gfx_set_blend(BLEND_NONE);
    draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
    gfx_offscreen_end(target);
    uint32_t sampled = gfx_offscreen_pixel(target, 16, 16);
    snprintf(check, sizeof(check), "%s_texture", testCase->name);
    result_check(AREA, check, color_near(sampled, 255, 0, 0, 255, 0), "%08X", (unsigned int)sampled);
    gfx_offscreen_destroy(&surface);
}

/*
 * The spacer takes the memory render_to_texture's source (64x64 ABGR) just freed, so no case lands where a surface was
 * rendered before: VitaSharp kept such a stale rendering over what the CPU wrote there since (an open renderer bug of
 * its own, roadmap 0++g, not what these cases check).
 */
static void check_surface_swizzles(Offscreen *target)
{
    SceUID spacerUid = -1;
    void *spacer = gfx_alloc_gpu((size_t)TEX_SIZE * TEX_SIZE * 4, false, &spacerUid);
    for (size_t index = 0; index < ARRAY_COUNT(SURFACE_SWIZZLE_CASES); index++)
    {
        run_surface_swizzle_case(target, &SURFACE_SWIZZLE_CASES[index]);
    }
    if (spacer != NULL)
    {
        gfx_free_gpu(spacerUid, spacer);
    }
}

/* A 16-bit surface order, the texture format of the same order and red alone (alpha 0) as the word it stores: gxm.h
 * names the fields from the top bits down. */
typedef struct GlyphSurfaceCase
{
    const char *name;
    SceGxmColorFormat colorFormat;
    SceGxmTextureFormat textureFormat;
    uint16_t red;
} GlyphSurfaceCase;

static const GlyphSurfaceCase GLYPH_SURFACE_CASES[] = {
    {"surface_u4_abgr", SCE_GXM_COLOR_FORMAT_U4U4U4U4_ABGR, SCE_GXM_TEXTURE_FORMAT_U4U4U4U4_ABGR, 0x000Fu},
    {"surface_u4_argb", SCE_GXM_COLOR_FORMAT_U4U4U4U4_ARGB, SCE_GXM_TEXTURE_FORMAT_U4U4U4U4_ARGB, 0x0F00u},
    {"surface_u4_rgba", SCE_GXM_COLOR_FORMAT_U4U4U4U4_RGBA, SCE_GXM_TEXTURE_FORMAT_U4U4U4U4_RGBA, 0xF000u},
    {"surface_u4_bgra", SCE_GXM_COLOR_FORMAT_U4U4U4U4_BGRA, SCE_GXM_TEXTURE_FORMAT_U4U4U4U4_BGRA, 0x00F0u},
    {"surface_u565_bgr", SCE_GXM_COLOR_FORMAT_U5U6U5_BGR, SCE_GXM_TEXTURE_FORMAT_U5U6U5_BGR, 0x001Fu},
    {"surface_u565_rgb", SCE_GXM_COLOR_FORMAT_U5U6U5_RGB, SCE_GXM_TEXTURE_FORMAT_U5U6U5_RGB, 0xF800u},
    {"surface_u1555_abgr", SCE_GXM_COLOR_FORMAT_U1U5U5U5_ABGR, SCE_GXM_TEXTURE_FORMAT_U1U5U5U5_ABGR, 0x001Fu},
    {"surface_u1555_argb", SCE_GXM_COLOR_FORMAT_U1U5U5U5_ARGB, SCE_GXM_TEXTURE_FORMAT_U1U5U5U5_ARGB, 0x7C00u},
    {"surface_u5551_rgba", SCE_GXM_COLOR_FORMAT_U5U5U5U1_RGBA, SCE_GXM_TEXTURE_FORMAT_U5U5U5U1_RGBA, 0xF800u},
    {"surface_u5551_bgra", SCE_GXM_COLOR_FORMAT_U5U5U5U1_BGRA, SCE_GXM_TEXTURE_FORMAT_U5U5U5U1_BGRA, 0x003Eu},
};

#define GLYPH_SAMPLES 3

/*
 * A 16-bit surface drawn once and sampled from then on, as Killzone: Mercenary keeps its HUD texts: a red rectangle
 * with alpha 0 is the glyph. The word in memory has red where the format names it (_draw: a save state keeps that
 * word, and after a load the texture is read from it), and three later scenes that write only red show the glyph and
 * nothing around it (_kept).
 */
static void run_glyph_surface_case(Offscreen *target, const GlyphSurfaceCase *testCase)
{
    char check[64];
    Offscreen surface;
    if (!gfx_offscreen_create_format(&surface, TEX_SIZE, TEX_SIZE, testCase->colorFormat, 2))
    {
        snprintf(check, sizeof(check), "%s_draw", testCase->name);
        result_add(AREA, check, RESULT_FAIL, "cannot create the surface");
        return;
    }
    gfx_offscreen_begin(&surface);
    gfx_set_blend(BLEND_NONE);
    gfx_draw_rect(8, 8, 16, 16, RGBA(255, 0, 0, 0));
    gfx_offscreen_end(&surface);

    const volatile uint16_t *pixels = (const volatile uint16_t *)surface.colorData;
    uint16_t drawn = pixels[16 * TEX_SIZE + 16];
    uint16_t around = pixels[40 * TEX_SIZE + 40];
    snprintf(check, sizeof(check), "%s_draw", testCase->name);
    result_check(AREA, check, drawn == testCase->red && around == 0, "%04X want %04X, around %04X", drawn,
                 testCase->red, around);

    SceGxmTexture texture;
    sceGxmTextureInitLinear(&texture, surface.colorData, testCase->textureFormat, TEX_SIZE, TEX_SIZE, 0);
    sceGxmTextureSetMinFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    sceGxmTextureSetMagFilter(&texture, SCE_GXM_TEXTURE_FILTER_POINT);
    int shown = 0;
    uint32_t glyph = 0;
    uint32_t outside = 0;
    for (int sample = 0; sample < GLYPH_SAMPLES; sample++)
    {
        gfx_offscreen_begin(target);
        gfx_clear(RGBA(0, 0, 0, 255));
        gfx_set_blend(BLEND_MASK_RED);
        draw_textured_quad(0, 0, TEX_SIZE, TEX_SIZE, 0.0f, 0.0f, 1.0f, 1.0f, &texture);
        gfx_offscreen_end(target);
        glyph = gfx_offscreen_pixel(target, 16, 16);
        outside = gfx_offscreen_pixel(target, 40, 40);
        if (color_near(glyph, 255, 0, 0, 255, 0) && color_near(outside, 0, 0, 0, 255, 0))
        {
            shown++;
        }
    }
    snprintf(check, sizeof(check), "%s_kept", testCase->name);
    result_check(AREA, check, shown == GLYPH_SAMPLES, "%d of %d scenes; glyph %08X, around %08X", shown, GLYPH_SAMPLES,
                 (unsigned int)glyph, (unsigned int)outside);
    gfx_offscreen_destroy(&surface);
}

static void check_glyph_surfaces(Offscreen *target)
{
    for (size_t index = 0; index < ARRAY_COUNT(GLYPH_SURFACE_CASES); index++)
    {
        run_glyph_surface_case(target, &GLYPH_SURFACE_CASES[index]);
    }
}

static int count_edge_pixels(const Offscreen *target)
{
    int partial = 0;
    for (int y = 0; y < TEX_SIZE; y++)
    {
        for (int x = 0; x < TEX_SIZE; x++)
        {
            int red = COLOR_R(gfx_offscreen_pixel(target, x, y));
            if (red > 20 && red < 235)
            {
                partial++;
            }
        }
    }
    return partial;
}

static void draw_edge_triangle(void)
{
    ColorVertex triangle[3] = {
        {0, 0, 0, RGBA(255, 255, 255, 255)},
        {64, 0, 0, RGBA(255, 255, 255, 255)},
        {0, 50, 0, RGBA(255, 255, 255, 255)},
    };
    gfx_draw_color(triangle, 3, SCE_GXM_PRIMITIVE_TRIANGLES);
}

static void check_msaa(Offscreen *target)
{
    gfx_offscreen_begin(target);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    draw_edge_triangle();
    gfx_offscreen_end(target);
    int plainEdges = count_edge_pixels(target);

    Offscreen msaaTarget;
    if (!gfx_offscreen_create(&msaaTarget, TEX_SIZE, TEX_SIZE, true))
    {
        result_add(AREA, "msaa_4x_edges", RESULT_FAIL, "cannot create 4x MSAA target");
        return;
    }
    gfx_offscreen_begin(&msaaTarget);
    gfx_clear(RGBA(0, 0, 0, 255));
    gfx_set_blend(BLEND_NONE);
    draw_edge_triangle();
    gfx_offscreen_end(&msaaTarget);
    int msaaEdges = count_edge_pixels(&msaaTarget);
    uint32_t inside = gfx_offscreen_pixel(&msaaTarget, 8, 8);
    result_check(AREA, "no_msaa_hard_edges", plainEdges == 0, "%d partial pixels", plainEdges);
    result_check(AREA, "msaa_4x_edges", msaaEdges >= 20 && color_near(inside, 255, 255, 255, 255, 0),
                 "%d partial pixels, inside %08X", msaaEdges, (unsigned int)inside);
    gfx_offscreen_destroy(&msaaTarget);
}

/* User clip planes (vertex outputs 1 bits 0-7): a draw is clipped where an active plane's distance is negative; the
 * distances are the vertex components x, y, z, w in plane order. A plane the program does not output clips nothing,
 * also below a higher active plane (a gap: only plane 3, planes 1-2). Quadrants: TL TR BL BR, 1 = covered. */
typedef struct ClipPlaneCase
{
    const char *name;
    uint32_t planes;
    int covered[4];
} ClipPlaneCase;

static const ClipPlaneCase CLIP_PLANE_CASES[] = {
    {"clip_planes_none", 0x00, {1, 1, 1, 1}},
    {"clip_plane_0", 0x01, {0, 1, 0, 1}},
    {"clip_planes_0_3", 0x0F, {0, 1, 0, 0}},
    {"clip_planes_gap_1", 0x02, {0, 1, 0, 1}},
    {"clip_planes_gap_3", 0x08, {0, 1, 0, 1}},
    {"clip_planes_gap_1_2", 0x06, {0, 1, 0, 0}},
    {"clip_planes_gap_0_2", 0x05, {0, 1, 0, 0}},
};

static void check_user_clip_planes(Offscreen *target)
{
    /* (-1, -1), (3, -1), (-1, 3) in clip coordinates: the whole target, z 0.5, w 1 */
    static const float triangle[12] = {-1.0f, -1.0f, 0.5f, 1.0f, 3.0f, -1.0f, 0.5f, 1.0f, -1.0f, 3.0f, 0.5f, 1.0f};
    static const int samples[4][2] = {{16, 16}, {48, 16}, {16, 48}, {48, 48}};
    for (size_t index = 0; index < ARRAY_COUNT(CLIP_PLANE_CASES); index++)
    {
        const ClipPlaneCase *clipCase = &CLIP_PLANE_CASES[index];
        gfx_offscreen_begin(target);
        gfx_clear(RGBA(0, 0, 0, 255));
        gfx_set_blend(BLEND_NONE);
        bool drawn = gfx_draw_clip_planes(clipCase->planes, triangle, 3, RGBA(0, 255, 0, 255));
        gfx_offscreen_end(target);
        if (!drawn)
        {
            result_add(AREA, clipCase->name, RESULT_FAIL, "the clip-plane vertex program was not created");
            continue;
        }
        bool pass = true;
        uint32_t pixels[4];
        for (int quadrant = 0; quadrant < 4; quadrant++)
        {
            pixels[quadrant] = gfx_offscreen_pixel(target, samples[quadrant][0], samples[quadrant][1]);
            bool expectCovered = clipCase->covered[quadrant] != 0;
            pass = pass && color_near(pixels[quadrant], 0, expectCovered ? 255 : 0, 0, 255, 0);
        }
        result_check(AREA, clipCase->name, pass, "planes %02X: TL %08X TR %08X BL %08X BR %08X",
                     (unsigned int)clipCase->planes, (unsigned int)pixels[0], (unsigned int)pixels[1],
                     (unsigned int)pixels[2], (unsigned int)pixels[3]);
    }
}

/* sceGxmPrecomputedVertexStateSetAllUniformBuffers (FIFA 13 sets every precomputed state's buffers with it): NULL
 * state and NULL array are SCE_GXM_ERROR_INVALID_POINTER, a valid call returns 0. */
static void check_precomputed_set_all_uniform_buffers(void)
{
    int results[3] = { 1, 1, 1 };
    bool made = gfx_precomputed_set_all_uniform_buffers(results);
    result_check(AREA, "precomputed_set_all_uniform_buffers",
                 made && results[0] == (int)SCE_GXM_ERROR_INVALID_POINTER &&
                     results[1] == (int)SCE_GXM_ERROR_INVALID_POINTER && results[2] == 0,
                 "state %d, NULL state %08X, NULL array %08X, valid %08X", made ? 1 : 0, (unsigned int)results[0],
                 (unsigned int)results[1], (unsigned int)results[2]);
}

void test_graphics_run(void)
{
    results_clear_area(AREA);
    app_show_progress("Graphics", "sceGxm checks (offscreen + readback) ...");
    g_textureMemory = (uint8_t *)gfx_alloc_gpu(TEXTURE_MEMORY_SIZE, false, &g_textureUid);
    Offscreen target;
    bool created = g_textureMemory != NULL && gfx_offscreen_create(&target, TEX_SIZE, TEX_SIZE, false);
    result_check(AREA, "offscreen_target", created, "%dx%d A8B8G8R8 + S8D24", TEX_SIZE, TEX_SIZE);
    if (!created)
    {
        return;
    }
    check_clear_and_primitives(&target);
    check_textures(&target);
    check_samplers(&target);
    check_blending(&target);
    check_depth_stencil(&target);
    check_near_plane(&target);
    check_render_to_texture(&target);
    check_render_to_texture_tiled_rows(&target);
    check_surface_swizzles(&target);
    check_glyph_surfaces(&target);
    check_surface_cpu_rewrite();
    check_texture_rewrite_same_set(&target);
    check_texture_over_old_target(&target);
    check_msaa(&target);
    test_graphics_fetch_run();
    test_graphics_near_run();
    test_graphics_depthload_run();
    test_graphics_owndepth_run();
    test_graphics_face_run();
    test_graphics_c10_run();
    test_graphics_alu_run();
    test_graphics_sop_run();
    test_graphics_global_run();
    test_graphics_stencilmem_run();
    test_graphics_memory_run();
    test_graphics_uniformreuse_run();
    test_graphics_chain_run();
    test_graphics_held_run();
    test_graphics_threads_run();
    test_graphics_bindings_run();
    test_graphics_reads_run();
    check_user_clip_planes(&target);
    check_precomputed_set_all_uniform_buffers();
    gfx_offscreen_destroy(&target);
    gfx_free_gpu(g_textureUid, g_textureMemory);
    g_textureUid = -1;
    g_textureMemory = NULL;
}
