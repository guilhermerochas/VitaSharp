/*
 * Kernel and user plugins (area "kplugin"): the test game's own modules (README.md, "Plugins") listed in a plugin
 * configuration (ur0:tai/config.txt or ux0:tai/config.txt) and what they left at boot, read through their exports.
 *
 * What is expected comes from ux0:data/VSTEST/kplugin_expect.txt, written with the configuration
 * (plugins/setup_plugins.sh / .ps1): "on ur0" or "on ux0" (the plugins load, from that configuration) or "off" (a
 * system that loads no plugin: on VitaSharp the option "Enable Kernel Plugins" off). Without the file every check is
 * SKIP. The app imports the plugins' libraries weak, so it starts without them; a call into a library that is not
 * there gives no plugin answer, which is how each check tells loaded from not loaded.
 */
#include <stdio.h>
#include <string.h>

#include <psp2/io/fcntl.h>
#include <psp2/kernel/clib.h>
#include <psp2/kernel/modulemgr.h>
#include <psp2/kernel/threadmgr.h>

#include "app.h"
#include "vstest_plugins.h"

#define AREA "kplugin"
#define EXPECT_PATH VSTEST_DATA_DIR "/kplugin_expect.txt"
#define MODULE_LIST_MAX 128

typedef enum ExpectMode
{
    EXPECT_NONE = 0,
    EXPECT_OFF,
    EXPECT_ON,
} ExpectMode;

static ExpectMode read_expectation(char *root, int rootSize)
{
    char text[64];
    memset(text, 0, sizeof(text));
    SceUID file = sceIoOpen(EXPECT_PATH, SCE_O_RDONLY, 0);
    if (file < 0)
    {
        return EXPECT_NONE;
    }
    sceIoRead(file, text, sizeof(text) - 1);
    sceIoClose(file);
    root[0] = '\0';
    if (strncmp(text, "off", 3) == 0)
    {
        return EXPECT_OFF;
    }
    if (strncmp(text, "on", 2) == 0)
    {
        const char *where = text + 2;
        while (*where == ' ')
        {
            where++;
        }
        int length = 0;
        while (where[length] != '\0' && where[length] != '\n' && where[length] != '\r' && where[length] != ' ' &&
               length < rootSize - 1)
        {
            root[length] = where[length];
            length++;
        }
        root[length] = '\0';
        return EXPECT_ON;
    }
    return EXPECT_NONE;
}

static bool order_contains(const VstkState *state, int id)
{
    for (int index = 0; index < state->orderCount && index < VSTK_ORDER_MAX; index++)
    {
        if (state->order[index] == id)
        {
            return true;
        }
    }
    return false;
}

static int order_index(const VstkState *state, int id)
{
    for (int index = 0; index < state->orderCount && index < VSTK_ORDER_MAX; index++)
    {
        if (state->order[index] == id)
        {
            return index;
        }
    }
    return -1;
}

static void format_order(const VstkState *state, char *text, int size)
{
    int used = snprintf(text, size, "order");
    for (int index = 0; index < state->orderCount && index < VSTK_ORDER_MAX && used < size; index++)
    {
        used += snprintf(text + used, size - used, " %d", (int)state->order[index]);
    }
}

/* the names of this process's modules, as the firmware lists them */
static bool process_has_module(const char *name)
{
    SceUID modules[MODULE_LIST_MAX];
    SceSize count = MODULE_LIST_MAX;
    if (sceKernelGetModuleList(0xFF, modules, &count) < 0)
    {
        return false;
    }
    for (SceSize index = 0; index < count; index++)
    {
        SceKernelModuleInfo info;
        memset(&info, 0, sizeof(info));
        info.size = sizeof(info);
        if (sceKernelGetModuleInfo(modules[index], &info) >= 0 && strncmp(info.module_name, name, 27) == 0)
        {
            return true;
        }
    }
    return false;
}

/* this program's module name, as the firmware lists it: the module whose first segment holds this code */
static void own_module_name(char *name, int size)
{
    name[0] = '\0';
    SceUID modules[MODULE_LIST_MAX];
    SceSize count = MODULE_LIST_MAX;
    if (sceKernelGetModuleList(0xFF, modules, &count) < 0)
    {
        return;
    }
    uintptr_t code = (uintptr_t)&own_module_name;
    for (SceSize index = 0; index < count; index++)
    {
        SceKernelModuleInfo info;
        memset(&info, 0, sizeof(info));
        info.size = sizeof(info);
        if (sceKernelGetModuleInfo(modules[index], &info) < 0)
        {
            continue;
        }
        uintptr_t start = (uintptr_t)info.segments[0].vaddr;
        if (code >= start && code < start + info.segments[0].memsz)
        {
            snprintf(name, size, "%.27s", info.module_name);
            return;
        }
    }
}

