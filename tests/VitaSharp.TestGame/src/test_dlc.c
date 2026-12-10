/*
 * Additional content (DLC), as a game sees it. Area "dlc", run with the files area.
 *
 * On the console a DLC is a folder ux0:addcont/<title ID>/<16-character content name>/ (installed from a PKG or by the
 * shell's background download list) with its licence in ux0:license/addcont/<title ID>/<content name>/. The game opens
 * one with sceAppUtilDrmOpen (then reads addcont0:<name>/...) and closes it with sceAppUtilDrmClose; the newer
 * sceAppUtilAddcontMount mounts one content of a title at addcont1:. A game never downloads: it asks the shell
 * (sceAppUtilStoreBrowse opens the PS Store, sceAppUtilBgdlGetStatus counts the background download queue) and there is
 * no call to delete a DLC (the shell's content manager does that), so "deleted" here is the folder going away.
 *
 * Everything is synthetic: the check makes its own content folders under ux0:addcont/VSTEST001 (no real content, no
 * licence) and removes them at the end. A console where the app cannot write there (a safe homebrew) records SKIP.
 * The argument checks and error codes come from apputil.suprx 3.74; what the firmware answers for a content folder
 * with no licence is SCE_APPUTIL_ERROR_DRM_NO_ENTITLEMENT, which the emulator does not check yet (recorded as SKIP
 * with the value while it mounts anyway).
 */
#include <stdio.h>
#include <string.h>

#include <psp2/apputil.h>
#include <psp2/io/fcntl.h>
#include <psp2/io/stat.h>

#include "app.h"

#define AREA "dlc"
#define ADDCONT_ROOT "ux0:addcont"
#define TITLE_DIR ADDCONT_ROOT "/" VSTEST_TITLE_ID
#define DLC_LICENSED "VSTESTDLC0000001"
#define DLC_UNLICENSED "VSTESTDLC0000002"
#define DLC_LATE "VSTESTDLC0000003"
#define DLC_MISSING "VSTESTDLC0000009"
#define DLC_TEXT "VitaSharp synthetic DLC"

#define ERROR_PARAMETER 0x80100600u
#define ERROR_NOT_MOUNTED 0x80100604u
#define ERROR_ADDCONT_NOT_FOUND 0x80100606u
#define ERROR_DRM_NO_ENTITLEMENT 0x80100660u

/* VitaSDK has the stubs of these calls but no declarations (psp2/apputil.h stops at the store browse). */
typedef struct VsDrmAddcontId
{
    char data[17];
    char padding[3];
} VsDrmAddcontId;

int sceAppUtilDrmOpen(const VsDrmAddcontId *dirName, const SceAppUtilMountPoint *mountPoint);
int sceAppUtilDrmClose(const VsDrmAddcontId *dirName, const SceAppUtilMountPoint *mountPoint);
int sceAppUtilAddcontMount(const char *titleId, const char *addcontId);
int sceAppUtilAddcontUmount(void);

static void content_id(VsDrmAddcontId *id, const char *name)
{
    memset(id, 0, sizeof(*id));
    size_t length = strlen(name);
    if (length > sizeof(id->data) - 1)
    {
        length = sizeof(id->data) - 1;
    }
    memcpy(id->data, name, length);
}

static int drm_open(const char *name)
{
    VsDrmAddcontId id;
    content_id(&id, name);
    return sceAppUtilDrmOpen(&id, NULL);
}

static int drm_close(const char *name)
{
    VsDrmAddcontId id;
    content_id(&id, name);
    return sceAppUtilDrmClose(&id, NULL);
}

