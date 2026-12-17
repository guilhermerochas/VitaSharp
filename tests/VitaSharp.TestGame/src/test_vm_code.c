/*
 * Code the program writes itself (part of the threads area), as a runtime with a JIT does: functions written into the
 * executable memory of sceKernelAllocMemBlockForVM, run many times (so the emulator translates them), rewritten at the
 * same address with another result, synchronised and run again. After sceKernelSyncVMDomain returned, every call must
 * give the new result: ARM and Thumb functions, a block that branches to, or falls through into, a rewritten one that
 * was synchronised alone, a long function with memory accesses of which one instruction changes, and calls from another
 * thread. A neighbour function in the same page, never rewritten and called all the time by a third thread, must not
 * change.
 *
 * What the system guarantees, and so what is checked: between sceKernelOpenVMDomain and sceKernelCloseVMDomain the
 * thread that opened the domain may write the block (the access rights are in the thread's own state, so the thread that
 * writes is the one that opens); after sceKernelSyncVMDomain the range has the new instructions; and a thread that goes
 * through the kernel after that (here: it waited on a semaphore) fetches them.
 * What it does not guarantee, and so is never done here: what a call gives between the write and the synchronisation, or
 * in a thread that is inside the function while it is rewritten; that a thread sees the new code without going through
 * the kernel; and that writing with the domain closed works.
 */
#include <psp2/kernel/sysmem.h>
#include <psp2/kernel/threadmgr.h>
#include <string.h>

#include "app.h"

#define AREA "threads"
#define VM_BLOCK_SIZE (1024 * 1024)
#define VM_PRIORITY 0x10000100
#define VM_STACK (16 * 1024)
#define VM_WAIT_US 10000000

#define SHORT_ROUNDS 150
#define LONG_ROUNDS 100

/* Offsets in the block. The neighbour is in the page of the function the other thread runs, not in its cache line. */
#define ARM_AT 0x0000u
#define THUMB_AT 0x0100u
#define ARM_BRANCH_AT 0x1000u
#define THUMB_BRANCH_AT 0x1100u
#define FALL_THROUGH_AT 0x1200u
#define ARM_TARGET_AT 0x3000u
#define THUMB_TARGET_AT 0x3100u
#define LONG_AT 0x4000u
#define THREAD_AT 0x6000u
#define NEIGHBOUR_AT 0x6080u

#define NEIGHBOUR_VALUE 0x5A5Au
#define LONG_VALUES 256
#define LONG_CHANGED (LONG_VALUES / 2)

#define ARM_BX_LR 0xE12FFF1Eu
#define THUMB_BX_LR 0x4770u

typedef unsigned int (*VmFunction)(unsigned int argument);

/* The first wrong result of a check, or the last right one. */
typedef struct VmOutcome
{
    bool right;
    int round;
    unsigned int result;
    unsigned int expected;
} VmOutcome;

static SceUID g_vmBlock;
static unsigned char *g_vmCode;
static int g_vmCallError;

static SceUID g_vmRun;
static SceUID g_vmDone;
static volatile int g_vmStop;
static volatile unsigned int g_vmExpected;
static volatile unsigned int g_vmResult;
static volatile int g_vmCalls;
static volatile unsigned int g_vmNeighbourResult;
static volatile int g_vmNeighbourPasses;

static void vm_note(int result)
{
    if (result < 0 && g_vmCallError == 0)
    {
        g_vmCallError = result;
    }
}

/* Writes instructions (halfwords: both instruction sets) and synchronises only what was written. */
static void vm_write(unsigned int offset, const void *code, int halfwords)
{
    const unsigned char *from = (const unsigned char *)code;
    volatile unsigned short *to = (volatile unsigned short *)(g_vmCode + offset);
    vm_note(sceKernelOpenVMDomain());
    for (int i = 0; i < halfwords; i++)
    {
        unsigned short halfword;
        memcpy(&halfword, from + 2 * i, sizeof(halfword));
        to[i] = halfword;
    }

    vm_note(sceKernelSyncVMDomain(g_vmBlock, g_vmCode + offset, (SceSize)halfwords * 2));
    vm_note(sceKernelCloseVMDomain());
}