/* the checks of a system that loaded no plugin: nothing answers, nothing is hooked, no module is in the process */
static void run_off(void)
{
    int ping = vstk_ping(0x5, 0x6A, 0x7B, 0x8C);
    result_check(AREA, "off_kmod_not_loaded", ping != VSTK_PING_ANSWER(0x5, 0x6A, 0x7B, 0x8C),
                 "vstk_ping 0x%08X", (unsigned int)ping);
    VstkState state;
    memset(&state, 0, sizeof(state));
    int got = vstk_get_state(&state, sizeof(state));
    result_check(AREA, "off_kmod_no_state", state.magic != VSTK_MAGIC, "vstk_get_state 0x%08X, magic 0x%08X",
                 (unsigned int)got, (unsigned int)state.magic);
    int value = vsum_value();
    result_check(AREA, "off_umod_not_loaded", value != VSUM_ANSWER && !process_has_module("VsTestUmod"),
                 "vsum_value 0x%08X", (unsigned int)value);
    int allValue = vsua_value(1);
    result_check(AREA, "off_umod_all_not_loaded", allValue != 0x101 + 0x10000 && allValue != 0x101 &&
                                                      !process_has_module("VsTestUmodAll"),
                 "vsua_value(1) 0x%08X", (unsigned int)allValue);
    int otherValue = vsuo_value();
    result_check(AREA, "off_umod_other_not_loaded", otherValue != VSUM_OTHER_ANSWER &&
                                                        !process_has_module("VsTestUmodOther"),
                 "vsuo_value 0x%08X", (unsigned int)otherValue);
    unsigned int hooked = sceClibStrnlen("abc", 0x7E57);
    result_check(AREA, "off_import_not_hooked", hooked == 3, "sceClibStrnlen(\"abc\", 0x7E57) = %u", hooked);
}

static void check_kernel_module(const VstkState *state, const char *root)
{
    char text[96];
    result_check(AREA, "kmod_state", state->magic == VSTK_MAGIC && state->version == VSTK_VERSION,
                 "magic 0x%08X version %u", (unsigned int)state->magic, (unsigned int)state->version);

    /* the caller as the kernel sees it */
    SceUID pid = sceKernelGetProcessId();
    result_check(AREA, "kmod_caller_process", state->callerPid == pid &&
                                                  strncmp(state->callerTitleId, VSTEST_TITLE_ID, 9) == 0,
                 "pid 0x%X (own 0x%X), title %.15s", (unsigned int)state->callerPid, (unsigned int)pid,
                 state->callerTitleId);

    /* which configuration named it: the module manager keeps the path of the configuration's line */
    char expectedPath[32];
    snprintf(expectedPath, sizeof(expectedPath), "%s:tai/testkmod.skprx", root);
    result_check(AREA, "config_source", state->pathResult >= 0 && strcmp(state->path, expectedPath) == 0,
                 "path %.60s (expected %s, 0x%08X)", state->path, expectedPath, (unsigned int)state->pathResult);

    /* *KERNEL in file order: testkmod, then the broken entries (missing, corrupt, missing import: none starts), then
     * testkfail (starts, fails), testknores (starts, asks not to stay), testkorder */
    format_order(state, text, sizeof(text));
    bool kernelOrder = state->orderCount >= 4 && state->order[0] == VSTK_ID_KMOD && state->order[1] == VSTK_ID_FAIL &&
                       state->order[2] == VSTK_ID_NORES && state->order[3] == VSTK_ID_ORDER;
    result_check(AREA, "kmod_start_order", kernelOrder, "%s (kernel: 1 2 3 4)", text);
    result_check(AREA, "kmod_start_failed_unloaded",
                 order_contains(state, VSTK_ID_FAIL) && state->lookupFail < 0,
                 "started %d, lookup 0x%08X", order_contains(state, VSTK_ID_FAIL) ? 1 : 0,
                 (unsigned int)state->lookupFail);
    result_check(AREA, "kmod_no_resident_unloaded",
                 order_contains(state, VSTK_ID_NORES) && state->lookupNoRes < 0,
                 "started %d, lookup 0x%08X", order_contains(state, VSTK_ID_NORES) ? 1 : 0,
                 (unsigned int)state->lookupNoRes);
    result_check(AREA, "kmod_missing_import_not_started",
                 !order_contains(state, VSTK_ID_ORPHAN) && state->lookupOrphan < 0,
                 "started %d, lookup 0x%08X", order_contains(state, VSTK_ID_ORPHAN) ? 1 : 0,
                 (unsigned int)state->lookupOrphan);
    result_check(AREA, "kmod_bad_entries_skipped", state->lookupSelf == 0 && state->lookupOrder == 0 &&
                                                       order_contains(state, VSTK_ID_ORDER),
                 "testkmod 0x%08X, testkorder 0x%08X (listed after a missing and a corrupt module)",
                 (unsigned int)state->lookupSelf, (unsigned int)state->lookupOrder);

    /* kernel memory and threads made by module_start */
    result_check(AREA, "kmod_memblock", state->blockUid >= 0 && state->blockPatternOk == 1,
                 "uid 0x%08X, pattern %d", (unsigned int)state->blockUid, (int)state->blockPatternOk);
    result_check(AREA, "kmod_thread", state->threadExitStatus == 0x1000 + 0x20 + 0x300, "exit status 0x%08X",
                 (unsigned int)state->threadExitStatus);
    int first = vstk_worker(7);
    int second = vstk_worker(100);
    result_check(AREA, "kmod_worker_thread", first == 22 && second == 301, "worker(7) %d, worker(100) %d", first,
                 second);
}