/* Makes ux0:addcont/VSTEST001/<name>/data.txt; returns the first failing result, else the bytes written. */
static int install_content(const char *name)
{
    char path[128];
    sceIoMkdir(ADDCONT_ROOT, 0777);
    sceIoMkdir(TITLE_DIR, 0777);
    snprintf(path, sizeof(path), "%s/%s", TITLE_DIR, name);
    int mkdirResult = sceIoMkdir(path, 0777);
    if (mkdirResult < 0 && (unsigned int)mkdirResult != 0x80010011u)
    {
        return mkdirResult;
    }
    snprintf(path, sizeof(path), "%s/%s/data.txt", TITLE_DIR, name);
    SceUID file = sceIoOpen(path, SCE_O_WRONLY | SCE_O_CREAT | SCE_O_TRUNC, 0777);
    if (file < 0)
    {
        return file;
    }
    int written = sceIoWrite(file, DLC_TEXT, (int)strlen(DLC_TEXT));
    sceIoClose(file);
    return written;
}

static void remove_content(const char *name)
{
    char path[128];
    snprintf(path, sizeof(path), "%s/%s/data.txt", TITLE_DIR, name);
    sceIoRemove(path);
    snprintf(path, sizeof(path), "%s/%s", TITLE_DIR, name);
    sceIoRmdir(path);
}

/* Reads <device><name>/data.txt; true when it holds the text install_content wrote. */
static bool read_content(const char *device, const char *name, int *result)
{
    char path[128];
    char text[64];
    memset(text, 0, sizeof(text));
    snprintf(path, sizeof(path), "%s%s%sdata.txt", device, name, name[0] != '\0' ? "/" : "");
    SceUID file = sceIoOpen(path, SCE_O_RDONLY, 0);
    if (file < 0)
    {
        *result = file;
        return false;
    }
    *result = sceIoRead(file, text, sizeof(text) - 1);
    sceIoClose(file);
    return strcmp(text, DLC_TEXT) == 0;
}

static void check_drm_open(void)
{
    int openResult = drm_open(DLC_LICENSED);
    result_check(AREA, "drm_open_installed", openResult == 0, "0x%08X", (unsigned int)openResult);
    int readResult = 0;
    bool readOk = read_content("addcont0:", DLC_LICENSED, &readResult);
    result_check(AREA, "drm_read_file", readOk, "res %d", readResult);
    int closeResult = drm_close(DLC_LICENSED);
    result_check(AREA, "drm_close", closeResult == 0, "0x%08X", (unsigned int)closeResult);

    int reopenResult = drm_open(DLC_LICENSED);
    bool rereadOk = read_content("addcont0:", DLC_LICENSED, &readResult);
    int recloseResult = drm_close(DLC_LICENSED);
    result_check(AREA, "drm_reopen", reopenResult == 0 && rereadOk && recloseResult == 0,
                 "open 0x%08X read %d close 0x%08X", (unsigned int)reopenResult, readResult,
                 (unsigned int)recloseResult);
}

/* SceAppMgr 3.74 keeps one entry per (mount point, content) for the process: opening what is open is 0x80010078, closing
 * what is not open is 0x80010002 (apputil.suprx turns it into 0x80100604). */
#define ERROR_ALREADY_OPEN 0x80010078u

static void check_drm_table(void)
{
    int firstOpen = drm_open(DLC_LICENSED);
    int secondOpen = drm_open(DLC_LICENSED);
    result_check(AREA, "drm_open_twice", firstOpen == 0 && (unsigned int)secondOpen == ERROR_ALREADY_OPEN,
                 "first 0x%08X second 0x%08X", (unsigned int)firstOpen, (unsigned int)secondOpen);
    int closeResult = drm_close(DLC_LICENSED);
    int reopenResult = drm_open(DLC_LICENSED);
    int finalClose = drm_close(DLC_LICENSED);
    result_check(AREA, "drm_close_then_open_again", closeResult == 0 && reopenResult == 0 && finalClose == 0,
                 "close 0x%08X open 0x%08X close 0x%08X", (unsigned int)closeResult, (unsigned int)reopenResult,
                 (unsigned int)finalClose);
    int notOpenClose = drm_close(DLC_LICENSED);
    result_check(AREA, "drm_close_without_open", (unsigned int)notOpenClose == ERROR_NOT_MOUNTED, "0x%08X",
                 (unsigned int)notOpenClose);
}

