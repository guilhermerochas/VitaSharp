/*
 * Programmable blending (framebuffer fetch) of native-colour fragment programs, part of the gfx area.
 *
 * A native-colour program writes its output registers to the surface unconverted, and a program with the fragment
 * colour flag gets the pixel back in its output registers before it runs. Call of Duty: Black Ops Declassified's
 * bullet-hole decals write U32x2 words (packed bytes) into an F16F16F16F16 G-buffer and read them back to blend; the
 * halves those bytes form are often NaNs or infinities, and they must come back bit-exact.
 *
 * Each case draws a quad with a "writer" program (LIMM: constant words into o0/o1) and, in the same scene, a second
 * quad with a "reader" program (the fragment colour flag; VBW: XOR an immediate into each fetched word), then reads
 * the surface back: the words must be exactly (written ^ xor). Cases:
 *   fetch_u32x2_half4   U32x2 words with NaN / Inf / signalling-NaN halves on F16F16F16F16 (the decal)
 *   fetch_u32_half2     one U32 word with NaN halves on F16F16
 *   fetch_half4_float   neighbour: F16x4 output of finite halves on F16F16F16F16
 *   fetch_half4_special a half4 reader over +Inf / -Inf / a NaN with payload / the largest half on F16F16F16F16
 *                       (written exactly by a U32x2 writer): the reader's registers get the halves unconverted and
 *                       store them back the same way (the XOR makes one a signalling NaN)
 *   fetch_uchar4        neighbour: U8x4 output on A8B8G8R8
 *   fetch_moved_words   the U32x2 words again, with a reader that copies the second word over the first (VMOV): the
 *   fetch_moved_halves  translator writes this one without shaderc (VITASHARP_SHADER_SPIRV_DIRECT=1); also on F16x4
 * plus write_* checks of the writer alone, so a failing fetch is told apart from a failing write.
 *
 * Half-float output registers on an A8B8G8R8 surface: the tile buffer keeps the HALF4 registers of every pixel for the
 * whole scene, so programs that read the colour back accumulate in half floats and only the store rounds and clamps
 * (Killzone Mercenary's light passes; 8 bits kept at every draw showed rings). Programs: V16NMAD adds or multiplies a
 * constant (LIMM into pa0/pa1), then VBW ends the program. Cases:
 *   fetch_half4_on_u8             eight draws adding 1/1024 in one scene: 2/255
 *   fetch_half4_on_u8_above_one   one draw adding 2.0, one multiplying by 0.25: 0.5, not 0.25
 *   fetch_half4_on_u8_scenes      neighbour: eight scenes of one draw adding 1/1024 each store 0
 *
 * No shader compiler is available to homebrew (README, "Not covered"), so the programs are built here: the header of
 * the precompiled vita2d color_f program (one COLOR varying, no parameters) with the flags, the output type and the
 * USSE code replaced. The instruction encodings are the ones VitaSharp's decoder and Vita3K use (LIMM, VBW).
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define FETCH_SIZE 16
#define FETCH_PROGRAM_MAX 512

#define GXP_FLAG_NATIVE_COLOR 0x40u
#define GXP_FLAG_FRAG_COLOR_USED 0x80u
#define GXP_PARAM_TYPE_F16 1u
#define GXP_PARAM_TYPE_U32 3u
#define GXP_PARAM_TYPE_U8 7u
#define TEMPLATE_CODE_OFFSET 0xC0u
#define TEMPLATE_CODE_COUNT 2u

extern const SceGxmProgram gxp_color_f;

typedef struct FetchProgram
{
    uint8_t bytes[FETCH_PROGRAM_MAX] __attribute__((aligned(16)));
    SceGxmFragmentProgram *fragment;
} FetchProgram;

typedef struct FetchCase
{
    const char *fetchCheck;
    const char *writeCheck;
    SceGxmColorFormat format;
    int bytesPerPixel;
    uint8_t outputType;
    int words;
    uint32_t written[2];
    uint16_t xorValue[2];
    bool moves; /* the reader copies the second word over the first instead of the XOR */
    uint8_t writerOutputType; /* 0: the writer is declared like the reader */
} FetchCase;

