/*
 * testkmod.skprx: the test game's kernel module. Listed first in the *KERNEL section of the plugin configuration, it
 * starts at the system's boot and keeps a record (VstkState) of what happens there: its own module_start, a kernel
 * memory block and two kernel threads it creates, the module_start of the modules listed after it (which call its
 * kernel library) and the hooks they put on it. Its syscall library (VsTestKmod) lets the app read the record and
 * exercise kernel calls with arguments, user pointers, hooked code, code written over and injected data.
 */
#include <psp2kern/kernel/cpu.h>
#include <psp2kern/kernel/debug.h>
#include <psp2kern/kernel/modulemgr.h>
#include <psp2kern/kernel/sysclib.h>
#include <psp2kern/kernel/sysmem.h>
#include <psp2kern/kernel/sysroot.h>
#include <psp2kern/kernel/threadmgr.h>

#include "plugin_framework.h"
#include "vstest_plugins.h"

#define BLOCK_SIZE 0x1000
#define BLOCK_WORDS (BLOCK_SIZE / 4)
#define ECHO_MAX 64
#define READ_MAX 256
/* only a guard against a worker that never answers (the case fails instead of the run hanging): the worker has a higher
 * priority than its caller and answers at once, so no result depends on how long this is */
#define WORKER_TIMEOUT_US 10000000

static VstkState g_state;
static uint32_t *g_block;
static SceUID g_requestSema = -1;
static SceUID g_answerSema = -1;
static volatile int g_workerValue;

/* injected over by vstk_inject_data */
static volatile int g_dataWord = 0x33;

static uint32_t block_pattern(int index)
{
    return 0x9E3779B9u * (uint32_t)(index + 1);
}

static int block_pattern_ok(void)
{
    if (g_block == NULL)
    {
        return 0;
    }
    for (int index = 0; index < BLOCK_WORDS; index++)
    {
        if (g_block[index] != block_pattern(index))
        {
            return 0;
        }
    }
    return 1;
}

/* ------------------------------------------------------------------ kernel library */

/* testkorder hooks this export: a hook writes a long jump over the function's first instructions (10 bytes in Thumb,
 * 12 in ARM, on the Vita too), so the function is longer than that and the jump never reaches the code after it */
int vstk_kadd(int a, int b)
{
    __asm__ volatile("nop\n\tnop\n\tnop\n\tnop\n\tnop\n\tnop\n\tnop\n\tnop\n");
    return a + b;
}

void vstk_record(int id)
{
    if (g_state.orderCount < VSTK_ORDER_MAX)
    {
        g_state.order[g_state.orderCount] = id;
    }
    g_state.orderCount++;
}

void vstk_report(int key, int value)
{
    if (key >= 0 && key < VSTK_REPORT_COUNT)
    {
        g_state.reports[key] = value;
    }
}

/* ------------------------------------------------------------------ code the syscalls call through pointers */

/* the function vstk_patch_code writes over (Thumb: movs r0, #0x11; bx lr) */
__attribute__((noinline, naked, target("thumb"))) static int patch_target(void)
{
    __asm__ volatile("movs r0, #0x11\n\tbx lr\n");
}

/* pointers the compiler cannot see through, so each call runs the code that is in memory at that moment */
static int (*volatile g_patchTarget)(void) = patch_target;
static int (*volatile g_kadd)(int, int) = vstk_kadd;

/* ------------------------------------------------------------------ threads */

typedef struct ThreadArgs
{
    int first;
    int second;
} ThreadArgs;

static int once_thread(SceSize length, void *argp)
{
    const ThreadArgs *args = (const ThreadArgs *)argp;
    if (length != sizeof(ThreadArgs) || args == NULL)
    {
        return -1;
    }
    return 0x1000 + args->first + args->second;
}

static int worker_thread(SceSize length, void *argp)
{
    for (;;)
    {
        if (ksceKernelWaitSema(g_requestSema, 1, NULL) < 0)
        {
            return 0;
        }
        g_workerValue = 3 * g_workerValue + 1;
        ksceKernelSignalSema(g_answerSema, 1);
    }
}