static void check_drm_errors(void)
{
    int missingResult = drm_open(DLC_MISSING);
    result_check(AREA, "drm_open_missing", missingResult < 0, "0x%08X", (unsigned int)missingResult);

    VsDrmAddcontId id;
    content_id(&id, "vstest_dlc");
    int badNameResult = sceAppUtilDrmOpen(&id, NULL);
    int nullResult = sceAppUtilDrmOpen(NULL, NULL);
    result_check(AREA, "drm_open_bad_name", (unsigned int)badNameResult == ERROR_PARAMETER &&
                 (unsigned int)nullResult == ERROR_PARAMETER, "name 0x%08X null 0x%08X",
                 (unsigned int)badNameResult, (unsigned int)nullResult);

    SceAppUtilMountPoint mountPoint;
    memset(&mountPoint, 0, sizeof(mountPoint));
    strncpy((char *)mountPoint.data, "app0:", sizeof(mountPoint.data) - 1);
    content_id(&id, DLC_LICENSED);
    int badMountResult = sceAppUtilDrmOpen(&id, &mountPoint);
    result_check(AREA, "drm_open_bad_mount_point", (unsigned int)badMountResult == ERROR_PARAMETER, "0x%08X",
                 (unsigned int)badMountResult);

    int installResult = install_content(DLC_UNLICENSED);
    int unlicensedResult = drm_open(DLC_UNLICENSED);
    if (unlicensedResult == 0)
    {
        drm_close(DLC_UNLICENSED);
        result_add(AREA, "drm_open_unlicensed", RESULT_SKIP,
                   "opened without a licence (console: 0x%08X; emulator has no DLC licence check yet)",
                   ERROR_DRM_NO_ENTITLEMENT);
    }
    else
    {
        result_check(AREA, "drm_open_unlicensed", (unsigned int)unlicensedResult == ERROR_DRM_NO_ENTITLEMENT,
                     "0x%08X (install %d)", (unsigned int)unlicensedResult, installResult);
    }
    remove_content(DLC_UNLICENSED);
}

/* A content folder that appears while the game runs (a finished download) opens at once; one that goes away (the
 * shell deleted it) no longer opens. */
static void check_install_and_delete(void)
{
    int lateBefore = drm_open(DLC_LATE);
    int installResult = install_content(DLC_LATE);
    int lateAfter = drm_open(DLC_LATE);
    int readResult = 0;
    bool readOk = lateAfter == 0 && read_content("addcont0:", DLC_LATE, &readResult);
    if (lateAfter == 0)
    {
        drm_close(DLC_LATE);
    }
    result_check(AREA, "installed_while_running", lateBefore < 0 && installResult > 0 && lateAfter == 0 && readOk,
                 "before 0x%08X after 0x%08X read %d", (unsigned int)lateBefore, (unsigned int)lateAfter, readResult);

    remove_content(DLC_LATE);
    int deletedResult = drm_open(DLC_LATE);
    result_check(AREA, "deleted_no_longer_opens", deletedResult < 0, "0x%08X", (unsigned int)deletedResult);
}