#define FETCH_CASES 7

static FetchProgram g_writers[FETCH_CASES];
static FetchProgram g_readers[FETCH_CASES];
static FetchProgram g_halfPrograms[3];

static uint32_t read32(const uint8_t *bytes, uint32_t offset)
{
    return (uint32_t)bytes[offset] | ((uint32_t)bytes[offset + 1] << 8) | ((uint32_t)bytes[offset + 2] << 16) |
           ((uint32_t)bytes[offset + 3] << 24);
}

static void write32(uint8_t *bytes, uint32_t offset, uint32_t value)
{
    bytes[offset] = (uint8_t)value;
    bytes[offset + 1] = (uint8_t)(value >> 8);
    bytes[offset + 2] = (uint8_t)(value >> 16);
    bytes[offset + 3] = (uint8_t)(value >> 24);
}

/* LIMM: output register "reg" = value ("11111100sn10deiiiiiipppmmmmm--tt----uuuuuuuvvvvvvvvvvvvvvvvvvvvv"). */
static uint64_t usse_limm_output(unsigned int reg, uint32_t value, bool end)
{
    uint64_t instruction = 0xFCull << 56;
    instruction |= 1ull << 53;
    if (end)
    {
        instruction |= 1ull << 50;
    }
    instruction |= (uint64_t)((value >> 26) & 0x3Fu) << 44;
    instruction |= (uint64_t)((value >> 21) & 0x1Fu) << 36;
    instruction |= 1ull << 32; /* destination bank: output */
    instruction |= (uint64_t)(reg & 0x7Fu) << 21;
    instruction |= value & 0x1FFFFFu;
    return instruction;
}

/* VBW XOR: output register "reg" ^= immediate, 32-bit
 * ("01ooopppsnrydecxaaaaittttthhbwkkffggjjjjjjjlllllllmmmmmmmqqqqqqq"). */
static uint64_t usse_xor_output(unsigned int reg, uint16_t value, bool end)
{
    uint64_t instruction = 1ull << 62;
    instruction |= 3ull << 59; /* op XOR */
    if (end)
    {
        instruction |= 1ull << 50;
    }
    instruction |= 1ull << 48;                              /* source 2 extended bank */
    instruction |= (uint64_t)((value >> 14) & 0x3u) << 36;  /* immediate bits 14-15 */
    instruction |= 1ull << 32;                              /* destination bank: output */
    instruction |= 1ull << 30;                              /* source 1 bank: output */
    instruction |= 2ull << 28;                              /* source 2 bank (extended): immediate */
    instruction |= (uint64_t)(reg & 0x7Fu) << 21;           /* destination */
    instruction |= (uint64_t)((value >> 7) & 0x7Fu) << 14;  /* immediate bits 7-13 */
    instruction |= (uint64_t)(reg & 0x7Fu) << 7;            /* source 1 */
    instruction |= value & 0x7Fu;                           /* immediate bits 0-6 */
    return instruction;
}

/* VMOV.S32: output register "reg" = output register "source"
 * ("00111pppstrydecbmmaanoooiwwwwkllffgghhhhjjjjjjqqqqqquuuuuuvvvvvv"). */
static uint64_t usse_move_output(unsigned int reg, unsigned int source, bool end)
{
    uint64_t instruction = 7ull << 59;
    instruction |= 1ull << 55; /* skip when the fragment is not covered */
    if (end)
    {
        instruction |= 1ull << 50;
    }
    instruction |= 2ull << 40;                      /* type S32 */
    instruction |= 1ull << 32;                      /* destination bank: output */
    instruction |= 1ull << 30;                      /* source bank: output */
    instruction |= 1ull << 24;                      /* one component */
    instruction |= (uint64_t)(reg & 0x3Fu) << 18;   /* destination */
    instruction |= (uint64_t)(source & 0x3Fu) << 6; /* source */
    return instruction;
}

