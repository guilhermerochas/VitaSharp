/*
 * Guest registers kept by the CPU backends across blocks (part of the threads area). The ARM64 backend can keep R0-R14
 * in host registers between linked blocks (as on Android) and writes them to the thread's state only when the
 * code leaves for the emulator: an HLE call, a return to the dispatcher, a thread switch. A hot loop with eleven live
 * values (every one a register in the compiled code), the same loop with an HLE call every few iterations (the values
 * live across the SVC in callee-saved registers), and two threads running it at once with sleeps in between (thread
 * switches in the middle) must all end with the checksum computed on a PC from the same C code. On the PC the
 * emulator runs this with the x64 backend: the TestGame checks the results; the ARM64 code itself is checked by the
 * qemu-arm64 run of the unit tests and on the phone.
 * The condition flags too (on Android they stay in the host's flags between blocks): a loop sets them with
 * cmp and subs, calls a function or jumps, and only then reads them (hi, mi, vs, the carry of adc). It must give the
 * values of the same arithmetic written in C, with an HLE call every few iterations and with a thread that sleeps next
 * to it.
 * Doubleword VFP loads and stores too (on Android one access per D register): a 4x4 matrix product with
 * VLDM, NEON multiplications by a scalar and VSTM on matrices aligned to 4 bytes only, against the same product in C on
 * small integers (exact in single precision), and copies of 32 bytes with VLDM/VSTM at every word offset around a page
 * boundary, with the bytes next to the copy untouched.
 * Runs of stores through one base register too (on Android they share their dirty-page marks): VSTM, STM and single stores
 * in one go at every word offset around a page boundary, before and after the program has a data abort handler (the
 * translated code is another one then), with every word of both pages as the same stores written one by one in C.
 * Code outside every module too (a block of sceKernelAllocMemBlockForVM, what a program's own translator writes): small
 * functions that call each other, written, run, written again with other values and run again.
 * Code that runs for the first time all at once too, as after a save state is loaded (there the emulator may have
 * translated it during the load, VITASHARP_STATE_WARMUP=1): 64 different functions, each called a few times, in order,
 * backwards and in order again, must give what the same arithmetic gives in one loop. The area runs again in every run
 * of the game, so a state saved before it and loaded twice runs it with and without code made in advance.
 */
#include <psp2/kernel/sysmem.h>
#include <psp2/kernel/threadmgr.h>

#include "app.h"

#define AREA "threads"
#define JIT_STATE_PRIORITY 0x10000100
#define JIT_STATE_STACK (16 * 1024)

static unsigned int rotate_left(unsigned int value, int amount)
{
    return (value << amount) | (value >> (32 - amount));
}

/* Eleven values mixed in a loop; every hleEvery-th iteration (n % hleEvery == 0) adds 1 from an HLE call, every
 * sleepEvery-th one sleeps 100 us (a thread switch). */
static unsigned int mix_registers(unsigned int seed, int iterations, int hleEvery, int sleepEvery)
{
    unsigned int a = seed;
    unsigned int b = seed ^ 0x9E3779B9u;
    unsigned int c = seed + 0x7F4A7C15u;
    unsigned int d = seed * 3u;
    unsigned int e = ~seed;
    unsigned int f = seed >> 3;
    unsigned int g = seed << 5;
    unsigned int h = seed ^ 0xDEADBEEFu;
    unsigned int i = seed + 12345u;
    unsigned int j = seed * 0x01000193u;
    unsigned int k = seed ^ 0x5BD1E995u;
    SceUID self = sceKernelGetThreadId();
    for (int n = 0; n < iterations; n++)
    {
        a += b;
        b ^= rotate_left(c, 3);
        c += d;
        d ^= e << 1;
        e += f;
        f ^= g >> 2;
        g += h;
        h ^= i;
        i += rotate_left(j, 7);
        j ^= k;
        k += a;
        if (hleEvery > 0 && n % hleEvery == 0)
        {
            k += sceKernelGetThreadId() == self ? 1u : 0u;
        }

        if (sleepEvery > 0 && n % sleepEvery == sleepEvery - 1)
        {
            sceKernelDelayThread(100);
        }
    }

    return a ^ b ^ c ^ d ^ e ^ f ^ g ^ h ^ i ^ j ^ k;
}