static void check_addcont_mount(void)
{
    /* apputil reads 16 bytes of title ID (the bytes after it must be zero) and 32 of content ID: whole buffers */
    char title[16];
    char content[32];
    memset(title, 0, sizeof(title));
    memset(content, 0, sizeof(content));
    memcpy(content, DLC_MISSING, strlen(DLC_MISSING));
    /* the title ID must be four capitals and five digits: the test game's own "VSTEST001" is refused */
    memcpy(title, VSTEST_TITLE_ID, strlen(VSTEST_TITLE_ID));
    int badTitleResult = sceAppUtilAddcontMount(title, content);
    int nullResult = sceAppUtilAddcontMount(NULL, content);
    result_check(AREA, "addcont_mount_bad_title", (unsigned int)badTitleResult == ERROR_PARAMETER &&
                 (unsigned int)nullResult == ERROR_PARAMETER, "title 0x%08X null 0x%08X",
                 (unsigned int)badTitleResult, (unsigned int)nullResult);
    memset(title, 0, sizeof(title));
    memcpy(title, "VSDL00001", 9);
    int missingResult = sceAppUtilAddcontMount(title, content);
    result_check(AREA, "addcont_mount_missing", missingResult < 0, "0x%08X (emulator 0x%08X)",
                 (unsigned int)missingResult, ERROR_ADDCONT_NOT_FOUND);
    int umountResult = sceAppUtilAddcontUmount();
    result_check(AREA, "addcont_umount_none", (unsigned int)umountResult == ERROR_NOT_MOUNTED, "0x%08X",
                 (unsigned int)umountResult);
}

/* What a game calls to get more content: the shell's download queue and the store. Without a network the queue is
 * empty; the store itself is not opened here (on a console it leaves the app for the PS Store). */
static void check_download_request(void)
{
    SceAppUtilBgdlStatus status;
    memset(&status, 0, sizeof(status));
    status.type = 1;
    status.addcontNumReady = 0xAAAAAAAAu;
    status.addcontNumNotReady = 0xAAAAAAAAu;
    int statusResult = sceAppUtilBgdlGetStatus(&status);
    result_check(AREA, "bgdl_status_empty", statusResult == 0 && status.type == 1 && status.addcontNumReady == 0 &&
                 status.addcontNumNotReady == 0, "res 0x%08X type %u ready %u not ready %u",
                 (unsigned int)statusResult, status.type, status.addcontNumReady, status.addcontNumNotReady);

    memset(&status, 0, sizeof(status));
    status.type = 2;
    int badTypeResult = sceAppUtilBgdlGetStatus(&status);
    int nullResult = sceAppUtilBgdlGetStatus(NULL);
    result_check(AREA, "bgdl_status_bad_args", (unsigned int)badTypeResult == ERROR_PARAMETER &&
                 (unsigned int)nullResult == ERROR_PARAMETER, "type 2 0x%08X null 0x%08X",
                 (unsigned int)badTypeResult, (unsigned int)nullResult);

    SceAppUtilStoreBrowseParam browse;
    memset(&browse, 0, sizeof(browse));
    browse.type = 6;
    browse.id = DLC_LICENSED;
    int badBrowseType = sceAppUtilStoreBrowse(&browse);
    int nullBrowse = sceAppUtilStoreBrowse(NULL);
    result_check(AREA, "store_browse_bad_args", (unsigned int)badBrowseType == ERROR_PARAMETER &&
                 (unsigned int)nullBrowse == ERROR_PARAMETER, "type 6 0x%08X null 0x%08X",
                 (unsigned int)badBrowseType, (unsigned int)nullBrowse);
}

void test_dlc_run(void)
{
    results_clear_area(AREA);
    app_show_progress("Files and saves", "additional content (DLC) ...");
    remove_content(DLC_LICENSED);
    remove_content(DLC_UNLICENSED);
    remove_content(DLC_LATE);

    check_addcont_mount();
    check_download_request();

    int installResult = install_content(DLC_LICENSED);
    if (installResult <= 0)
    {
        result_add(AREA, "fixture", RESULT_SKIP, "cannot write %s (0x%08X): the content checks need it", TITLE_DIR,
                   (unsigned int)installResult);
        return;
    }
    result_add(AREA, "fixture", RESULT_OK, "%s/%s", TITLE_DIR, DLC_LICENSED);
    check_drm_open();
    check_drm_errors();
    check_drm_table();
    check_install_and_delete();
    remove_content(DLC_LICENSED);
    sceIoRmdir(TITLE_DIR);
}
