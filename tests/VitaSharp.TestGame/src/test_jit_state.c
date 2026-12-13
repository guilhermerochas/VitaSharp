/*
 * Guest registers kept by the CPU backends across blocks (part of the threads area). The ARM64 backend can keep R0-R14
 * in host registers between linked blocks (VITASHARP_JIT_SRA=1) and writes them to the thread's state only when the
 * code leaves for the emulator: an HLE call, a return to the dispatcher, a thread switch. A hot loop with eleven live
 * values (every one a register in the compiled code), the same loop with an HLE call every few iterations (the values
 * live across the SVC in callee-saved registers), and two threads running it at once with sleeps in between (thread
 * switches in the middle) must all end with the checksum computed on a PC from the same C code. On the PC the
 * emulator runs this with the x64 backend: the TestGame checks the results; the ARM64 code itself is checked by the
 * qemu-arm64 run of the unit tests and on the phone.
 * The condition flags too (VITASHARP_JIT_NFLAGS=1 keeps them in the host's flags between blocks): a loop sets them with
 * cmp and subs, calls a function or jumps, and only then reads them (hi, mi, vs, the carry of adc). It must give the
 * values of the same arithmetic written in C, with an HLE call every few iterations and with a thread that sleeps next
 * to it.
 */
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

static void check_mix(const char *check, unsigned int result, unsigned int expected)
{
    result_check(AREA, check, result == expected, "0x%08X, expected 0x%08X", result, expected);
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
}