static void start_threads(void)
{
    SceUID once = ksceKernelCreateThread("vstk_once", once_thread, 0x3C, 0x1000, 0, 0, NULL);
    if (once < 0)
    {
        g_state.threadExitStatus = once;
    }
    else
    {
        ThreadArgs args = {0x20, 0x300};
        int started = ksceKernelStartThread(once, sizeof(args), &args);
        int status = started;
        if (started >= 0)
        {
            int waited = ksceKernelWaitThreadEnd(once, &status, NULL);
            if (waited < 0)
            {
                status = waited;
            }
        }
        g_state.threadExitStatus = status;
        ksceKernelDeleteThread(once);
    }

    g_requestSema = ksceKernelCreateSema("vstk_request", 0, 0, 1, NULL);
    g_answerSema = ksceKernelCreateSema("vstk_answer", 0, 0, 1, NULL);
    SceUID worker = ksceKernelCreateThread("vstk_worker", worker_thread, 0x3C, 0x1000, 0, 0, NULL);
    if (worker >= 0 && ksceKernelStartThread(worker, 0, NULL) < 0)
    {
        ksceKernelDeleteThread(worker);
        worker = -1;
    }
    g_state.workerUid = worker;
}

/* ------------------------------------------------------------------ syscalls */

int vstk_ping(int a, int b, int c, int d)
{
    return VSTK_PING_ANSWER(a, b, c, d);
}

static int lookup(const char *name)
{
    PfwModuleInfo info;
    memset(&info, 0, sizeof(info));
    info.size = sizeof(info);
    int result = pfw_get_module_info_kernel(VSTK_KERNEL_PID, name, &info);
    return result < 0 ? result : 0;
}

static void read_own_path(void)
{
    PfwModuleInfo info;
    memset(&info, 0, sizeof(info));
    info.size = sizeof(info);
    int result = pfw_get_module_info_kernel(VSTK_KERNEL_PID, "VsTestKmod", &info);
    if (result >= 0)
    {
        SceKernelModuleInfo moduleInfo;
        memset(&moduleInfo, 0, sizeof(moduleInfo));
        moduleInfo.size = sizeof(moduleInfo);
        result = ksceKernelGetModuleInfo(VSTK_KERNEL_PID, info.modid, &moduleInfo);
        if (result >= 0)
        {
            strncpy(g_state.path, moduleInfo.path, sizeof(g_state.path) - 1);
            g_state.path[sizeof(g_state.path) - 1] = '\0';
        }
    }
    g_state.pathResult = result;
}

int vstk_get_state(VstkState *out, unsigned int size)
{
    if (size != sizeof(VstkState))
    {
        return (int)0x80020005;
    }
    g_state.blockPatternOk = block_pattern_ok();
    g_state.lookupSelf = lookup("VsTestKmod");
    g_state.lookupOrder = lookup("VsTestKOrder");
    g_state.lookupFail = lookup("VsTestKFail");
    g_state.lookupNoRes = lookup("VsTestKNoRes");
    g_state.lookupOrphan = lookup("VsTestKOrphan");
    g_state.callerPid = ksceKernelGetProcessId();
    memset(g_state.callerTitleId, 0, sizeof(g_state.callerTitleId));
    ksceKernelSysrootGetProcessTitleId(g_state.callerPid, g_state.callerTitleId, sizeof(g_state.callerTitleId));
    read_own_path();
    int copied = ksceKernelCopyToUser(out, &g_state, sizeof(g_state));
    return copied < 0 ? copied : (int)sizeof(g_state);
}

int vstk_echo(const char *in, char *out, unsigned int size)
{
    char input[ECHO_MAX];
    char answer[ECHO_MAX + 2];
    int length = ksceKernelStrncpyFromUser(input, in, sizeof(input) - 1);
    if (length < 0)
    {
        return length;
    }
    input[sizeof(input) - 1] = '\0';
    length = (int)strnlen(input, sizeof(input));
    answer[0] = 'K';
    answer[1] = ':';
    for (int index = 0; index < length; index++)
    {
        char character = input[index];
        answer[2 + index] = (character >= 'a' && character <= 'z') ? (char)(character - 'a' + 'A') : character;
    }
    answer[2 + length] = '\0';
    if ((unsigned int)(length + 3) > size)
    {
        return (int)0x80020005;
    }
    int copied = ksceKernelCopyToUser(out, answer, (SceSize)(length + 3));
    return copied < 0 ? copied : length + 2;
}