/* The color_f header with new flags, output type and code (the phase instruction of color_f kept first). */
static bool build_program(FetchProgram *program, uint32_t extraFlags, uint8_t outputType, int components,
                          const uint64_t *code, int codeCount)
{
    const uint8_t *templateBytes = (const uint8_t *)&gxp_color_f;
    uint32_t templateSize = read32(templateBytes, 0x08);
    uint32_t count = (uint32_t)codeCount + 1;
    uint32_t delta = (count - TEMPLATE_CODE_COUNT) * 8;
    if (templateSize + delta > FETCH_PROGRAM_MAX)
    {
        return false;
    }
    memset(program->bytes, 0, sizeof(program->bytes));
    memcpy(program->bytes, templateBytes, TEMPLATE_CODE_OFFSET + 8);
    memcpy(program->bytes + TEMPLATE_CODE_OFFSET + count * 8, templateBytes + TEMPLATE_CODE_OFFSET + TEMPLATE_CODE_COUNT * 8,
           templateSize - (TEMPLATE_CODE_OFFSET + TEMPLATE_CODE_COUNT * 8));
    uint8_t *bytes = program->bytes;
    write32(bytes, 0x08, templateSize + delta);
    /* a different binary GUID per program (the patcher may key on it) */
    write32(bytes, 0x0C, read32(bytes, 0x0C) ^ (extraFlags << 8) ^ ((uint32_t)outputType << 4) ^ (uint32_t)components ^
                             (uint32_t)code[0]);
    write32(bytes, 0x14, read32(bytes, 0x14) | GXP_FLAG_NATIVE_COLOR | extraFlags);
    write32(bytes, 0x3C, count);
    /* the self-relative offsets that point past the code move with it */
    static const uint32_t OFFSET_FIELDS[] = {0x28, 0x68, 0x74, 0x7C, 0x84, 0x8C, 0x94};
    for (size_t index = 0; index < ARRAY_COUNT(OFFSET_FIELDS); index++)
    {
        uint32_t field = OFFSET_FIELDS[index];
        if (field + read32(bytes, field) >= TEMPLATE_CODE_OFFSET + TEMPLATE_CODE_COUNT * 8)
        {
            write32(bytes, field, read32(bytes, field) + delta);
        }
    }
    uint32_t varyings = 0x2C + read32(bytes, 0x2C);
    bytes[varyings + 10] = outputType;
    bytes[varyings + 11] = (uint8_t)components;
    for (int index = 0; index < codeCount; index++)
    {
        uint32_t offset = TEMPLATE_CODE_OFFSET + 8 + (uint32_t)index * 8;
        write32(bytes, offset, (uint32_t)code[index]);
        write32(bytes, offset + 4, (uint32_t)(code[index] >> 32));
    }
    return true;
}

static uint8_t components_of(uint8_t outputType, const FetchCase *testCase)
{
    return outputType == GXP_PARAM_TYPE_U32 ? (uint8_t)testCase->words : 4;
}

