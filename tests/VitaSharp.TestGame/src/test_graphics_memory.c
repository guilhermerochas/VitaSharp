/*
 * Memory loads and stores of fragment programs and the index registers, part of the gfx area.
 *
 * Each program reads 32-bit words through the pointer to its uniform buffer "buf" (sa0, USSE VLDST) or names a temporary
 * through index register 1, and shows the four bytes of the word as the colour (VPCK of the bytes to F32x4). The buffer's
 * bytes count up from 0x40. VitaSharp can write these shaders as SPIR-V itself (VITASHARP_SHADER_SPIRV_DIRECT=1) instead
 * of compiling their GLSL: the results are the same both ways.
 *   mem_load_copied      the word at +8 of a 64-byte buffer (copied into the draw's uniform data): 48 49 4A 4B
 *   mem_load_mapped      the same of a 256 KB buffer (read in place)
 *   mem_load_quad        the third of four words loaded at once from +16 (16-byte aligned): 58 59 5A 5B
 *   mem_store_load       a program stores the float 7 (00 00 E0 40) at +8 of the 256 KB buffer; a later scene reads it
 *   mem_store_small      a program stores at +8 of the 64-byte buffer, then shows 12 34 56 78 of a temporary: what
 *                        follows the store runs. The emulator drops the store (it keeps only those into a buffer read in
 *                        place), a Vita does it: the check does not look at the 64-byte buffer. Drawn before the program
 *                        of mem_store_load, whose store must still land
 *   idx_write_read       idx1 = 0x10001 (its low 16 bits: 1), 0x12345678 written to the temporary word idx1 + 1 and
 *                        read back from there
 *   idx_write_word       the same write, read back as r0.z, the word idx1 + 1, without the index register
 *   idx_read             the temporary word idx1 + 0 (r0.y) holds 0xA1B2C3D4, read through the index register; the word
 *                        idx1 * 2 + 0 (r0.z) holds another value
 *
 * A 32-bit operand steps one word per index, a 64-bit one a pair (alu_index_word and alu_index_pair of
 * test_graphics_alu.c). The reads follow a game's: Jak and Daxter's alpha test picks one of three words in a row, and its
 * picture is the Vita's only with one word per index. No game program with a 32-bit indexed write was found: that the
 * write steps as the read does is assumed, not known.
 *
 * The programs are built here, as in test_graphics_stencilmem.c; the codes are the encodings of the instructions named
 * next to them. These results were not confirmed on a Vita yet.
 */
#include <string.h>

#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define MEMORY_SIZE 16
#define COPIED_BYTES 64u
/* buffers of this size are read and written in place by the emulator, not copied per draw */
#define MAPPED_BYTES 0x40000u
#define CODE_OFFSET 0x100u
#define CODE_MAX 8u
#define PROGRAM_BYTES (CODE_OFFSET + CODE_MAX * 8u)
#define GXP_MAGIC 0x00505847u
#define GXP_FLAG_FRAGMENT 1u
#define GXP_PARAM_TYPE_F32 0u
#define GXP_CATEGORY_UNIFORM_BUFFER 4u
#define CHECK_COUNT 8

typedef struct MemoryProgram
{
    uint8_t bytes[PROGRAM_BYTES] __attribute__((aligned(16)));
    SceGxmFragmentProgram *fragment;
} MemoryProgram;

static MemoryProgram g_programs[CHECK_COUNT + 1];

static void write32(uint8_t *bytes, uint32_t offset, uint32_t value)
{
    bytes[offset] = (uint8_t)value;
    bytes[offset + 1] = (uint8_t)(value >> 8);
    bytes[offset + 2] = (uint8_t)(value >> 16);
    bytes[offset + 3] = (uint8_t)(value >> 24);
}

