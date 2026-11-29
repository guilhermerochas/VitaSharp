/*
 * The test game's user plugins, one build per kind (the Makefile passes VSUM_KIND):
 *   VSTK_ID_UMOD        testumod.suprx, in the section of the test game's title ID: calls testkmod from its
 *                       module_start (a syscall), hooks the main module's import of sceClibStrnlen (+2000 for the
 *                       length 0x7E57) and testumod_all's export vsua_value (+0x10000), and exports VsTestUmod.
 *   VSTK_ID_UMOD_ALL    testumod_all.suprx, in the section ALL (every process): exports VsTestUmodAll.
 *   VSTK_ID_UMOD_OTHER  testumod_other.suprx, in the section of another title ID: must never be in the test game.
 * Each one records its module_start in testkmod (through the syscall library), with the process it started in.
 */
#include <psp2/kernel/modulemgr.h>
#include <psp2/kernel/processmgr.h>

#include "plugin_framework.h"
#include "vstest_plugins.h"

#ifndef VSUM_KIND
#error "VSUM_KIND must name the plugin kind"
#endif

int sceKernelGetProcessId(void);

#if VSUM_KIND == VSTK_ID_UMOD

static void copy_bytes(void *destination, const void *source, unsigned int size)
{
    uint8_t *to = (uint8_t *)destination;
    const uint8_t *from = (const uint8_t *)source;
    for (unsigned int index = 0; index < size; index++)
    {
        to[index] = from[index];
    }
}

static void zero_bytes(void *destination, unsigned int size)
{
    uint8_t *to = (uint8_t *)destination;
    for (unsigned int index = 0; index < size; index++)
    {
        to[index] = 0;
    }
}

static VsumState g_state;
static PfwHookRef g_strnlenRef;
static PfwHookRef g_valueRef;

static unsigned int strnlen_hook(const char *text, unsigned int maximum)
{
    unsigned int length = PFW_CONTINUE(unsigned int, g_strnlenRef, text, maximum);
    return maximum == 0x7E57 ? length + 2000 : length;
}

static int value_hook(int x)
{
    return PFW_CONTINUE(int, g_valueRef, x) + 0x10000;
}

int vsum_value(void)
{
    return VSUM_ANSWER;
}

int vsum_get_state(VsumState *out, unsigned int size)
{
    if (size != sizeof(VsumState))
    {
        return (int)0x80020005;
    }
    copy_bytes(out, &g_state, sizeof(g_state));
    return (int)sizeof(g_state);
}

static void start(void)
{
    zero_bytes(&g_state, sizeof(g_state));
    g_state.size = sizeof(g_state);
    g_state.started = 1;
    g_state.kernelPing = vstk_ping(1, 2, 3, 4);
    vstk_record_user(VSTK_ID_UMOD, VSTK_REPORT_UMOD_PID, sceKernelGetProcessId());

    PfwModuleInfo info;
    zero_bytes(&info, sizeof(info));
    info.size = sizeof(info);
    g_state.mainLookup = pfw_get_module_info_user(PFW_MAIN_MODULE, &info);
    if (g_state.mainLookup >= 0)
    {
        copy_bytes(g_state.mainName, info.name, sizeof(info.name));
        g_state.mainName[sizeof(g_state.mainName) - 1] = '\0';
    }

    PfwHookArgs importArgs = {sizeof(PfwHookArgs), PFW_MAIN_MODULE, LIBKERNEL_NID, LIBKERNEL_CLIB_STRNLEN_NID,
                              strnlen_hook};
    g_state.importHookUid = pfw_hook_import_user(&g_strnlenRef, &importArgs);
    PfwHookArgs exportArgs = {sizeof(PfwHookArgs), "VsTestUmodAll", VSUM_ALL_LIB_NID, VSUA_NID_VALUE, value_hook};
    g_state.exportHookUid = pfw_hook_export_user(&g_valueRef, &exportArgs);
}

#elif VSUM_KIND == VSTK_ID_UMOD_ALL

/* testumod hooks this export: longer than the hook's long jump (10 bytes in Thumb), so the jump stays inside it */
int vsua_value(int x)
{
    __asm__ volatile("nop\n\tnop\n\tnop\n\tnop\n\tnop\n\tnop\n\tnop\n\tnop\n");
    return x + 0x100;
}

static void start(void)
{
    vstk_record_user(VSTK_ID_UMOD_ALL, VSTK_REPORT_UMOD_ALL_PID, sceKernelGetProcessId());
}

#elif VSUM_KIND == VSTK_ID_UMOD_OTHER

int vsuo_value(void)
{
    return VSUM_OTHER_ANSWER;
}

static void start(void)
{
    vstk_record_user(VSTK_ID_UMOD_OTHER, VSTK_REPORT_COUNT, 0);
}

#else
#error "unknown VSUM_KIND"
#endif

void _start() __attribute__((weak, alias("module_start")));

int module_start(SceSize args, void *argp)
{
    start();
    return SCE_KERNEL_START_SUCCESS;
}

int module_stop(SceSize args, void *argp)
{
    return SCE_KERNEL_STOP_SUCCESS;
}
