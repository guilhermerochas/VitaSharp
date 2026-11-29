/*
 * The test game's other kernel modules, one build per kind (the Makefile passes VSTK_KIND):
 *   VSTK_ID_ORDER   testkorder.skprx: listed last in *KERNEL; records its module_start in testkmod, hooks testkmod's
 *                   export vstk_kadd (+1000) and testkmod's import of strnlen (+1000 for the length 0x7E57), stays.
 *   VSTK_ID_FAIL    testkfail.skprx: records its module_start and answers SCE_KERNEL_START_FAILED: it must not stay.
 *   VSTK_ID_NORES   testknores.skprx: records its module_start and answers SCE_KERNEL_START_NO_RESIDENT: it must
 *                   not stay either.
 *   VSTK_ID_ORPHAN  testkorphan.skprx: imports a library no module exports (VsTestNobodyForKernel): it must not
 *                   start at all.
 * Each one calls testkmod's kernel library, so testkmod has to be loaded (and started) before it.
 */
#include <psp2kern/kernel/modulemgr.h>
#include <psp2kern/kernel/sysclib.h>

#include "plugin_framework.h"
#include "vstest_plugins.h"

#ifndef VSTK_KIND
#error "VSTK_KIND must name the module kind"
#endif

#if VSTK_KIND == VSTK_ID_ORDER

static PfwHookRef g_kaddRef;
static PfwHookRef g_strnlenRef;

static int kadd_hook(int a, int b)
{
    return PFW_CONTINUE(int, g_kaddRef, a, b) + 1000;
}

static unsigned int strnlen_hook(const char *text, unsigned int maximum)
{
    unsigned int length = PFW_CONTINUE(unsigned int, g_strnlenRef, text, maximum);
    return maximum == 0x7E57 ? length + 1000 : length;
}

#elif VSTK_KIND == VSTK_ID_ORPHAN

int vstn_missing(void);

#endif

void _start() __attribute__((weak, alias("module_start")));

int module_start(SceSize args, void *argp)
{
    vstk_record(VSTK_KIND);
#if VSTK_KIND == VSTK_ID_ORDER
    vstk_report(VSTK_REPORT_EXPORT_HOOK, pfw_hook_export_kernel(VSTK_KERNEL_PID, &g_kaddRef, "VsTestKmod",
                                                                VSTK_LIB_KERNEL_NID, VSTK_NID_KADD, kadd_hook));
    vstk_report(VSTK_REPORT_IMPORT_HOOK, pfw_hook_import_kernel(VSTK_KERNEL_PID, &g_strnlenRef, "VsTestKmod",
                                                                SYSCLIB_FOR_DRIVER_NID, SYSCLIB_STRNLEN_NID,
                                                                strnlen_hook));
    return SCE_KERNEL_START_SUCCESS;
#elif VSTK_KIND == VSTK_ID_FAIL
    return SCE_KERNEL_START_FAILED;
#elif VSTK_KIND == VSTK_ID_NORES
    return SCE_KERNEL_START_NO_RESIDENT;
#elif VSTK_KIND == VSTK_ID_ORPHAN
    return vstn_missing() == 0 ? SCE_KERNEL_START_SUCCESS : SCE_KERNEL_START_FAILED;
#else
#error "unknown VSTK_KIND"
#endif
}

int module_stop(SceSize args, void *argp)
{
    return SCE_KERNEL_STOP_SUCCESS;
}