int vstk_call_kadd(int a, int b)
{
    return g_kadd(a, b);
}

/* through volatile variables: with a literal the compiler computes strnlen itself and the import is never called */
static const char *volatile g_strnlenText = "vstest";
static volatile unsigned int g_strnlenMaximum = 0x7E57;

int vstk_call_strnlen(void)
{
    return (int)strnlen(g_strnlenText, g_strnlenMaximum);
}

int vstk_patch_code(void)
{
    int before = g_patchTarget();
    /* Thumb: movs r0, #0x22; bx lr */
    static const uint16_t replacement[2] = {0x2022, 0x4770};
    void *code = (void *)((uintptr_t)patch_target & ~(uintptr_t)1);
    int written = ksceKernelDomainTextMemcpy(code, replacement, sizeof(replacement));
    if (written < 0)
    {
        return written;
    }
    ksceKernelDcacheCleanInvalidateRange(code, sizeof(replacement));
    ksceKernelIcacheInvalidateRange(code, sizeof(replacement));
    int after = g_patchTarget();
    return (before << 8) | after;
}

int vstk_inject_data(void)
{
    int original = g_dataWord;
    static const int injected = 0x44;
    int uid = pfw_inject_abs_kernel(VSTK_KERNEL_PID, (void *)&g_dataWord, &injected, sizeof(injected));
    if (uid < 0)
    {
        return uid;
    }
    int seen = g_dataWord;
    int released = pfw_inject_release_kernel(uid);
    if (released < 0)
    {
        return released;
    }
    int restored = g_dataWord;
    return (original << 16) | (seen << 8) | restored;
}

int vstk_worker(int x)
{
    if (g_state.workerUid < 0)
    {
        return g_state.workerUid;
    }
    g_workerValue = x;
    ksceKernelSignalSema(g_requestSema, 1);
    SceUInt timeout = WORKER_TIMEOUT_US;
    int waited = ksceKernelWaitSema(g_answerSema, 1, &timeout);
    return waited < 0 ? waited : g_workerValue;
}

int vstk_read_user(const void *address, unsigned int size)
{
    uint8_t buffer[READ_MAX];
    if (size > sizeof(buffer))
    {
        return (int)0x80020005;
    }
    int copied = ksceKernelCopyFromUser(buffer, address, size);
    if (copied < 0)
    {
        return copied;
    }
    int sum = 0;
    for (unsigned int index = 0; index < size; index++)
    {
        sum += buffer[index];
    }
    return sum;
}

int vstk_record_user(int id, int reportKey, int reportValue)
{
    vstk_record(id);
    vstk_report(reportKey, reportValue);
    return 0;
}

/* ------------------------------------------------------------------ module */

void _start() __attribute__((weak, alias("module_start")));

int module_start(SceSize args, void *argp)
{
    memset(&g_state, 0, sizeof(g_state));
    g_state.size = sizeof(g_state);
    g_state.magic = VSTK_MAGIC;
    g_state.version = VSTK_VERSION;
    for (int key = 0; key < VSTK_REPORT_COUNT; key++)
    {
        g_state.reports[key] = -1;
    }
    vstk_record(VSTK_ID_KMOD);

    SceUID block = ksceKernelAllocMemBlock("vstk_block", SCE_KERNEL_MEMBLOCK_TYPE_KERNEL_RW, BLOCK_SIZE, NULL);
    g_state.blockUid = block;
    if (block >= 0)
    {
        void *base = NULL;
        if (ksceKernelGetMemBlockBase(block, &base) >= 0 && base != NULL)
        {
            g_block = (uint32_t *)base;
            for (int index = 0; index < BLOCK_WORDS; index++)
            {
                g_block[index] = block_pattern(index);
            }
        }
    }

    start_threads();
    ksceKernelPrintf("VSTEST testkmod started: block 0x%08X, thread status 0x%08X, worker 0x%08X\n", block,
                     g_state.threadExitStatus, g_state.workerUid);
    return SCE_KERNEL_START_SUCCESS;
}

int module_stop(SceSize args, void *argp)
{
    return SCE_KERNEL_STOP_SUCCESS;
}