static void check_kernel_calls(void)
{
    char answer[64];
    memset(answer, 0, sizeof(answer));
    int length = vstk_echo("vita sharp", answer, sizeof(answer));
    result_check(AREA, "kmod_user_string", length == 12 && strcmp(answer, "K:VITA SHARP") == 0, "%d \"%.40s\"",
                 length, answer);
    uint8_t bytes[16];
    for (int index = 0; index < 16; index++)
    {
        bytes[index] = (uint8_t)(index + 1);
    }
    int sum = vstk_read_user(bytes, sizeof(bytes));
    int refused = vstk_read_user(NULL, sizeof(bytes));
    result_check(AREA, "kmod_user_pointer", sum == 136 && refused < 0, "sum %d, NULL 0x%08X", sum,
                 (unsigned int)refused);

    int patched = vstk_patch_code();
    result_check(AREA, "kmod_code_patch", (patched & 0xFF) == 0x22 && ((patched >> 8) == 0x11 || (patched >> 8) == 0x22),
                 "before 0x%02X after 0x%02X (0x%08X)", (unsigned int)((patched >> 8) & 0xFF),
                 (unsigned int)(patched & 0xFF), (unsigned int)patched);
    int injected = vstk_inject_data();
    result_check(AREA, "kmod_data_inject", injected == 0x334433, "original/injected/restored 0x%06X",
                 (unsigned int)injected);
}

static void check_kernel_hooks(const VstkState *state)
{
    int added = vstk_call_kadd(2, 3);
    result_check(AREA, "kmod_export_hook", state->reports[VSTK_REPORT_EXPORT_HOOK] >= 0 && added == 1005,
                 "hook 0x%08X, vstk_kadd(2, 3) %d", (unsigned int)state->reports[VSTK_REPORT_EXPORT_HOOK], added);
    int length = vstk_call_strnlen();
    result_check(AREA, "kmod_import_hook", state->reports[VSTK_REPORT_IMPORT_HOOK] >= 0 && length == 1006,
                 "hook 0x%08X, strnlen %d", (unsigned int)state->reports[VSTK_REPORT_IMPORT_HOOK], length);
}