static void vm_write_arm(unsigned int offset, const unsigned int *code, int words)
{
    vm_write(offset, code, words * 2);
}

static VmFunction vm_function(unsigned int offset, bool thumb)
{
    return (VmFunction)(uintptr_t)(g_vmCode + offset + (thumb ? 1 : 0));
}

/* movw register, #value */
static unsigned int arm_movw(unsigned int target, unsigned int value)
{
    return 0xE3000000u | ((value >> 12) & 0xFu) << 16 | target << 12 | (value & 0xFFFu);
}

static unsigned int arm_branch(unsigned int from, unsigned int to)
{
    return 0xEA000000u | (((to - (from + 8)) >> 2) & 0x00FFFFFFu);
}

static void thumb_movw(unsigned short *code, unsigned int target, unsigned int value)
{
    code[0] = (unsigned short)(0xF240u | ((value >> 11) & 1u) << 10 | ((value >> 12) & 0xFu));
    code[1] = (unsigned short)(((value >> 8) & 7u) << 12 | target << 8 | (value & 0xFFu));
}

/* b.w */
static void thumb_branch(unsigned short *code, unsigned int from, unsigned int to)
{
    unsigned int distance = to - (from + 4);
    unsigned int sign = (distance >> 24) & 1u;
    unsigned int j1 = ((distance >> 23) & 1u) ^ sign ^ 1u;
    unsigned int j2 = ((distance >> 22) & 1u) ^ sign ^ 1u;
    code[0] = (unsigned short)(0xF000u | sign << 10 | ((distance >> 12) & 0x3FFu));
    code[1] = (unsigned short)(0x9000u | j1 << 13 | j2 << 11 | ((distance >> 1) & 0x7FFu));
}

/* A 16-bit value that differs from the one of the round before. */
static unsigned int value_of_round(int round)
{
    return ((unsigned int)round * 7919u + 1u) & 0xFFFFu;
}

/* A function becomes hot in the emulator after some thousand instructions: the number of calls moves around that, so the
 * rewrite comes before, while and after its translation is made. */
static int calls_of_round(int round)
{
    return 300 + (round % 12) * 100;
}

/* Calls the function until a result is wrong; the last result. */
static unsigned int call_many(VmFunction function, unsigned int argument, int calls, unsigned int expected)
{
    unsigned int result = ~expected;
    for (int i = 0; i < calls; i++)
    {
        result = function(argument);
        if (result != expected)
        {
            break;
        }
    }

    return result;
}

static bool vm_outcome(VmOutcome *outcome, int round, unsigned int result, unsigned int expected)
{
    outcome->right = result == expected;
    outcome->round = round;
    outcome->result = result;
    outcome->expected = expected;
    return outcome->right;
}

static void vm_report(const char *check, const VmOutcome *outcome)
{
    result_check(AREA, check, outcome->right, "round %d: 0x%08X, expected 0x%08X", outcome->round, outcome->result,
                 outcome->expected);
}

static void check_arm_rewrite(void)
{
    VmOutcome outcome = { false, -1, 0, 0 };
    for (int round = 0; round < SHORT_ROUNDS; round++)
    {
        unsigned int value = value_of_round(round);
        const unsigned int code[] = { arm_movw(0, value), ARM_BX_LR };
        vm_write_arm(ARM_AT, code, ARRAY_COUNT(code));
        if (!vm_outcome(&outcome, round, call_many(vm_function(ARM_AT, false), 0, calls_of_round(round), value), value))
        {
            break;
        }
    }

    vm_report("vm_code_arm_rewrite", &outcome);
}

