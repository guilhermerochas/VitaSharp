/*
 * The plugin framework functions the test game's plugins call: the libraries a homebrew environment (and VitaSharp,
 * with its option "Enable Kernel Plugins") offers to plugins for module lookups, hooks and injections. Their import
 * stubs come from plugins/plugin_stubs.yml (library and function NIDs of the framework's published export table);
 * the names here are the test game's own. The calls and records follow the framework's published ABI.
 */
#ifndef VSTEST_PLUGIN_FRAMEWORK_H
#define VSTEST_PLUGIN_FRAMEWORK_H

#include <stdint.h>

/* any module NID (lookups by name only) */
#define PFW_IGNORE_MODULE_NID 0xFFFFFFFFu
/* the main module of the calling process (module name argument of a user hook) */
#define PFW_MAIN_MODULE ((const char *)0)

/* the framework's error when a module or function is not there */
#define PFW_ERROR_NOT_FOUND ((int)0x90010002)

/* a module's information (0x38 bytes) */
typedef struct PfwModuleInfo
{
    uint32_t size;
    int32_t modid;
    uint32_t moduleNid;
    char name[27];
    uint8_t padding;
    uintptr_t exportsStart;
    uintptr_t exportsEnd;
    uintptr_t importsStart;
    uintptr_t importsEnd;
} PfwModuleInfo;

/* the arguments of a user hook (0x14 bytes) */
typedef struct PfwHookArgs
{
    uint32_t size;
    const char *module;
    uint32_t libraryNid;
    uint32_t functionNid;
    const void *hookFunction;
} PfwHookArgs;

/* a hook's reference: the record (next, func, old) the hook continues through */
typedef uintptr_t PfwHookRef;

typedef struct PfwHookRecord
{
    uintptr_t next;
    void *func;
    void *old;
} PfwHookRecord;

/* calls the next hook on the same function, or the original function when this one is the last */
#define PFW_CONTINUE(type, ref, ...)                                                       \
    ({                                                                                     \
        PfwHookRecord *pfwCurrent = (PfwHookRecord *)(ref);                                \
        PfwHookRecord *pfwNext = (PfwHookRecord *)pfwCurrent->next;                        \
        (pfwNext == NULL) ? ((type(*)())pfwCurrent->old)(__VA_ARGS__)                      \
                          : ((type(*)())pfwNext->func)(__VA_ARGS__);                       \
    })

/* kernel */
int pfw_get_module_info_kernel(int pid, const char *name, PfwModuleInfo *info);
int pfw_hook_export_kernel(int pid, PfwHookRef *ref, const char *module, uint32_t libraryNid, uint32_t functionNid,
                           const void *hookFunction);
int pfw_hook_import_kernel(int pid, PfwHookRef *ref, const char *module, uint32_t libraryNid, uint32_t functionNid,
                           const void *hookFunction);
int pfw_hook_release_kernel(int uid, PfwHookRef ref);
int pfw_inject_abs_kernel(int pid, void *destination, const void *source, unsigned int size);
int pfw_inject_release_kernel(int uid);

/* user */
int pfw_get_module_info_user(const char *name, PfwModuleInfo *info);
int pfw_hook_export_user(PfwHookRef *ref, PfwHookArgs *args);
int pfw_hook_import_user(PfwHookRef *ref, PfwHookArgs *args);

#endif