static void check_user_plugins(const VstkState *state)
{
    SceUID pid = sceKernelGetProcessId();
    int value = vsum_value();
    result_check(AREA, "umod_title_section", value == VSUM_ANSWER && process_has_module("VsTestUmod") &&
                                                 order_contains(state, VSTK_ID_UMOD) &&
                                                 state->reports[VSTK_REPORT_UMOD_PID] == pid,
                 "vsum_value 0x%08X, started in 0x%X (own 0x%X)", (unsigned int)value,
                 (unsigned int)state->reports[VSTK_REPORT_UMOD_PID], (unsigned int)pid);
    int allValue = vsua_value(1);
    result_check(AREA, "umod_all_section", (allValue & 0xFFFF) == 0x101 && process_has_module("VsTestUmodAll") &&
                                               order_contains(state, VSTK_ID_UMOD_ALL),
                 "vsua_value(1) 0x%08X", (unsigned int)allValue);
    int otherValue = vsuo_value();
    result_check(AREA, "umod_other_title_absent", otherValue != VSUM_OTHER_ANSWER &&
                                                      !process_has_module("VsTestUmodOther") &&
                                                      !order_contains(state, VSTK_ID_UMOD_OTHER),
                 "vsuo_value 0x%08X", (unsigned int)otherValue);
    result_check(AREA, "umod_kernel_not_in_process", !process_has_module("VsTestKmod"),
                 "testkmod %s the process's module list", process_has_module("VsTestKmod") ? "in" : "not in");
    /* the user plugins load after the kernel modules (they call testkmod from module_start), ALL before the title */
    int allIndex = order_index(state, VSTK_ID_UMOD_ALL);
    int titleIndex = order_index(state, VSTK_ID_UMOD);
    int kernelIndex = order_index(state, VSTK_ID_ORDER);
    result_check(AREA, "umod_start_order", kernelIndex >= 0 && allIndex > kernelIndex && titleIndex > allIndex,
                 "testkorder at %d, testumod_all at %d, testumod at %d", kernelIndex, allIndex, titleIndex);

    VsumState userState;
    memset(&userState, 0, sizeof(userState));
    int got = vsum_get_state(&userState, sizeof(userState));
    result_check(AREA, "umod_syscall_from_plugin", got == (int)sizeof(userState) &&
                                                       userState.kernelPing == VSTK_PING_ANSWER(1, 2, 3, 4),
                 "vsum_get_state %d, ping 0x%08X", got, (unsigned int)userState.kernelPing);
    /* the main module is this program (by the name its module information carries, whatever the toolchain wrote) */
    char ownName[28];
    own_module_name(ownName, sizeof(ownName));
    result_check(AREA, "umod_main_module", userState.mainLookup >= 0 && ownName[0] != '\0' &&
                                               strncmp(userState.mainName, ownName, 27) == 0,
                 "lookup 0x%08X, name %.27s (this program: %.27s)", (unsigned int)userState.mainLookup,
                 userState.mainName, ownName);
    unsigned int hooked = sceClibStrnlen("abc", 0x7E57);
    unsigned int passed = sceClibStrnlen("abc", 10);
    result_check(AREA, "umod_import_hook_main", userState.importHookUid >= 0 && hooked == 2003 && passed == 3,
                 "hook 0x%08X, strnlen 0x7E57 %u, 10 %u", (unsigned int)userState.importHookUid, hooked, passed);
    result_check(AREA, "umod_export_hook", userState.exportHookUid >= 0 && allValue == 0x101 + 0x10000,
                 "hook 0x%08X, vsua_value(1) 0x%08X", (unsigned int)userState.exportHookUid, (unsigned int)allValue);
}

static void run_on(const char *root)
{
    int ping = vstk_ping(0x5, 0x6A, 0x7B, 0x8C);
    int expected = VSTK_PING_ANSWER(0x5, 0x6A, 0x7B, 0x8C);
    result_check(AREA, "kmod_syscall_args", ping == expected, "vstk_ping 0x%08X (expected 0x%08X)",
                 (unsigned int)ping, (unsigned int)expected);
    VstkState state;
    memset(&state, 0, sizeof(state));
    int got = vstk_get_state(&state, sizeof(state));
    int refused = vstk_get_state(&state, sizeof(state) - 4);
    result_check(AREA, "kmod_syscall_result", got == (int)sizeof(state) && refused < 0, "%d (size %d), short 0x%08X",
                 got, (int)sizeof(state), (unsigned int)refused);
    check_kernel_module(&state, root);
    check_kernel_calls();
    check_kernel_hooks(&state);
    check_user_plugins(&state);
}

void test_kplugin_run(void)
{
    results_clear_area(AREA);
    app_show_progress("Plugins", "kernel module and user plugins");
    char root[8];
    ExpectMode mode = read_expectation(root, sizeof(root));
    if (mode == EXPECT_NONE)
    {
        result_add(AREA, "setup", RESULT_SKIP, "no %s (plugins/setup_plugins.sh writes it)", EXPECT_PATH);
        return;
    }
    if (mode == EXPECT_OFF)
    {
        run_off();
        return;
    }
    run_on(root);
}