static void check_thumb_rewrite(void)
{
    VmOutcome outcome = { false, -1, 0, 0 };
    for (int round = 0; round < SHORT_ROUNDS; round++)
    {
        unsigned int value = value_of_round(round);
        unsigned short code[3];
        thumb_movw(code, 0, value);
        code[2] = THUMB_BX_LR;
        vm_write(THUMB_AT, code, ARRAY_COUNT(code));
        if (!vm_outcome(&outcome, round, call_many(vm_function(THUMB_AT, true), 0, calls_of_round(round), value), value))
        {
            break;
        }
    }

    vm_report("vm_code_thumb_rewrite", &outcome);
}

/* argument + 1 in the first block, which is written once; + value in the block it branches to, which changes. */
static void check_arm_branch_target(void)
{
    const unsigned int first[] = {
        0xE2800001u, /* add r0, r0, #1 */
        arm_branch(ARM_BRANCH_AT + 4, ARM_TARGET_AT),
    };
    vm_write_arm(ARM_BRANCH_AT, first, ARRAY_COUNT(first));
    VmOutcome outcome = { false, -1, 0, 0 };
    for (int round = 0; round < SHORT_ROUNDS; round++)
    {
        unsigned int value = value_of_round(round);
        const unsigned int code[] = { arm_movw(1, value), 0xE0800001u /* add r0, r0, r1 */, ARM_BX_LR };
        vm_write_arm(ARM_TARGET_AT, code, ARRAY_COUNT(code));
        unsigned int expected = (unsigned int)round + 1u + value;
        unsigned int result = call_many(vm_function(ARM_BRANCH_AT, false), (unsigned int)round, calls_of_round(round), expected);
        if (!vm_outcome(&outcome, round, result, expected))
        {
            break;
        }
    }

    vm_report("vm_code_arm_branch_target", &outcome);
}

static void check_thumb_branch_target(void)
{
    unsigned short first[3];
    first[0] = 0x3001; /* adds r0, #1 */
    thumb_branch(first + 1, THUMB_BRANCH_AT + 2, THUMB_TARGET_AT);
    vm_write(THUMB_BRANCH_AT, first, ARRAY_COUNT(first));
    VmOutcome outcome = { false, -1, 0, 0 };
    for (int round = 0; round < SHORT_ROUNDS; round++)
    {
        unsigned int value = value_of_round(round);
        unsigned short code[4];
        thumb_movw(code, 1, value);
        code[2] = 0x1840; /* adds r0, r0, r1 */
        code[3] = THUMB_BX_LR;
        vm_write(THUMB_TARGET_AT, code, ARRAY_COUNT(code));
        unsigned int expected = (unsigned int)round + 1u + value;
        unsigned int result = call_many(vm_function(THUMB_BRANCH_AT, true), (unsigned int)round, calls_of_round(round), expected);
        if (!vm_outcome(&outcome, round, result, expected))
        {
            break;
        }
    }

    vm_report("vm_code_thumb_branch_target", &outcome);
}

/* The conditional branch is never taken: a translation may take the code behind it, which changes, as one piece with the
 * code before it, which does not. */
static void check_fall_through(void)
{
    const unsigned int code[] = {
        0xE3500000u, /* cmp r0, #0 */
        0x0A000002u, /* beq the last instruction */
        arm_movw(1, 0),
        0xE0800001u, /* add r0, r0, r1 */
        ARM_BX_LR,
        ARM_BX_LR,
    };
    vm_write_arm(FALL_THROUGH_AT, code, ARRAY_COUNT(code));
    VmOutcome outcome = { false, -1, 0, 0 };
    for (int round = 0; round < SHORT_ROUNDS; round++)
    {
        unsigned int value = value_of_round(round);
        const unsigned int changed = arm_movw(1, value);
        vm_write_arm(FALL_THROUGH_AT + 8, &changed, 1);
        unsigned int argument = (unsigned int)round + 1u;
        unsigned int expected = argument + value;
        unsigned int result = call_many(vm_function(FALL_THROUGH_AT, false), argument, calls_of_round(round), expected);
        if (!vm_outcome(&outcome, round, result, expected))
        {
            break;
        }
    }

    vm_report("vm_code_fall_through", &outcome);
}

static unsigned int g_vmValues[LONG_VALUES];
static unsigned int g_vmModel[LONG_VALUES];
static unsigned int g_vmLongCode[3 * LONG_VALUES + 4];