/* Changes no flag and no register: called between an instruction that sets the flags and the ones that read them. */
__attribute__((naked, noinline, used)) static void jit_state_return(void)
{
    __asm__ volatile("bx lr");
}

typedef struct FlagValues
{
    unsigned int a, b, sum, mix, odd;
} FlagValues;

static void mix_flags_asm(FlagValues *values, int iterations)
{
    unsigned int a = values->a;
    unsigned int b = values->b;
    unsigned int sum = values->sum;
    unsigned int mix = values->mix;
    unsigned int odd = values->odd;
    __asm__ volatile(
        ".syntax unified\n"
        "1:\n"
        "cmp %[a], %[b]\n"
        "bl jit_state_return\n"
        "it hi\n"
        "addhi %[sum], %[sum], %[b]\n"
        "adc %[mix], %[mix], %[sum]\n"
        "subs %[a], %[a], %[mix]\n"
        "b 2f\n"
        "nop\n"
        "2:\n"
        "it mi\n"
        "eormi %[b], %[b], %[a]\n"
        "it vs\n"
        "addvs %[odd], %[odd], %[b]\n"
        "subs %[n], %[n], #1\n"
        "bne 1b\n"
        : [a] "+r"(a), [b] "+r"(b), [sum] "+r"(sum), [mix] "+r"(mix), [odd] "+r"(odd), [n] "+r"(iterations)
        :
        : "r12", "lr", "cc");
    values->a = a;
    values->b = b;
    values->sum = sum;
    values->mix = mix;
    values->odd = odd;
}

static void mix_flags_c(FlagValues *values, int iterations)
{
    for (int n = 0; n < iterations; n++)
    {
        unsigned int carry = values->a >= values->b ? 1u : 0u;
        if (values->a > values->b)
        {
            values->sum += values->b;
        }

        values->mix += values->sum + carry;
        unsigned int before = values->a;
        values->a = before - values->mix;
        if ((values->a >> 31) != 0)
        {
            values->b ^= values->a;
        }

        if ((((before ^ values->mix) & (before ^ values->a)) >> 31) != 0)
        {
            values->odd += values->b;
        }
    }
}

/* The asm loop in steps of growing length, an HLE call after each, against the C loop. */
static int check_flags(unsigned int seed)
{
    FlagValues fromAsm = { seed, seed ^ 0x9E3779B9u, seed * 3u, ~seed, seed << 7 };
    FlagValues fromC = fromAsm;
    for (int step = 1; step <= 400; step++)
    {
        mix_flags_asm(&fromAsm, step);
        mix_flags_c(&fromC, step);
        if (sceKernelGetThreadId() < 0 || fromAsm.a != fromC.a || fromAsm.b != fromC.b || fromAsm.sum != fromC.sum
            || fromAsm.mix != fromC.mix || fromAsm.odd != fromC.odd)
        {
            return step;
        }
    }

    return 0;
}

#define COPY_PAGE 4096
#define COPY_WORDS 8
#define MATRIX_VALUES 16

/* one float more than three matrices and an offset of one word: every matrix is aligned to 4 bytes and not to 8 */
static float g_matrixMemory[3 * MATRIX_VALUES + 2] __attribute__((aligned(16)));
static unsigned int g_copyMemory[2 * COPY_PAGE / 4] __attribute__((aligned(4096)));

/* out = left * right (columns of four floats), as games' math libraries write it. */
static void __attribute__((noinline)) multiply_matrix_vfp(float *out, const float *left, const float *right)
{
    __asm__ volatile(
        "vldmia %[left], {d16-d23}\n\t"
        "vldmia %[right], {d8-d15}\n\t"
        "vmul.f32 q0, q8, d8[0]\n\t"
        "vmul.f32 q1, q8, d10[0]\n\t"
        "vmul.f32 q2, q8, d12[0]\n\t"
        "vmul.f32 q3, q8, d14[0]\n\t"
        "vmla.f32 q0, q9, d8[1]\n\t"
        "vmla.f32 q1, q9, d10[1]\n\t"
        "vmla.f32 q2, q9, d12[1]\n\t"
        "vmla.f32 q3, q9, d14[1]\n\t"
        "vmla.f32 q0, q10, d9[0]\n\t"
        "vmla.f32 q1, q10, d11[0]\n\t"
        "vmla.f32 q2, q10, d13[0]\n\t"
        "vmla.f32 q3, q10, d15[0]\n\t"
        "vmla.f32 q0, q11, d9[1]\n\t"
        "vmla.f32 q1, q11, d11[1]\n\t"
        "vmla.f32 q2, q11, d13[1]\n\t"
        "vmla.f32 q3, q11, d15[1]\n\t"
        "vstmia %[out], {d0-d7}\n\t"
        :
        : [out] "r"(out), [left] "r"(left), [right] "r"(right)
        : "d0", "d1", "d2", "d3", "d4", "d5", "d6", "d7", "d8", "d9", "d10", "d11", "d12", "d13", "d14", "d15", "d16",
          "d17", "d18", "d19", "d20", "d21", "d22", "d23", "memory");
}

