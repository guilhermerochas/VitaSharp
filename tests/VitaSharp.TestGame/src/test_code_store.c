/*
 * Functions whose translation may come from an earlier run (part of the threads area). With VITASHARP_JIT_CODE_STORE=1
 * on an ARM64 host the second run with the same data folder installs the code the first one translated; results.txt
 * must be the same in both. Each function is called often enough to be translated and leaves its block in one of the
 * ways whose host addresses differ between runs: calls and returns, both sides of conditional branches, the exclusive
 * monitor, saturating NEON (an interpreter call). The last one is code in VM memory, at the same address in both runs,
 * with an instruction that is different in each: an earlier run's translation of it is wrong now.
 * On an x64 host nothing is installed and this only checks the results.
 */
#include <arm_neon.h>
#include <string.h>

#include <psp2/kernel/processmgr.h>
#include <psp2/kernel/sysmem.h>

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

void test_code_store_run(void)
{
    check_calls();
    check_branches();
    check_exclusive();
    check_saturating();
    check_other_code();
}