/* What the long function does, in C. */
static unsigned int long_function_model(unsigned int value)
{
    unsigned int sum = 0;
    for (int i = 0; i < LONG_VALUES; i++)
    {
        if (i == LONG_CHANGED)
        {
            sum += value;
        }

        sum += g_vmModel[i];
        g_vmModel[i] = sum;
    }

    return sum;
}

/* A load, an addition and a store per value without a loop (several translated blocks); one addition in the middle has
 * the constant that changes, and only that instruction is written and synchronised again. */
static void check_long_function(void)
{
    int words = 0;
    unsigned int changedAt = 0;
    g_vmLongCode[words++] = 0xE3A01000u; /* mov r1, #0 */
    for (int i = 0; i < LONG_VALUES; i++)
    {
        if (i == LONG_CHANGED)
        {
            changedAt = LONG_AT + (unsigned int)words * 4u;
            g_vmLongCode[words++] = 0xE2811000u; /* add r1, r1, #0 */
        }

        g_vmLongCode[words++] = 0xE5902000u | (unsigned int)i * 4u; /* ldr r2, [r0, #4 * i] */
        g_vmLongCode[words++] = 0xE0811002u;                        /* add r1, r1, r2 */
        g_vmLongCode[words++] = 0xE5801000u | (unsigned int)i * 4u; /* str r1, [r0, #4 * i] */
        g_vmValues[i] = (unsigned int)i * 0x01000193u;
        g_vmModel[i] = g_vmValues[i];
    }

    g_vmLongCode[words++] = 0xE1A00001u; /* mov r0, r1 */
    g_vmLongCode[words++] = ARM_BX_LR;
    vm_write_arm(LONG_AT, g_vmLongCode, words);

    VmFunction function = vm_function(LONG_AT, false);
    VmOutcome outcome = { false, -1, 0, 0 };
    bool right = true;
    for (int round = 0; round < LONG_ROUNDS && right; round++)
    {
        unsigned int value = ((unsigned int)round * 37u + 1u) & 0xFFu;
        const unsigned int changed = 0xE2811000u | value; /* add r1, r1, #value */
        vm_write_arm(changedAt, &changed, 1);
        int calls = 4 + round % 24;
        for (int call = 0; call < calls && right; call++)
        {
            unsigned int expected = long_function_model(value);
            unsigned int result = function((unsigned int)(uintptr_t)g_vmValues);
            right = vm_outcome(&outcome, round, result, expected);
        }

        for (int i = 0; i < LONG_VALUES && right; i++)
        {
            right = vm_outcome(&outcome, round, g_vmValues[i], g_vmModel[i]);
        }
    }

    vm_report("vm_code_long_function", &outcome);
}

static int vm_runner_thread(SceSize argumentSize, void *argument)
{
    while (sceKernelWaitSema(g_vmRun, 1, NULL) >= 0 && g_vmStop == 0)
    {
        g_vmResult = call_many(vm_function(THREAD_AT, false), 0, g_vmCalls, g_vmExpected);
        sceKernelSignalSema(g_vmDone, 1);
    }

    return 0;
}

static int vm_neighbour_thread(SceSize argumentSize, void *argument)
{
    do
    {
        unsigned int result = call_many(vm_function(NEIGHBOUR_AT, false), 0, 200, NEIGHBOUR_VALUE);
        if (g_vmNeighbourResult == NEIGHBOUR_VALUE)
        {
            g_vmNeighbourResult = result; /* the first wrong one stays */
        }

        g_vmNeighbourPasses++;
        sceKernelDelayThread(100);
    }
    while (g_vmStop == 0);
    return 0;
}

static SceUID vm_start_thread(const char *name, SceKernelThreadEntry entry)
{
    SceUID thread = sceKernelCreateThread(name, entry, VM_PRIORITY, VM_STACK, 0, 0, NULL);
    if (thread >= 0)
    {
        sceKernelStartThread(thread, 0, NULL);
    }

    return thread;
}

