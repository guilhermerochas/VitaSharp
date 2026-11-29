/*
 * The test game's own plugins (README.md, "Plugins"): what the kernel module, the user plugins and the app share. The
 * kernel module testkmod.skprx keeps a record (VstkState) of what happened at boot: the modules of the plugin
 * configuration that started, in order, its kernel memory block and threads, the hooks the other modules put on it.
 * The app reads the record through testkmod's syscall library and writes one results.txt line per scenario.
 *
 * Library and function NIDs are fixed here and in each module's exports yml (vita-elf-export keeps an explicit NID):
 * the app and the modules import them by these numbers.
 */
#ifndef VSTEST_PLUGINS_H
#define VSTEST_PLUGINS_H

#include <stdint.h>

/* ------------------------------------------------------------------ NIDs */

/* testkmod.skprx: VsTestKmod (syscalls the app and the user plugins call) and VsTestKmodForKernel (for kernel modules) */
#define VSTK_LIB_USER_NID 0x7E570001u
#define VSTK_LIB_KERNEL_NID 0x7E570002u
#define VSTK_NID_KADD 0x7E572001u
#define VSTK_NID_RECORD 0x7E572002u
#define VSTK_NID_REPORT 0x7E572003u

/* the firmware library testkmod imports strnlen from (SceSysclibForDriver, FW 3.60 / 3.74 NIDs) */
#define SYSCLIB_FOR_DRIVER_NID 0x7EE45391u
#define SYSCLIB_STRNLEN_NID 0xCD4BD884u

/* the firmware library the app imports sceClibStrnlen from (SceLibKernel) */
#define LIBKERNEL_NID 0xCAE9ACE6u
#define LIBKERNEL_CLIB_STRNLEN_NID 0xAC595E68u

/* the kernel's process id (a kernel hook or lookup names the kernel with it) */
#define VSTK_KERNEL_PID 0x10005

/* ------------------------------------------------------------------ values */

#define VSTK_MAGIC 0x564B4D44u /* "DMKV" */
#define VSTK_VERSION 1u

/* ping(a, b, c, d): what testkmod answers, so a caller tells a real answer from an unlinked import */
#define VSTK_PING_ANSWER(a, b, c, d) \
    ((int)((((uint32_t)(a) & 0xFu) | (((uint32_t)(b) & 0xFFu) << 4) | (((uint32_t)(c) & 0xFFu) << 12) | \
            (((uint32_t)(d) & 0xFFu) << 20)) ^ 0x50000000u))

/* who recorded a module_start (VstkState.order); macros, as the Makefile builds testkaux.c once per kind */
#define VSTK_ID_KMOD 1
#define VSTK_ID_FAIL 2
#define VSTK_ID_NORES 3
#define VSTK_ID_ORDER 4
#define VSTK_ID_ORPHAN 5
#define VSTK_ID_UMOD 10
#define VSTK_ID_UMOD_ALL 11
#define VSTK_ID_UMOD_OTHER 12

/* what the other modules report to testkmod (VstkState.reports) */
enum VstkReportKey
{
    VSTK_REPORT_EXPORT_HOOK = 0,  /* testkorder: its hook on testkmod's export vstk_kadd (the hook's uid) */
    VSTK_REPORT_IMPORT_HOOK = 1,  /* testkorder: its hook on testkmod's import of strnlen */
    VSTK_REPORT_UMOD_PID = 2,     /* testumod: the process it started in */
    VSTK_REPORT_UMOD_ALL_PID = 3, /* testumod_all: the process it started in */
    VSTK_REPORT_COUNT = 8,
};

#define VSTK_ORDER_MAX 16
#define VSTK_PATH_MAX 96