/* The first wrong value of 300 products (1-based), 0: none. */
static int check_matrix_products(void)
{
    float *left = g_matrixMemory + 1;
    float *right = left + MATRIX_VALUES;
    float *out = right + MATRIX_VALUES;
    for (int round = 0; round < 300; round++)
    {
        for (int i = 0; i < MATRIX_VALUES; i++)
        {
            left[i] = (float)((round * 7 + i * 5) % 41 - 20);
            right[i] = (float)((round * 3 + i * 11) % 37 - 18);
        }

        multiply_matrix_vfp(out, left, right);
        for (int i = 0; i < MATRIX_VALUES; i++)
        {
            const float *column = right + (i & ~3);
            float expected = 0;
            for (int k = 0; k < 4; k++)
            {
                expected += left[k * 4 + (i & 3)] * column[k];
            }

            if (out[i] != expected)
            {
                return round * MATRIX_VALUES + i + 1;
            }
        }
    }

    return 0;
}

static void __attribute__((noinline)) copy_32_bytes_vfp(unsigned int *to, const unsigned int *from)
{
    __asm__ volatile("vldmia %[from], {d0-d3}\n\t"
                     "vstmia %[to], {d0-d3}\n\t"
                     :
                     : [to] "r"(to), [from] "r"(from)
                     : "d0", "d1", "d2", "d3", "memory");
}

/* Copies of 32 bytes to every word offset from 32 bytes before a page boundary to the boundary: the checksum of both
 * pages after each one. */
static unsigned int copy_across_pages(void)
{
    unsigned int checksum = 0;
    unsigned int from[COPY_WORDS + 1];
    for (int round = 0; round < 40; round++)
    {
        for (int offset = 0; offset <= COPY_WORDS; offset++)
        {
            for (int i = 0; i < COPY_PAGE / 2; i++)
            {
                g_copyMemory[i] = 0xC0DE0000u + (unsigned int)i;
            }

            for (int i = 0; i <= COPY_WORDS; i++)
            {
                from[i] = (unsigned int)(round * 1000003 + offset * 8191 + i) * 0x01000193u;
            }

            copy_32_bytes_vfp(g_copyMemory + COPY_PAGE / 4 - COPY_WORDS + offset, from + (round & 1));
            for (int i = COPY_PAGE / 4 - 2 * COPY_WORDS; i < COPY_PAGE / 4 + 2 * COPY_WORDS; i++)
            {
                checksum = rotate_left(checksum, 5) ^ (g_copyMemory[i] + (unsigned int)i);
            }
        }
    }

    return checksum;
}

#define GROUP_WORDS 28

/* 16 words with VSTM, 8 with STM, then 4 with single stores and loads of what was just written between them. */
static void __attribute__((noinline)) store_group(unsigned int *to, const unsigned int *from)
{
    __asm__ volatile("vldmia %[from]!, {d0-d7}\n\t"
                     "ldmia %[from]!, {r2-r6, r8, r9, r12}\n\t"
                     "vstmia %[to]!, {d0-d7}\n\t"
                     "stmia %[to]!, {r2-r6, r8, r9, r12}\n\t"
                     "ldmia %[from], {r2-r5}\n\t"
                     "str r2, [%[to]]\n\t"
                     "ldr r6, [%[to], #-4]\n\t"
                     "str r3, [%[to], #4]\n\t"
                     "ldr r8, [%[to]]\n\t"
                     "str r4, [%[to], #8]\n\t"
                     "eor r5, r5, r6\n\t"
                     "eor r5, r5, r8\n\t"
                     "str r5, [%[to], #12]\n\t"
                     : [to] "+r"(to), [from] "+r"(from)
                     :
                     : "r2", "r3", "r4", "r5", "r6", "r8", "r9", "r12", "d0", "d1", "d2", "d3", "d4", "d5", "d6", "d7", "memory");
}