static bool prepare_programs(int index, const FetchCase *testCase)
{
    if (g_writers[index].fragment != NULL && g_readers[index].fragment != NULL)
    {
        return true;
    }
    uint64_t writer[2];
    uint64_t reader[2];
    for (int word = 0; word < testCase->words; word++)
    {
        bool last = word == testCase->words - 1;
        writer[word] = usse_limm_output((unsigned int)word, testCase->written[word], last);
        reader[word] = usse_xor_output((unsigned int)word, testCase->xorValue[word], last);
    }
    int readerCount = testCase->words;
    if (testCase->moves)
    {
        reader[0] = usse_move_output(0, 1, true);
        readerCount = 1;
    }
    uint8_t writerType = testCase->writerOutputType != 0 ? testCase->writerOutputType : testCase->outputType;
    if (!build_program(&g_writers[index], 0, writerType, components_of(writerType, testCase), writer, testCase->words) ||
        !build_program(&g_readers[index], GXP_FLAG_FRAG_COLOR_USED, testCase->outputType,
                       components_of(testCase->outputType, testCase), reader, readerCount))
    {
        return false;
    }
    g_writers[index].fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_writers[index].bytes,
                                                            testCase->writeCheck, SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    g_readers[index].fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_readers[index].bytes,
                                                            testCase->fetchCheck, SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    return g_writers[index].fragment != NULL && g_readers[index].fragment != NULL;
}

/* Compares the words of the pixel in the middle with the wanted ones; records the check. */
static void check_words(const Offscreen *target, const char *check, int words, const uint32_t *wanted)
{
    uint32_t got[2] = {0, 0};
    bool same = true;
    for (int word = 0; word < words; word++)
    {
        got[word] = gfx_offscreen_word(target, FETCH_SIZE / 2, FETCH_SIZE / 2, word);
        same = same && got[word] == wanted[word];
    }
    if (words == 2)
    {
        result_check(AREA, check, same, "%08X %08X want %08X %08X", (unsigned int)got[0], (unsigned int)got[1],
                     (unsigned int)wanted[0], (unsigned int)wanted[1]);
    }
    else
    {
        result_check(AREA, check, same, "%08X want %08X", (unsigned int)got[0], (unsigned int)wanted[0]);
    }
}

static void run_fetch_case(int index, const FetchCase *testCase)
{
    Offscreen target;
    bool created = gfx_offscreen_create_format(&target, FETCH_SIZE, FETCH_SIZE, testCase->format,
                                               testCase->bytesPerPixel);
    if (!created || !prepare_programs(index, testCase))
    {
        result_check(AREA, testCase->writeCheck, false, "target %d programs %d", created,
                     g_writers[index].fragment != NULL && g_readers[index].fragment != NULL);
        result_check(AREA, testCase->fetchCheck, false, "not run");
        if (created)
        {
            gfx_offscreen_destroy(&target);
        }
        return;
    }

    /* the writer alone */
    gfx_offscreen_begin(&target);
    gfx_draw_rect_with(g_writers[index].fragment, 0, 0, FETCH_SIZE, FETCH_SIZE);
    gfx_offscreen_end(&target);
    check_words(&target, testCase->writeCheck, testCase->words, testCase->written);

    /* writer, then the reader over it in the same scene (as the decal over the G-buffer) */
    gfx_offscreen_begin(&target);
    gfx_draw_rect_with(g_writers[index].fragment, 0, 0, FETCH_SIZE, FETCH_SIZE);
    gfx_draw_rect_with(g_readers[index].fragment, 0, 0, FETCH_SIZE, FETCH_SIZE);
    gfx_offscreen_end(&target);
    uint32_t wanted[2];
    for (int word = 0; word < testCase->words; word++)
    {
        wanted[word] = testCase->moves ? testCase->written[1] : testCase->written[word] ^ testCase->xorValue[word];
    }
    check_words(&target, testCase->fetchCheck, testCase->words, wanted);
    gfx_offscreen_destroy(&target);
}

/* Overlapping primitives of ONE programmable-blending draw: on the Vita every fragment reads what the earlier
 * primitives of the same draw wrote. The writer stores FF000000; one draw of the same rectangle "copies" times (two
 * triangles a copy) with the XOR reader (o0 ^= FFFF) runs over it. The two triangles of a copy share the diagonal and do
 * not overlap: each pixel is XORed once per copy. An even number of copies in primitive order leaves FF000000 (a read of
 * the colour from before the draw leaves FF00FFFF); one copy leaves FF00FFFF, which shows that the reader draws. Bytes 00 and FF only, so the surface-gamma (sRGB)
 * cases are exact through the linear conversion. The large draws have more primitives (300) than the renderer splits
 * into pieces (256): only fragment-shader interlock or rasterization-order access keeps their order. */