/* the kernel module's record, as vstk_get_state copies it to the caller */
typedef struct VstkState
{
    uint32_t size;
    uint32_t magic;
    uint32_t version;
    int32_t orderCount;
    int32_t order[VSTK_ORDER_MAX];
    int32_t reports[VSTK_REPORT_COUNT];
    /* module_start: a kernel memory block filled with a pattern; the pattern read back when the state is read */
    int32_t blockUid;
    int32_t blockPatternOk;
    /* module_start: a kernel thread started with two arguments; its exit status (0x1000 + their sum) */
    int32_t threadExitStatus;
    /* module_start: the worker thread that serves vstk_worker */
    int32_t workerUid;
    /* the framework's module lookups in the kernel when the state is read (0 found, < 0 the error) */
    int32_t lookupSelf;
    int32_t lookupOrder;
    int32_t lookupFail;
    int32_t lookupNoRes;
    int32_t lookupOrphan;
    /* the caller: its process id and title ID as the kernel sees them */
    int32_t callerPid;
    char callerTitleId[16];
    /* testkmod's own path, as the module manager keeps it (where the configuration named it) */
    int32_t pathResult;
    char path[VSTK_PATH_MAX];
} VstkState;

/* ------------------------------------------------------------------ VsTestKmod (syscalls) */

/* an answer made of the four arguments (VSTK_PING_ANSWER) */
int vstk_ping(int a, int b, int c, int d);
/* copies the record to user memory; returns its size, or < 0 (a size that is not sizeof(VstkState)) */
int vstk_get_state(VstkState *out, unsigned int size);
/* copies a user string into the kernel, answers "K:" + the string in upper case; returns the answer's length */
int vstk_echo(const char *in, char *out, unsigned int size);
/* calls testkmod's own export vstk_kadd(a, b) (another module hooked it) */
int vstk_call_kadd(int a, int b);
/* calls strnlen("vstest", 0x7E57) through testkmod's import (another module hooked it) */
int vstk_call_strnlen(void);
/* a function of testkmod answering 0x11, written over with code answering 0x22: (before << 8) | after */
int vstk_patch_code(void);
/* a word of testkmod's data injected over and released: (original << 16) | (injected << 8) | restored */
int vstk_inject_data(void);
/* hands x to the worker thread and waits for its answer (3 * x + 1) */
int vstk_worker(int x);
/* copies size bytes from a user address into the kernel: their sum, or < 0 when the address is not the caller's */
int vstk_read_user(const void *address, unsigned int size);
/* a user plugin's module_start (id) and what it reports */
int vstk_record_user(int id, int reportKey, int reportValue);

/* ------------------------------------------------------------------ VsTestKmodForKernel */

int vstk_kadd(int a, int b);
void vstk_record(int id);
void vstk_report(int key, int value);

/* ------------------------------------------------------------------ user plugins */

#define VSUM_LIB_NID 0x7E570010u
#define VSUM_ALL_LIB_NID 0x7E570011u
#define VSUM_OTHER_LIB_NID 0x7E570012u
#define VSUA_NID_VALUE 0x7E573011u

#define VSUM_ANSWER 0x55AA0010
#define VSUM_ALL_ANSWER 0x55AA0011
#define VSUM_OTHER_ANSWER 0x55AA0012

/* the plugin's record */
typedef struct VsumState
{
    uint32_t size;
    int32_t started;
    /* its hook on the main module's import of sceClibStrnlen (PFW_MAIN_MODULE) */
    int32_t importHookUid;
    /* its hook on testumod_all's export vsua_value */
    int32_t exportHookUid;
    /* its syscall into testkmod from module_start (the ping's answer) */
    int32_t kernelPing;
    /* the framework's user lookup of the main module (0 found, < 0 the error) and its name */
    int32_t mainLookup;
    char mainName[28];
} VsumState;

/* testumod.suprx (section of the test game's title ID): VsTestUmod */
int vsum_value(void);
int vsum_get_state(VsumState *out, unsigned int size);
/* testumod_all.suprx (section ALL): VsTestUmodAll; x + 0x100 (testumod hooks it: + 0x10000 more) */
int vsua_value(int x);
/* testumod_other.suprx (section of another title ID): VsTestUmodOther */
int vsuo_value(void);

#endif