/* Whether the thread ended (or never existed). */
static bool vm_end_thread(SceUID thread)
{
    if (thread < 0)
    {
        return true;
    }

    SceUInt timeout = VM_WAIT_US;
    if (sceKernelWaitThreadEnd(thread, NULL, &timeout) < 0)
    {
        return false;
    }

    sceKernelDeleteThread(thread);
    return true;
}

/* This thread rewrites, another one runs the function, a third one its neighbour. Whether both threads ended. */
static bool check_other_thread(void)
{
    const unsigned int neighbour[] = { arm_movw(0, NEIGHBOUR_VALUE), ARM_BX_LR };
    vm_write_arm(NEIGHBOUR_AT, neighbour, ARRAY_COUNT(neighbour));
    g_vmStop = 0;
    g_vmNeighbourResult = NEIGHBOUR_VALUE;
    g_vmNeighbourPasses = 0;
    g_vmRun = sceKernelCreateSema("vstest_vmrun", 0, 0, 1, NULL);
    g_vmDone = sceKernelCreateSema("vstest_vmdone", 0, 0, 1, NULL);
    SceUID runner = vm_start_thread("vstest_vmrunner", vm_runner_thread);
    SceUID other = vm_start_thread("vstest_vmneighbour", vm_neighbour_thread);

    VmOutcome outcome = { false, -1, 0, 0 };
    for (int round = 0; round < SHORT_ROUNDS; round++)
    {
        unsigned int value = value_of_round(round);
        const unsigned int code[] = { arm_movw(0, value), ARM_BX_LR };
        vm_write_arm(THREAD_AT, code, ARRAY_COUNT(code));
        g_vmExpected = value;
        g_vmResult = ~value;
        g_vmCalls = calls_of_round(round);
        sceKernelSignalSema(g_vmRun, 1);
        SceUInt timeout = VM_WAIT_US;
        int waited = sceKernelWaitSema(g_vmDone, 1, &timeout);
        if (!vm_outcome(&outcome, round, waited < 0 ? (unsigned int)waited : g_vmResult, value))
        {
            break;
        }
    }

    g_vmStop = 1;
    sceKernelSignalSema(g_vmRun, 1);
    bool runnerEnded = vm_end_thread(runner);
    bool otherEnded = vm_end_thread(other);
    sceKernelDeleteSema(g_vmRun);
    sceKernelDeleteSema(g_vmDone);

    vm_report("vm_code_other_thread", &outcome);
    result_check(AREA, "vm_code_neighbour_unchanged", g_vmNeighbourPasses > 0 && g_vmNeighbourResult == NEIGHBOUR_VALUE,
                 "%s: 0x%08X, expected 0x%08X", g_vmNeighbourPasses > 0 ? "called" : "never called", g_vmNeighbourResult,
                 NEIGHBOUR_VALUE);
    return runnerEnded && otherEnded;
}

void test_vm_code_run(void)
{
    g_vmCallError = 0;
    void *base = NULL;
    g_vmBlock = sceKernelAllocMemBlockForVM("vstest_vmcode", VM_BLOCK_SIZE);
    int baseResult = g_vmBlock < 0 ? g_vmBlock : sceKernelGetMemBlockBase(g_vmBlock, &base);
    bool allocated = baseResult >= 0 && base != NULL;
    result_check(AREA, "vm_code_alloc", allocated, "0x%08X, expected 0x00000000", (unsigned int)baseResult);
    if (!allocated)
    {
        return;
    }

    g_vmCode = (unsigned char *)base;
    check_arm_rewrite();
    check_thumb_rewrite();
    check_arm_branch_target();
    check_thumb_branch_target();
    check_fall_through();
    check_long_function();
    bool ended = check_other_thread();
    result_check(AREA, "vm_code_domain_calls", g_vmCallError == 0, "first error 0x%08X, expected 0x00000000",
                 (unsigned int)g_vmCallError);
    if (ended)
    {
        sceKernelFreeMemBlock(g_vmBlock); /* otherwise a thread may still run code of the block */
    }
}
