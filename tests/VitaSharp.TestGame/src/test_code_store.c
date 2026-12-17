/*
 * Functions whose translation may come from an earlier run (part of the threads area). With VITASHARP_JIT_CODE_STORE=1
 * on an ARM64 host the second run with the same data folder installs the code the first one translated; results.txt
 * must be the same in both. Each function is called often enough to be translated and leaves its block in one of the
 * ways whose host addresses differ between runs: calls and returns, both sides of conditional branches, the exclusive
 * monitor, saturating NEON (an interpreter call). The last one is code in VM memory, at the same address in both runs,
 * with an instruction that is different in each: an earlier run's translation of it is wrong now. The emulator names the
 * code of such memory by the hash it had when it first ran, so a difference that is there from the start only finds no
 * stored code. check_rewritten changes the code after that, as code patched after loading does: there the stored block has
 * to be compared with the memory, the block itself and the one it goes on into.
 * On an x64 host nothing is installed and this only checks the results.
 */
#include <arm_neon.h>
#include <string.h>

#include <psp2/io/fcntl.h>
#include <psp2/kernel/processmgr.h>
#include <psp2/kernel/sysmem.h>
#include <psp2/kernel/threadmgr.h>

#include "app.h"

#define AREA "threads"
#define STORE_CALLS 6000
#define STORE_VM_SIZE (1024 * 1024)
#define ARM_BX_LR 0xE12FFF1Eu

typedef unsigned int (*StoreFunction)(unsigned int);

__attribute__((noinline)) static unsigned int store_leaf(unsigned int value)
{
    return value * 0x01000193u + 7u;
}

__attribute__((noinline)) static unsigned int store_calls(unsigned int value)
{
    return store_leaf(value) ^ store_leaf(value >> 3);
}

__attribute__((noinline)) static unsigned int store_branches(unsigned int value)
{
    if ((value & 1u) != 0)
    {
        return value + 0x8123u;
    }

    if ((value & 6u) == 4u)
    {
        return value ^ 0x00FF00FFu;
    }

    return value - 3u;
}

/* The same in plain arithmetic, inlined into the loop: what the calls must add up to. */
static inline unsigned int store_leaf_model(unsigned int value)
{
    return value * 0x01000193u + 7u;
}

static void check_calls(void)
{
    unsigned int sum = 0;
    unsigned int expected = 0;
    for (unsigned int i = 0; i < STORE_CALLS; i++)
    {
        sum += store_calls(i);
        expected += store_leaf_model(i) ^ store_leaf_model(i >> 3);
    }

    result_check(AREA, "code_store_calls", sum == expected, "0x%08X, expected 0x%08X", sum, expected);
}

static void check_branches(void)
{
    unsigned int sum = 0;
    unsigned int expected = 0;
    for (unsigned int i = 0; i < STORE_CALLS; i++)
    {
        sum += store_branches(i);
    }

    for (unsigned int i = 0; i < STORE_CALLS; i += 8)
    {
        expected += (i + 1u + 0x8123u) + (i + 3u + 0x8123u) + (i + 5u + 0x8123u) + (i + 7u + 0x8123u);
        expected += (i - 3u) + (i + 2u - 3u) + ((i + 4u) ^ 0x00FF00FFu) + (i + 6u - 3u);
    }

    result_check(AREA, "code_store_branches", sum == expected, "0x%08X, expected 0x%08X", sum, expected);
}

static void check_exclusive(void)
{
    static volatile int counter;
    counter = 0;
    for (int i = 0; i < STORE_CALLS; i++)
    {
        __sync_fetch_and_add(&counter, 3);
    }

    result_check(AREA, "code_store_exclusive", counter == 3 * STORE_CALLS, "%d, expected %d", counter, 3 * STORE_CALLS);
}

static void check_saturating(void)
{
    int32x4_t value = vdupq_n_s32(1);
    int right = 0;
    for (int i = 0; i < STORE_CALLS; i++)
    {
        int32x4_t shifted = vqshlq_s32(value, vdupq_n_s32(i % 40));
        int lane = vgetq_lane_s32(shifted, 2);
        int expected = i % 40 >= 31 ? 0x7FFFFFFF : 1 << (i % 40);
        right += lane == expected ? 1 : 0;
    }

    result_check(AREA, "code_store_saturating", right == STORE_CALLS, "%d right, expected %d", right, STORE_CALLS);
}

static void check_other_code(void)
{
    void *base = NULL;
    SceUID block = sceKernelAllocMemBlockForVM("vstest_store", STORE_VM_SIZE);
    if (block < 0 || sceKernelGetMemBlockBase(block, &base) < 0 || base == NULL)
    {
        result_check(AREA, "code_store_other_code", false, "0x%08X, expected a block", (unsigned int)block);
        return;
    }

    /* another constant in each run: the value itself is not reported, so the two results.txt stay equal */
    unsigned int constant = (unsigned int)(sceKernelGetProcessTimeWide() >> 4) & 0xFFu;
    volatile unsigned int *code = (volatile unsigned int *)base;
    sceKernelOpenVMDomain();
    code[0] = 0xE2800000u | constant; /* add r0, r0, #constant */
    code[1] = ARM_BX_LR;
    sceKernelSyncVMDomain(block, base, 8);
    sceKernelCloseVMDomain();
    StoreFunction function = (StoreFunction)(uintptr_t)base;
    int right = 0;
    for (unsigned int i = 0; i < STORE_CALLS; i++)
    {
        right += function(i) == i + constant ? 1 : 0;
    }

    result_check(AREA, "code_store_other_code", right == STORE_CALLS, "%d right, expected %d", right, STORE_CALLS);
    sceKernelFreeMemBlock(block);
}