/* The same groups at every word offset across the boundary of the two pages; the first wrong word is in the detail. */
void test_jit_state_store_groups(const char *check)
{
    int wrongRound = -1;
    int wrongWord = -1;
    unsigned int from[GROUP_WORDS];
    for (int round = 0; round < 40 * (GROUP_WORDS + 1) && wrongRound < 0; round++)
    {
        int start = COPY_PAGE / 4 - GROUP_WORDS + round % (GROUP_WORDS + 1);
        for (int i = 0; i < COPY_PAGE / 2; i++)
        {
            g_copyMemory[i] = 0x5AFE0000u + (unsigned int)i;
        }

        for (int i = 0; i < GROUP_WORDS; i++)
        {
            from[i] = (unsigned int)(round * 8191 + i + 1) * 0x01000193u;
        }

        store_group(g_copyMemory + start, from);
        for (int i = 0; i < COPY_PAGE / 2 && wrongRound < 0; i++)
        {
            int word = i - start;
            unsigned int expected = 0x5AFE0000u + (unsigned int)i;
            if (word >= 0 && word < GROUP_WORDS)
            {
                expected = word < GROUP_WORDS - 1 ? from[word] : from[word] ^ from[23] ^ from[24];
            }

            if (g_copyMemory[i] != expected)
            {
                wrongRound = round;
                wrongWord = i;
            }
        }
    }

    result_check(AREA, check, wrongRound < 0, "round %d, word %d (-1: none wrong)", wrongRound, wrongWord);
}

#define WRITTEN_BLOCK (1024 * 1024)
#define WRITTEN_FUNCTIONS 64

/* Function i adds its value to r0 and goes on at function i + 1, the last one returns: ARM add and b, or add and bx lr. */
static int write_functions(SceUID block, unsigned int *code, unsigned int firstValue)
{
    int result = sceKernelOpenVMDomain();
    if (result < 0)
    {
        return result;
    }

    for (unsigned int i = 0; i < WRITTEN_FUNCTIONS; i++)
    {
        code[i * 4] = 0xE2800000u | (firstValue + i); /* add r0, r0, #value */
        code[i * 4 + 1] = i + 1 < WRITTEN_FUNCTIONS ? 0xEA000001u : 0xE12FFF1Eu; /* b to the next one : bx lr */
        code[i * 4 + 2] = 0xE12FFF1Eu;
        code[i * 4 + 3] = 0xE12FFF1Eu;
    }

    sceKernelCloseVMDomain();
    return sceKernelSyncVMDomain(block, code, WRITTEN_FUNCTIONS * 16);
}

static void check_written_code(void)
{
    SceUID block = sceKernelAllocMemBlockForVM("vstest_written", WRITTEN_BLOCK);
    void *base = NULL;
    unsigned int first = 0;
    unsigned int second = 0;
    int result = block < 0 ? block : sceKernelGetMemBlockBase(block, &base);
    if (result >= 0)
    {
        unsigned int (*run)(unsigned int) = (unsigned int (*)(unsigned int))base;
        result = write_functions(block, base, 1);
        if (result >= 0)
        {
            first = run(0);
            result = write_functions(block, base, 101);
            second = result >= 0 ? run(0) : 0;
        }
    }

    /* 1 + 2 + ... + 64, then 101 + 102 + ... + 164 */
    result_check(AREA, "jit_state_code_outside_modules", first == 2080 && second == 8480,
                 "0x%08X, sums %u and %u, expected 2080 and 8480", (unsigned int)result, first, second);
    if (block >= 0)
    {
        sceKernelFreeMemBlock(block);
    }
}

static void check_mix(const char *check, unsigned int result, unsigned int expected)
{
    result_check(AREA, check, result == expected, "0x%08X, expected 0x%08X", result, expected);
}

#define FIRST_CALLS 64

static inline unsigned int first_call_model(unsigned int index, unsigned int value)
{
    unsigned int next = value * 0x01000193u + index * 0x9E3779B9u;
    return (index & 1u) != 0 && (int)next < 0 ? ~next : rotate_left(next, (int)(index & 15u) + 1);
}