/* A fragment program with one uniform buffer of "bufferBytes" (its pointer in sa0), an F32x4 colour and "code". */
static bool build_program(MemoryProgram *program, const char *name, uint32_t guid, uint32_t bufferBytes,
                          const uint64_t *code, uint32_t codeCount)
{
    if (program->fragment != NULL)
    {
        return true;
    }
    uint8_t *bytes = program->bytes;
    memset(bytes, 0, sizeof(program->bytes));
    write32(bytes, 0x00, GXP_MAGIC);
    write32(bytes, 0x08, CODE_OFFSET + codeCount * 8);
    write32(bytes, 0x0C, 0x4D454D00u + guid); /* a different binary GUID per program */
    write32(bytes, 0x14, GXP_FLAG_FRAGMENT);
    write32(bytes, 0x24, 1);           /* one parameter */
    write32(bytes, 0x28, 0xC0 - 0x28); /* the parameters */
    write32(bytes, 0x2C, 0xA0 - 0x2C); /* the varyings */
    bytes[0x30] = 4;                   /* primary registers */
    write32(bytes, 0x3C, codeCount);
    write32(bytes, 0x40, CODE_OFFSET - 0x40);
    write32(bytes, 0x78, 1); /* one uniform buffer, its pointer in sa0 */
    write32(bytes, 0x7C, 0xE0 - 0x7C);
    bytes[0xA0 + 10] = GXP_PARAM_TYPE_F32;
    bytes[0xA0 + 11] = 4;
    write32(bytes, 0xC0, 0xD0 - 0xC0);
    bytes[0xC4] = GXP_CATEGORY_UNIFORM_BUFFER;
    write32(bytes, 0xC8, bufferBytes);
    memcpy(bytes + 0xD0, "buf", 4);
    for (uint32_t index = 0; index < codeCount; index++)
    {
        write32(bytes, CODE_OFFSET + index * 8, (uint32_t)code[index]);
        write32(bytes, CODE_OFFSET + index * 8 + 4, (uint32_t)(code[index] >> 32));
    }
    program->fragment = gfx_custom_fragment_program((const SceGxmProgram *)bytes, name,
                                                    SCE_GXM_OUTPUT_REGISTER_FORMAT_DECLARED);
    return program->fragment != NULL;
}

static void fill_counting(uint8_t *buffer, uint32_t size)
{
    for (uint32_t index = 0; index < size; index++)
    {
        buffer[index] = (uint8_t)(0x40 + index);
    }
}

/* One scene drawing "program" with "buffer" as its uniform buffer; returns the word of the pixel in the middle. */
static uint32_t draw(Offscreen *target, const MemoryProgram *program, void *buffer)
{
    gfx_offscreen_begin(target);
    sceGxmSetFragmentUniformBuffer(gfx_context(), 0, buffer);
    gfx_draw_rect_with(program->fragment, 0, 0, MEMORY_SIZE, MEMORY_SIZE);
    gfx_offscreen_end(target);
    return gfx_offscreen_word(target, MEMORY_SIZE / 2, MEMORY_SIZE / 2, 0);
}

static void check(const char *check, uint32_t got, uint32_t want)
{
    result_check(AREA, check, got == want, "%08X want %08X", (unsigned int)got, (unsigned int)want);
}