static FetchProgram g_overlapWriter;
static FetchProgram g_overlapReader;

static bool prepare_overlap_programs(void)
{
    if (g_overlapWriter.fragment != NULL && g_overlapReader.fragment != NULL)
    {
        return true;
    }
    uint64_t writer = usse_limm_output(0, 0xFF000000u, true);
    uint64_t reader = usse_xor_output(0, 0xFFFFu, true);
    if (!build_program(&g_overlapWriter, 0, GXP_PARAM_TYPE_U8, 4, &writer, 1) ||
        !build_program(&g_overlapReader, GXP_FLAG_FRAG_COLOR_USED, GXP_PARAM_TYPE_U8, 4, &reader, 1))
    {
        return false;
    }
    g_overlapWriter.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_overlapWriter.bytes, "overlap_writer",
                                                           SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    g_overlapReader.fragment = gfx_custom_fragment_program((const SceGxmProgram *)g_overlapReader.bytes, "overlap_reader",
                                                           SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    return g_overlapWriter.fragment != NULL && g_overlapReader.fragment != NULL;
}

static void run_overlap_case(const char *check, bool gamma, int copies)
{
    Offscreen target;
    bool created = gfx_offscreen_create_format(&target, FETCH_SIZE, FETCH_SIZE, SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4);
    if (!created || !prepare_overlap_programs())
    {
        result_check(AREA, check, false, "target %d programs %d", created,
                     g_overlapWriter.fragment != NULL && g_overlapReader.fragment != NULL);
        if (created)
        {
            gfx_offscreen_destroy(&target);
        }
        return;
    }
    if (gamma)
    {
        sceGxmColorSurfaceSetGammaMode(&target.colorSurface, SCE_GXM_COLOR_SURFACE_GAMMA_R);
    }
    gfx_offscreen_begin(&target);
    gfx_draw_rect_with(g_overlapWriter.fragment, 0, 0, FETCH_SIZE, FETCH_SIZE);
    gfx_draw_rect_repeat_with(g_overlapReader.fragment, 0, 0, FETCH_SIZE, FETCH_SIZE, copies);
    gfx_offscreen_end(&target);
    uint32_t wanted = copies % 2 == 0 ? 0xFF000000u : 0xFF00FFFFu;
    check_words(&target, check, 1, &wanted);
    gfx_offscreen_destroy(&target);
}

/* V16NMAD o0.xyzw = o0.xyzw (op) pa0.xyzw, halves (the instruction has no end flag). */
#define USSE_ADD_OUTPUT_PA0 0x10A4478560041000ull
#define USSE_MULTIPLY_OUTPUT_PA0 0x10A4478560040000ull
#define HALF_TINY 0x1400u    /* 1/1024 */
#define HALF_TWO 0x4000u     /* 2.0 */
#define HALF_QUARTER 0x3400u /* 0.25 */

/* A HALF4 program that reads the pixel and adds (or multiplies by) the half "value" in every component. */
static SceGxmFragmentProgram *half_program(int index, bool multiply, uint32_t value, const char *name)
{
    FetchProgram *program = &g_halfPrograms[index];
    if (program->fragment != NULL)
    {
        return program->fragment;
    }
    uint32_t pair = value | (value << 16);
    /* LIMM to the primary attributes: the destination bank field (bits 32-33) is 2 instead of 1 (output) */
    const uint64_t toPrimary = (1ull << 32) ^ (2ull << 32);
    const uint64_t code[4] = {
        usse_limm_output(0, pair, false) ^ toPrimary,
        usse_limm_output(1, pair, false) ^ toPrimary,
        multiply ? USSE_MULTIPLY_OUTPUT_PA0 : USSE_ADD_OUTPUT_PA0,
        usse_xor_output(0, 0, true),
    };
    if (!build_program(program, GXP_FLAG_FRAG_COLOR_USED, GXP_PARAM_TYPE_F16, 4, code, 4))
    {
        return NULL;
    }
    /* (a GUID of its own: build_program only mixes the first instruction in) */
    write32(program->bytes, 0x0C, read32(program->bytes, 0x0C) ^ ((uint32_t)(index + 1) << 24));
    program->fragment = gfx_custom_fragment_program((const SceGxmProgram *)program->bytes, name,
                                                    SCE_GXM_OUTPUT_REGISTER_FORMAT_HALF4);
    return program->fragment;
}

/* An A8B8G8R8 target with 64-bit output registers, as HALF4 programs need; all zero. */
static bool create_half_target(Offscreen *target)
{
    return gfx_offscreen_create_format(target, FETCH_SIZE, FETCH_SIZE, SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4) &&
           sceGxmColorSurfaceInit(&target->colorSurface, SCE_GXM_COLOR_FORMAT_A8B8G8R8, SCE_GXM_COLOR_SURFACE_LINEAR,
                                  SCE_GXM_COLOR_SURFACE_SCALE_NONE, SCE_GXM_OUTPUT_REGISTER_SIZE_64BIT, FETCH_SIZE,
                                  FETCH_SIZE, FETCH_SIZE, target->colorData) >= 0;
}

static void run_half_cases(void)
{
    SceGxmFragmentProgram *addTiny = half_program(0, false, HALF_TINY, "half_add_tiny");
    SceGxmFragmentProgram *addTwo = half_program(1, false, HALF_TWO, "half_add_two");
    SceGxmFragmentProgram *quarter = half_program(2, true, HALF_QUARTER, "half_quarter");
    Offscreen sum;
    Offscreen above;
    Offscreen scenes;
    bool created = create_half_target(&sum);
    created = create_half_target(&above) && created;
    created = create_half_target(&scenes) && created;
    if (!created || addTiny == NULL || addTwo == NULL || quarter == NULL)
    {
        result_check(AREA, "fetch_half4_on_u8", false, "targets %d programs %d %d %d", created, addTiny != NULL,
                     addTwo != NULL, quarter != NULL);
        result_check(AREA, "fetch_half4_on_u8_above_one", false, "not run");
        result_check(AREA, "fetch_half4_on_u8_scenes", false, "not run");
        return;
    }

    const uint32_t twoOf255 = 0x02020202u;
    gfx_offscreen_begin(&sum);
    for (int draw = 0; draw < 8; draw++)
    {
        gfx_draw_rect_with(addTiny, 0, 0, FETCH_SIZE, FETCH_SIZE);
    }
    gfx_offscreen_end(&sum);
    check_words(&sum, "fetch_half4_on_u8", 1, &twoOf255);

    gfx_offscreen_begin(&above);
    gfx_draw_rect_with(addTwo, 0, 0, FETCH_SIZE, FETCH_SIZE);
    gfx_draw_rect_with(quarter, 0, 0, FETCH_SIZE, FETCH_SIZE);
    gfx_offscreen_end(&above);
    uint32_t half = gfx_offscreen_word(&above, FETCH_SIZE / 2, FETCH_SIZE / 2, 0);
    /* 127.5: either neighbour */
    result_check(AREA, "fetch_half4_on_u8_above_one", half == 0x7F7F7F7Fu || half == 0x80808080u,
                 "%08X want 7F7F7F7F or 80808080", (unsigned int)half);

    const uint32_t nothing = 0;
    for (int scene = 0; scene < 8; scene++)
    {
        gfx_offscreen_begin(&scenes);
        gfx_draw_rect_with(addTiny, 0, 0, FETCH_SIZE, FETCH_SIZE);
        gfx_offscreen_end(&scenes);
    }
    check_words(&scenes, "fetch_half4_on_u8_scenes", 1, &nothing);

    gfx_offscreen_destroy(&sum);
    gfx_offscreen_destroy(&above);
    gfx_offscreen_destroy(&scenes);
}

void test_graphics_fetch_run(void)
{
    run_half_cases();
    static const FetchCase CASES[] = {
        /* halves 7E15 (quiet NaN, low byte 15), FFA3 (alpha-like FF byte over A3: negative NaN), 7C00 (+Inf),
         * FC01 (signalling NaN); after the XOR 7E14, FFA3, 7D01 (signalling NaN), FC01 */
        {"fetch_u32x2_half4", "write_u32x2_half4", SCE_GXM_COLOR_FORMAT_F16F16F16F16_ABGR, 8, GXP_PARAM_TYPE_U32, 2,
         {0xFFA37E15u, 0xFC017C00u}, {0x0001u, 0x0101u}},
        /* halves 7C01 (signalling NaN) and FF00 (NaN, low byte 00) */
        {"fetch_u32_half2", "write_u32_half2", SCE_GXM_COLOR_FORMAT_F16F16_GR, 4, GXP_PARAM_TYPE_U32, 1,
         {0xFF007C01u, 0u}, {0x00FEu, 0u}},
        /* finite halves 1.0, -2.0, 0.5, 0.25; after the XOR 1.25, -2.0, 0.625, 0.25 */
        {"fetch_half4_float", "write_half4_float", SCE_GXM_COLOR_FORMAT_F16F16F16F16_ABGR, 8, GXP_PARAM_TYPE_F16, 2,
         {0xC0003C00u, 0x34003800u}, {0x0100u, 0x0100u}},
        /* halves 7C00 (+Inf), FC00 (-Inf), 7E15 (NaN, payload 15), 7BFF (largest half); after the XOR 7D00 (signalling
         * NaN), FC00, 7F15, 7BFF. Through a float view +Inf came back 7FFF and the NaN signs and payloads were lost */
        {"fetch_half4_special", "write_half4_special", SCE_GXM_COLOR_FORMAT_F16F16F16F16_ABGR, 8, GXP_PARAM_TYPE_F16, 2,
         {0xFC007C00u, 0x7BFF7E15u}, {0x0100u, 0x0100u}, false, GXP_PARAM_TYPE_U32},
        /* bytes 20 40 FF 80 (A8B8G8R8) */
        {"fetch_uchar4", "write_uchar4", SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4, GXP_PARAM_TYPE_U8, 1, {0x80FF4020u, 0u},
         {0x5A5Au, 0u}},
        {"fetch_moved_words", "write_moved_words", SCE_GXM_COLOR_FORMAT_F16F16F16F16_ABGR, 8, GXP_PARAM_TYPE_U32, 2,
         {0xFFA37E15u, 0xFC017C00u}, {0u, 0u}, true},
        {"fetch_moved_halves", "write_moved_halves", SCE_GXM_COLOR_FORMAT_F16F16F16F16_ABGR, 8, GXP_PARAM_TYPE_F16, 2,
         {0xC0003C00u, 0x34003800u}, {0u, 0u}, true},
    };
    _Static_assert(ARRAY_COUNT(CASES) == FETCH_CASES, "one program pair per case");
    for (size_t index = 0; index < ARRAY_COUNT(CASES); index++)
    {
        run_fetch_case((int)index, &CASES[index]);
    }
    /* the neighbours: one copy (no overlap), and two copies (four triangles, few enough to be drawn in pieces) */
    run_overlap_case("fetch_overlap_once", false, 1);
    run_overlap_case("fetch_overlap_once_srgb", true, 1);
    run_overlap_case("fetch_overlap_small", false, 2);
    run_overlap_case("fetch_overlap_small_srgb", true, 2);
    run_overlap_case("fetch_overlap_large", false, 150);
    run_overlap_case("fetch_overlap_large_srgb", true, 150);
}