#define FIRST_CALL(n) __attribute__((noinline)) static unsigned int first_call_##n(unsigned int value) { return first_call_model(0##n, value); }
#define FIRST_CALL_NAME(n) first_call_##n,
#define EIGHT_TIMES(what, tens) what(tens##0) what(tens##1) what(tens##2) what(tens##3) what(tens##4) what(tens##5) what(tens##6) what(tens##7)
#define EVERY_FIRST_CALL(what) EIGHT_TIMES(what, 0) EIGHT_TIMES(what, 1) EIGHT_TIMES(what, 2) EIGHT_TIMES(what, 3) \
    EIGHT_TIMES(what, 4) EIGHT_TIMES(what, 5) EIGHT_TIMES(what, 6) EIGHT_TIMES(what, 7)

/* the numbers are octal: 00 to 77 are the functions 0 to 63 */
EVERY_FIRST_CALL(FIRST_CALL)
static unsigned int (*const volatile g_firstCalls[FIRST_CALLS])(unsigned int) = { EVERY_FIRST_CALL(FIRST_CALL_NAME) };

/* Functions that run for the first time one after the other, each only three times. */
static void check_first_calls(void)
{
    unsigned int value = 0x2545F491u;
    unsigned int expected = value;
    for (unsigned int call = 0; call < 3 * FIRST_CALLS; call++)
    {
        unsigned int step = call % FIRST_CALLS;
        unsigned int index = call / FIRST_CALLS == 1 ? FIRST_CALLS - 1 - step : step;
        value = g_firstCalls[index](value);
        expected = first_call_model(index, expected);
    }

    check_mix("jit_state_first_calls", value, expected);
}

static volatile unsigned int g_jitStateResults[2];
static volatile int g_jitStateFlagResults[2];

static int jit_state_thread(SceSize argumentSize, void *argument)
{
    int index = *(int *)argument;
    unsigned int seed = index == 0 ? 0x13579BDFu : 0x2468ACE0u;
    g_jitStateResults[index] = mix_registers(seed, 40000, 3, 1000);
    g_jitStateFlagResults[index] = check_flags(seed);
    return 0;
}

void test_jit_state_run(void)
{
    /* the checksums come from the same C code compiled for the PC (uint32 arithmetic) */
    check_mix("jit_state_many_live_registers", mix_registers(0x12345678u, 200000, 0, 0), 0x4EBF09CDu);
    check_mix("jit_state_live_across_hle_calls", mix_registers(0x0BADF00Du, 200000, 5, 0), 0x6D1913C7u);

    SceUID threads[2];
    for (int index = 0; index < 2; index++)
    {
        g_jitStateResults[index] = 0;
        g_jitStateFlagResults[index] = -1;
        threads[index] = sceKernelCreateThread(index == 0 ? "vstest_jitstate0" : "vstest_jitstate1", jit_state_thread,
                                               JIT_STATE_PRIORITY, JIT_STATE_STACK, 0, 0, NULL);
        if (threads[index] >= 0)
        {
            sceKernelStartThread(threads[index], sizeof(index), &index);
        }
    }

    for (int index = 0; index < 2; index++)
    {
        if (threads[index] >= 0)
        {
            SceUInt timeout = 20000000;
            sceKernelWaitThreadEnd(threads[index], NULL, &timeout);
            sceKernelDeleteThread(threads[index]);
        }
    }

    check_mix("jit_state_thread_switches_first", g_jitStateResults[0], 0x98750FBDu);
    check_mix("jit_state_thread_switches_second", g_jitStateResults[1], 0xED5CB8CBu);

    int wrongStep = check_flags(0x12345678u);
    result_check(AREA, "jit_state_flags_across_branches", wrongStep == 0, "first wrong step %d (0: none)", wrongStep);
    result_check(AREA, "jit_state_flags_across_thread_switches", g_jitStateFlagResults[0] == 0 && g_jitStateFlagResults[1] == 0,
                 "first wrong step %d and %d (0: none)", g_jitStateFlagResults[0], g_jitStateFlagResults[1]);

    int wrongValue = check_matrix_products();
    result_check(AREA, "jit_state_vfp_matrix_word_aligned", wrongValue == 0, "first wrong value %d (0: none)", wrongValue);
    check_mix("jit_state_vfp_copy_across_pages", copy_across_pages(), 0x953029D8u);
    test_jit_state_store_groups("jit_state_store_groups");
    check_written_code();
    check_first_calls();
}