static void run_checks(Offscreen *target, uint8_t *copied, uint8_t *mapped, const char *const *checks)
{
    /* VLDST r8 = [sa0 + 8]; VPCK.F32 pa0..pa3 = the bytes of r8 */
    static const uint64_t LOAD_CODE[] = {0xE8270004A1000100ull, 0x400001BE001D8400ull};
    /* VLDST r8..r11 = the four words at [sa0 + 16]; the bytes of r10 */
    static const uint64_t QUAD_CODE[] = {0xE8273004A1000200ull, 0x400001BE001D8500ull};
    /* VLDST [sa0 + 8] = 0x40E00000 (the float 7) */
    static const uint64_t STORE_CODE[] = {0xF0270004A0000107ull};
    /* LIMM idx1 = 0x10001; LIMM r[idx1 + 1] = 0x12345678; VBW r8 = r[idx1 + 1] | 0; the bytes of r8 */
    static const uint64_t INDEX_CODE[] = {0xFC28000200210001ull, 0xFC20411300345678ull, 0x5003000821000080ull,
                                          0x400001BE001D8400ull};
    /* the same two LIMM; VBW r8 = r0.z | 0; the bytes of r8 */
    static const uint64_t INDEX_WRITE_CODE[] = {0xFC28000200210001ull, 0xFC20411300345678ull, 0x5001000821000100ull,
                                                0x400001BE001D8400ull};
    /* LIMM r0.y = 0xA1B2C3D4; LIMM r0.z = 0x12345678; LIMM idx1 = 0x10001; VBW r8 = r[idx1 + 0] | 0; the bytes of r8 */
    static const uint64_t INDEX_READ_CODE[] = {0xFC2280D00032C3D4ull, 0xFC20411000545678ull, 0xFC28000200210001ull,
                                               0x5003000821000000ull, 0x400001BE001D8400ull};
    /* the store of STORE_CODE, then INDEX_WRITE_CODE */
    static const uint64_t STORE_SMALL_CODE[] = {0xF0270004A0000107ull, 0xFC28000200210001ull, 0xFC20411300345678ull,
                                                0x5001000821000100ull, 0x400001BE001D8400ull};
    MemoryProgram *programs = g_programs;
    if (!build_program(&programs[0], checks[0], 0, COPIED_BYTES, LOAD_CODE, 2) ||
        !build_program(&programs[1], checks[1], 1, MAPPED_BYTES, LOAD_CODE, 2) ||
        !build_program(&programs[2], checks[2], 2, MAPPED_BYTES, QUAD_CODE, 2) ||
        !build_program(&programs[3], checks[3], 3, MAPPED_BYTES, STORE_CODE, 1) ||
        !build_program(&programs[4], checks[4], 4, COPIED_BYTES, INDEX_CODE, 4) ||
        !build_program(&programs[5], checks[5], 5, COPIED_BYTES, INDEX_WRITE_CODE, 4) ||
        !build_program(&programs[6], checks[6], 6, COPIED_BYTES, INDEX_READ_CODE, 5) ||
        !build_program(&programs[7], checks[7], 7, COPIED_BYTES, STORE_SMALL_CODE, 5))
    {
        for (int index = 0; index < CHECK_COUNT; index++)
        {
            result_check(AREA, checks[index], false, "no program");
        }
        return;
    }
    fill_counting(copied, COPIED_BYTES);
    fill_counting(mapped, MAPPED_BYTES);
    check(checks[0], draw(target, &programs[0], copied), 0x4B4A4948u);
    check(checks[1], draw(target, &programs[1], mapped), 0x4B4A4948u);
    check(checks[2], draw(target, &programs[2], mapped), 0x5B5A5958u);
    check(checks[7], draw(target, &programs[7], copied), 0x12345678u);
    draw(target, &programs[3], mapped);
    check(checks[3], draw(target, &programs[1], mapped), 0x40E00000u);
    check(checks[4], draw(target, &programs[4], copied), 0x12345678u);
    check(checks[5], draw(target, &programs[5], copied), 0x12345678u);
    check(checks[6], draw(target, &programs[6], copied), 0xA1B2C3D4u);
}

void test_graphics_memory_run(void)
{
    static const char *const CHECKS[CHECK_COUNT] = {"mem_load_copied", "mem_load_mapped", "mem_load_quad",
                                                    "mem_store_load",  "idx_write_read",  "idx_write_word",
                                                    "idx_read",        "mem_store_small"};
    Offscreen target;
    SceUID copiedUid = -1;
    /* The 256 KB buffer, which a program stores into, is freed at the end on purpose: the vertex buffers of the held
     * scenes (test_graphics_held.c) reuse its memory, and the GPU must read what was written there since, not what the
     * program stored before the free (VitaSharp once drew them black). */
    SceUID mappedUid = -1;
    bool created = gfx_offscreen_create_format(&target, MEMORY_SIZE, MEMORY_SIZE, SCE_GXM_COLOR_FORMAT_A8B8G8R8, 4);
    uint8_t *copied = (uint8_t *)gfx_alloc_gpu(4096, false, &copiedUid);
    uint8_t *mapped = (uint8_t *)gfx_alloc_gpu(MAPPED_BYTES, false, &mappedUid);
    if (created && copied != NULL && mapped != NULL)
    {
        run_checks(&target, copied, mapped, CHECKS);
    }
    else
    {
        for (int index = 0; index < CHECK_COUNT; index++)
        {
            result_check(AREA, CHECKS[index], false, "target %d buffers %d %d", created, copied != NULL, mapped != NULL);
        }
    }
    if (copied != NULL)
    {
        gfx_free_gpu(copiedUid, copied);
    }
    if (mapped != NULL)
    {
        gfx_free_gpu(mappedUid, mapped);
    }
    if (created)
    {
        gfx_offscreen_destroy(&target);
    }
}