static void check_rewritten(void)
{
    void *base = NULL;
    SceUID block = sceKernelAllocMemBlockForVM("vstest_store2", STORE_VM_SIZE);
    if (block < 0 || sceKernelGetMemBlockBase(block, &base) < 0 || base == NULL)
    {
        result_check(AREA, "code_store_rewritten", false, "0x%08X, expected a block", (unsigned int)block);
        return;
    }

    /* the same bytes in every run when the code first runs */
    volatile unsigned int *code = (volatile unsigned int *)base;
    sceKernelOpenVMDomain();
    memset(base, 0, STORE_VM_SIZE);
    code[0] = 0xE2800001u; /* add r0, r0, #1 */
    code[1] = ARM_BX_LR;
    sceKernelSyncVMDomain(block, base, STORE_VM_SIZE);
    sceKernelCloseVMDomain();
    StoreFunction first = (StoreFunction)(uintptr_t)base;
    int right = 0;
    for (unsigned int i = 0; i < STORE_CALLS; i++)
    {
        right += first(i) == i + 1u ? 1 : 0;
    }

    sceKernelDelayThread(500 * 1000); /* the emulator hashes the memory meanwhile */

    /* then a function that is the same in every run and goes on into one that is not */
    unsigned int constant = (unsigned int)(sceKernelGetProcessTimeWide() >> 4) & 0xFFu;
    sceKernelOpenVMDomain();
    code[16] = 0xE2800003u;            /* add r0, r0, #3 */
    code[17] = 0xEA00000Du;            /* b code[32] */
    code[32] = 0xE3A01000u | constant; /* mov r1, #constant */
    code[33] = 0xE0800001u;            /* add r0, r0, r1 */
    code[34] = ARM_BX_LR;
    sceKernelSyncVMDomain(block, (void *)&code[16], 19 * 4);
    sceKernelCloseVMDomain();
    StoreFunction second = (StoreFunction)(uintptr_t)&code[16];
    for (unsigned int i = 0; i < STORE_CALLS; i++)
    {
        right += second(i) == i + 3u + constant ? 1 : 0;
    }

    result_check(AREA, "code_store_rewritten", right == 2 * STORE_CALLS, "%d right, expected %d", right, 2 * STORE_CALLS);
    sceKernelFreeMemBlock(block);
}

/*
 * A way the earlier run did not take. The emulator's list of what ran has one side of a branch; with
 * VITASHARP_PRECOMPILE_LISTED_ONLY=1 (and the phone's policy) the next run does not translate the other side ahead, and
 * must still run it right the first time and every time after. A file says whether this data folder had a run before:
 * the results are the same in both.
 */
#define SIDE_FILE "ux0:data/VSTEST/other_side"
#define SIDE_CALLS 300

__attribute__((noinline)) static unsigned int store_side(unsigned int value, int other)
{
    if (other != 0)
    {
        return store_leaf(value ^ 0x5A5A5A5Au) + 11u;
    }

    return store_leaf(value) - 5u;
}

__attribute__((noinline)) static unsigned int store_same_side(unsigned int value, int other)
{
    if (other != 0)
    {
        return store_leaf(value + 21u) ^ 0x33u;
    }

    return store_leaf(value) ^ 0x77u;
}

static void check_other_side(void)
{
    SceUID file = sceIoOpen(SIDE_FILE, SCE_O_RDONLY, 0);
    volatile int other = file >= 0 ? 1 : 0;
    volatile int same = 0;
    if (file < 0)
    {
        file = sceIoOpen(SIDE_FILE, SCE_O_WRONLY | SCE_O_CREAT, 0777);
    }

    if (file >= 0)
    {
        sceIoClose(file);
    }

    int right = 0;
    int rightSame = 0;
    for (unsigned int i = 0; i < SIDE_CALLS; i++)
    {
        unsigned int expected = other != 0 ? store_leaf_model(i ^ 0x5A5A5A5Au) + 11u : store_leaf_model(i) - 5u;
        right += store_side(i, other) == expected ? 1 : 0;
        rightSame += store_same_side(i, same) == (store_leaf_model(i) ^ 0x77u) ? 1 : 0;
    }

    result_check(AREA, "code_store_other_side", right == SIDE_CALLS, "%d right, expected %d", right, SIDE_CALLS);
    result_check(AREA, "code_store_same_side", rightSame == SIDE_CALLS, "%d right, expected %d", rightSame, SIDE_CALLS);
}

void test_code_store_run(void)
{
    check_other_side();
    check_calls();
    check_branches();
    check_exclusive();
    check_saturating();
    check_rewritten(); /* before the next one, whose memory can be the same: what it first ran must not differ */
    check_other_code();
}
