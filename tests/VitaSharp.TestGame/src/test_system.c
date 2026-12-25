/*
 * System: RTC and calendar helpers, system parameters (language, enter button, time zone, date format), power and
 * battery, display refresh, memory, network presence (no traffic), PSP ad hoc PTP with no ad hoc network, the
 * system-only registry syscalls and shader compiler module refused to a game, Near without a shell, SceNpBasic's
 * friend list contract, the store's empty store check signed out, the message library (sysmodule 0x26), and the
 * message and IME dialogs.
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <psp2/appmgr.h>
#include <psp2/apputil.h>
#include <psp2/common_dialog.h>
#include <psp2/display.h>
#include <psp2/io/devctl.h>
#include <psp2/io/fcntl.h>
#include <psp2/io/stat.h>
#include <psp2/ime_dialog.h>
#include <psp2/kernel/sysmem.h>
#include <psp2/kernel/threadmgr.h>
#include <psp2/message_dialog.h>
#include <psp2/net/net.h>
#include <psp2/net/netctl.h>
#include <psp2/pspnet_adhoc.h>
#include <psp2/power.h>
#include <psp2/pvf.h>
#include <psp2/rtc.h>
#include <psp2/sysmodule.h>
#include <psp2/udcd.h>

#include "app.h"
#include "gfx.h"

#define AREA "system"
#define NET_MEMORY_SIZE (256 * 1024)
#define MEMORY_PROBE_SIZE (1024 * 1024)
#define DEFAULT_ARM_CLOCK_MHZ 333
#define NET_ERROR_BUSY 0x80410110
#define NETCTL_ERROR_NOT_TERMINATED 0x80412102
#define NETCTL_ERROR_NOT_CONNECTED 0x80412108
#define INTERFACE_RECORD_SIZE 0x140

/* VitaSDK ships the stubs of these two (libSceAppMgr_stub) but no declarations. */
int sceAppMgrSuspendUntilActivated(void);
int sceAppMgrEnableCoredumpForTest(void);
int sceAppMgrAppDataMountById(int id, const char *titleid, const char *mount_point);
int sceAppMgrAppDataMount(int id, const char *mount_point);
int sceAppMgrUmount(const char *mount_point);
int _sceAppMgrTrophyMount(int id, SceUID pid, char *mount_point);

/* libnet's interface lookup (stubs/firmware_stubs.yml): index, 0x140-byte record, 1. */
int SceNetInternal_235DE96C(int index, void *entry, int count);

static uint8_t g_netMemory[NET_MEMORY_SIZE];
static SceWChar16 g_imeBuffer[SCE_IME_DIALOG_MAX_TEXT_LENGTH + 1];

static void check_rtc(void)
{
    SceDateTime now;
    memset(&now, 0, sizeof(now));
    int clockResult = sceRtcGetCurrentClockLocalTime(&now);
    bool sane = clockResult >= 0 && now.year >= 2020 && now.year < 2100 && now.month >= 1 && now.month <= 12 &&
                now.day >= 1 && now.day <= 31 && now.hour < 24 && now.minute < 60 && now.second < 60;
    result_check(AREA, "rtc_local_time", sane, "%04d-%02d-%02d %02d:%02d:%02d", now.year, now.month, now.day,
                 now.hour, now.minute, now.second);

    /* the tick moves with the process clock across a 20 ms delay: never less than the delay, and by what the process
     * clock moved (both are the console's clocks; how long the delay took on the host does not matter) */
    SceRtcTick firstTick;
    SceRtcTick secondTick;
    sceRtcGetCurrentTick(&firstTick);
    uint64_t processFirst = time_now_us();
    sceKernelDelayThread(20000);
    sceRtcGetCurrentTick(&secondTick);
    uint64_t processDelta = time_now_us() - processFirst;
    uint64_t tickDelta = secondTick.tick - firstTick.tick;
    int64_t tickDrift = (int64_t)tickDelta - (int64_t)processDelta;
    result_check(AREA, "rtc_tick_advances", tickDelta >= 20000 && tickDrift > -2000 && tickDrift < 2000,
                 "%llu us in a 20 ms delay, process clock %llu us", (unsigned long long)tickDelta,
                 (unsigned long long)processDelta);
    unsigned int resolution = sceRtcGetTickResolution();
    result_check(AREA, "rtc_tick_resolution", resolution == 1000000, "%u", resolution);

    result_check(AREA, "rtc_leap_year", sceRtcIsLeapYear(2024) == 1 && sceRtcIsLeapYear(2100) == 0 &&
                                            sceRtcIsLeapYear(2000) == 1,
                 "2024 %d 2100 %d 2000 %d", sceRtcIsLeapYear(2024), sceRtcIsLeapYear(2100), sceRtcIsLeapYear(2000));
    int daysFebruary = sceRtcGetDaysInMonth(2024, 2);
    result_check(AREA, "rtc_days_in_month", daysFebruary == 29 && sceRtcGetDaysInMonth(2023, 2) == 28, "%d",
                 daysFebruary);
    int dayOfWeek = sceRtcGetDayOfWeek(2024, 1, 1);
    result_check(AREA, "rtc_day_of_week", dayOfWeek == 1, "2024-01-01 -> %d (1 = Monday)", dayOfWeek);

    SceDateTime fixed;
    memset(&fixed, 0, sizeof(fixed));
    fixed.year = 2024;
    fixed.month = 2;
    fixed.day = 29;
    fixed.hour = 12;
    SceRtcTick fixedTick;
    int toTick = sceRtcGetTick(&fixed, &fixedTick);
    SceDateTime back;
    memset(&back, 0, sizeof(back));
    int fromTick = sceRtcSetTick(&back, &fixedTick);
    result_check(AREA, "rtc_tick_round_trip", toTick >= 0 && fromTick >= 0 && back.year == 2024 && back.month == 2 &&
                                                  back.day == 29 && back.hour == 12,
                 "%04d-%02d-%02d %02d", back.year, back.month, back.day, back.hour);
}

static void check_system_params(void)
{
    int language = -1;
    int languageResult = sceAppUtilSystemParamGetInt(SCE_SYSTEM_PARAM_ID_LANG, &language);
    result_check(AREA, "param_language", languageResult >= 0 && language >= 0 && language <= 19, "%d", language);
    int enterButton = -1;
    int enterResult = sceAppUtilSystemParamGetInt(SCE_SYSTEM_PARAM_ID_ENTER_BUTTON, &enterButton);
    result_check(AREA, "param_enter_button", enterResult >= 0 && (enterButton == 0 || enterButton == 1),
                 "%d (0 circle, 1 cross)", enterButton);
    int dateFormat = -1;
    int dateResult = sceAppUtilSystemParamGetInt(SCE_SYSTEM_PARAM_ID_DATE_FORMAT, &dateFormat);
    result_check(AREA, "param_date_format", dateResult >= 0 && dateFormat >= 0 && dateFormat <= 2, "%d", dateFormat);
    int timeFormat = -1;
    int timeResult = sceAppUtilSystemParamGetInt(SCE_SYSTEM_PARAM_ID_TIME_FORMAT, &timeFormat);
    result_check(AREA, "param_time_format", timeResult >= 0 && (timeFormat == 0 || timeFormat == 1), "%d",
                 timeFormat);
    int timeZone = 0;
    int zoneResult = sceAppUtilSystemParamGetInt(SCE_SYSTEM_PARAM_ID_TIME_ZONE, &timeZone);
    result_check(AREA, "param_time_zone", zoneResult >= 0 && timeZone >= -720 && timeZone <= 840,
                 "%d minutes", timeZone);
    int daylight = -1;
    int daylightResult = sceAppUtilSystemParamGetInt(SCE_SYSTEM_PARAM_ID_DAYLIGHT_SAVINGS, &daylight);
    result_check(AREA, "param_daylight_savings", daylightResult >= 0 && (daylight == 0 || daylight == 1), "%d",
                 daylight);
    char userName[SCE_SYSTEM_PARAM_USERNAME_MAXSIZE];
    memset(userName, 0, sizeof(userName));
    int nameResult = sceAppUtilSystemParamGetString(SCE_SYSTEM_PARAM_ID_USERNAME, (SceChar8 *)userName,
                                                    sizeof(userName));
    /* The name itself is not written to the results (it is personal data); only its length. */
    result_check(AREA, "param_username", nameResult >= 0 && userName[0] != '\0', "length %d",
                 (int)strlen(userName));
}

/*
 * The power callbacks (ScePower 3.74): a registration notifies the callback at once with the state bits a game may
 * see (battery / power online; never a button or suspend bit); registering it again is 0x802B0001, a UID that is not
 * a callback 0xC00280A1, unregistering one that is not registered 0x802B0002.
 */
#define POWER_ALREADY_REGISTERED ((int)0x802B0001)
#define POWER_NOT_REGISTERED ((int)0x802B0002)
#define POWER_NOT_A_CALLBACK ((int)0xC00280A1)
#define POWER_GAME_MASK 0x00361180
#define POWER_BATTERY_ONLINE 0x00000100

static volatile int g_powerCalls;
static volatile int g_powerInfo;

static int power_callback(int notifyId, int notifyCount, int powerInfo, void *common)
{
    (void)notifyId;
    (void)notifyCount;
    (void)common;
    g_powerCalls++;
    g_powerInfo = powerInfo;
    return 0;
}

static void check_power_callback(void)
{
    g_powerCalls = 0;
    g_powerInfo = 0;
    SceUID callback = sceKernelCreateCallback("vstest_power", 0, power_callback, NULL);
    int registered = scePowerRegisterCallback(callback);
    int again = scePowerRegisterCallback(callback);
    sceKernelCheckCallback();
    int calls = g_powerCalls;
    int info = g_powerInfo;
    int unregistered = scePowerUnregisterCallback(callback);
    int unregisteredAgain = scePowerUnregisterCallback(callback);
    int notCallback = scePowerRegisterCallback(0x7FFF0001);
    result_check(AREA, "power_callback_register", callback > 0 && registered == 0 && again == POWER_ALREADY_REGISTERED,
                 "0x%08X, again 0x%08X", (unsigned int)registered, (unsigned int)again);
    result_check(AREA, "power_callback_notified_at_once",
                 calls == 1 && (info & ~POWER_GAME_MASK) == 0 && (info & POWER_BATTERY_ONLINE) != 0, "%d calls, 0x%08X",
                 calls, (unsigned int)info);
    result_check(AREA, "power_callback_unregister",
                 unregistered == 0 && unregisteredAgain == POWER_NOT_REGISTERED && notCallback == POWER_NOT_A_CALLBACK,
                 "0x%08X, again 0x%08X, not a callback 0x%08X", (unsigned int)unregistered, (unsigned int)unregisteredAgain,
                 (unsigned int)notCallback);
    if (callback > 0)
    {
        sceKernelDeleteCallback(callback);
    }
}

static void check_power(void)
{
    /* the percentage is the remaining capacity over the full one (a console without a battery reports 0 for both) */
    int percent = scePowerGetBatteryLifePercent();
    int remain = scePowerGetBatteryRemainCapacity();
    int full = scePowerGetBatteryFullCapacity();
    int expectedPercent = full > 0 ? remain * 100 / full : -1;
    if (full > 0)
    {
        result_check(AREA, "battery_percent",
                     percent >= 0 && percent <= 100 && percent >= expectedPercent - 1 && percent <= expectedPercent + 1,
                     "%d%% (%d of %d mAh)", percent, remain, full);
    }
    else
    {
        result_add(AREA, "battery_percent", RESULT_SKIP, "%d%% (no battery capacity: %d of %d)", percent, remain, full);
    }
    int charging = scePowerIsBatteryCharging();
    int online = scePowerIsPowerOnline();
    result_check(AREA, "battery_charging_flags", (charging == 0 || charging == 1) && (online == 0 || online == 1),
                 "charging %d online %d", charging, online);
    int lifeTime = scePowerGetBatteryLifeTime();
    result_add(AREA, "battery_life_time", lifeTime >= 0 ? RESULT_OK : RESULT_SKIP, "%d min", lifeTime);
    int temperature = scePowerGetBatteryTemp();
    int voltage = scePowerGetBatteryVolt();
    result_add(AREA, "battery_temp_volt", (temperature > 0 && voltage > 0) ? RESULT_OK : RESULT_SKIP,
               "temp %d volt %d mV", temperature, voltage);
    /* nothing in the test game sets the clocks: the CPU runs at the system's default for applications */
    int armClock = scePowerGetArmClockFrequency();
    result_check(AREA, "clock_arm", armClock == DEFAULT_ARM_CLOCK_MHZ, "%d MHz (want %d)", armClock,
                 DEFAULT_ARM_CLOCK_MHZ);
    int busClock = scePowerGetBusClockFrequency();
    int gpuClock = scePowerGetGpuClockFrequency();
    result_check(AREA, "clock_bus_gpu", busClock > 0 && gpuClock > 0, "bus %d gpu %d MHz", busClock, gpuClock);
}

/* Reads the vcount together with the process time it belongs to: the pair is kept only when no preemption came
 * between the two clock reads (both within 1 ms), so a busy machine delays the reading but never skews it. */
static void read_vcount_with_time(int *vcount, uint64_t *timeUs)
{
    for (int attempt = 0; attempt < 1000; attempt++)
    {
        uint64_t before = time_now_us();
        int value = sceDisplayGetVcount();
        uint64_t after = time_now_us();
        *vcount = value;
        *timeUs = before + (after - before) / 2;
        if (after - before < 1000)
        {
            return;
        }
    }
}

/* game scenario (Wipeout 2048; the suite's GameScenarios.FlipCallbackVcountPacingTests): a display queue callback
 * waits for the next vblank by polling sceDisplayGetVcount with no wait. Each polling wait ends when the vcount moves;
 * on the console the polls run at the CPU's speed, so the change is seen on the vblank itself: some wait ends on the
 * very next vblank (a busy machine only makes waits late, so the loop goes on, up to 300 waits, until it sees one).
 * Paced in large debts instead, every wait saw the vcount jump by 8 (7.5 fps). */
static void check_vcount_polling(void)
{
    int previous = sceDisplayGetVcount();
    uint64_t lineUp = time_now_us();
    while (sceDisplayGetVcount() == previous && time_now_us() - lineUp < 1000000)
    {
    }
    previous = sceDisplayGetVcount();
    int waits = 0;
    int nextVblankWaits = 0;
    int lateWaits = 0;
    int stuckWaits = 0;
    uint64_t totalPolls = 0;
    while (waits < 10 || (nextVblankWaits == 0 && waits < 300))
    {
        int vcount = previous;
        uint64_t waitStart = time_now_us();
        while (vcount == previous && time_now_us() - waitStart < 1000000)
        {
            vcount = sceDisplayGetVcount();
            totalPolls++;
        }
        if (vcount - previous == 1)
        {
            nextVblankWaits++;
        }
        else if (vcount == previous)
        {
            stuckWaits++;
        }
        else
        {
            lateWaits++;
        }
        previous = vcount;
        waits++;
    }
    result_check(AREA, "display_vcount_poll_next_vblank", nextVblankWaits > 0 && stuckWaits == 0,
                 "%d polling waits, %d on the next vblank, %d later, %d with no vblank in 1 s, %llu polls a wait", waits,
                 nextVblankWaits, lateWaits, stuckWaits, (unsigned long long)(totalPolls / (uint64_t)waits));
}

static void check_display_and_memory(void)
{
    float refreshRate = 0.0f;
    int rateResult = sceDisplayGetRefreshRate(&refreshRate);
    result_check(AREA, "display_refresh_rate", rateResult >= 0 && refreshRate > 59.0f && refreshRate < 61.0f,
                 "%.3f Hz", (double)refreshRate);
    /* 30 vblank waits, checked in the console's own clocks (vcount and process time) by contracts that hold however
     * busy the machine is: every wait returns on a new vblank (the vcount always moves); a wait ends on the first
     * vblank after the call, so some wait returns on the very next one (a wait that always waits two vblanks is the
     * bug; a busy machine only makes waits late, as a starved thread on the console would, so the loop goes on, up
     * to 300 waits, until it sees one); and the process time over the waits matches the vblanks seen at 59.94 Hz
     * within one vblank, both clocks read as unpreempted pairs. How many waits came late is reported. */
    int vcountStart = 0;
    uint64_t start = 0;
    read_vcount_with_time(&vcountStart, &start);
    int previousVcount = vcountStart;
    int waits = 0;
    int nextVblankWaits = 0;
    int stalledWaits = 0;
    while (waits < 30 || (nextVblankWaits == 0 && waits < 300))
    {
        sceDisplayWaitVblankStart();
        int vcount = sceDisplayGetVcount();
        if (vcount - previousVcount == 1)
        {
            nextVblankWaits++;
        }
        else if (vcount - previousVcount < 1)
        {
            stalledWaits++;
        }
        previousVcount = vcount;
        waits++;
    }
    int vcountEnd = 0;
    uint64_t end = 0;
    read_vcount_with_time(&vcountEnd, &end);
    uint64_t elapsed = end - start;
    int vcountDelta = vcountEnd - vcountStart;
    int64_t expectedUs = (int64_t)vcountDelta * 1000000 * 1001 / 60000;
    int64_t driftUs = (int64_t)elapsed - expectedUs;
    bool clocksAgree = driftUs > -(16683 + 1000) && driftUs < 16683 + 1000;
    result_check(AREA, "display_vblank_30", stalledWaits == 0 && nextVblankWaits > 0 && clocksAgree,
                 "%d waits, vcount +%d, %d next-vblank, %d stalled, %llu ms (%+lld ms off)", waits, vcountDelta,
                 nextVblankWaits, stalledWaits, (unsigned long long)(elapsed / 1000), (long long)(driftUs / 1000));

    SceKernelFreeMemorySizeInfo memoryInfo;
    memset(&memoryInfo, 0, sizeof(memoryInfo));
    memoryInfo.size = sizeof(memoryInfo);
    int memoryResult = sceKernelGetFreeMemorySize(&memoryInfo);
    /* a 1 MB user block takes at least 1 MB from the free user memory, and freeing it gives it back */
    SceUID probe = sceKernelAllocMemBlock("vstest_memprobe", SCE_KERNEL_MEMBLOCK_TYPE_USER_RW, MEMORY_PROBE_SIZE, NULL);
    SceKernelFreeMemorySizeInfo withBlock;
    memset(&withBlock, 0, sizeof(withBlock));
    withBlock.size = sizeof(withBlock);
    sceKernelGetFreeMemorySize(&withBlock);
    if (probe >= 0)
    {
        sceKernelFreeMemBlock(probe);
    }
    SceKernelFreeMemorySizeInfo afterFree;
    memset(&afterFree, 0, sizeof(afterFree));
    afterFree.size = sizeof(afterFree);
    sceKernelGetFreeMemorySize(&afterFree);
    bool accounted = probe >= 0 && memoryInfo.size_user - withBlock.size_user >= MEMORY_PROBE_SIZE &&
                     afterFree.size_user == memoryInfo.size_user;
    result_check(AREA, "free_memory", memoryResult >= 0 && memoryInfo.size_user > 0 && accounted,
                 "user %d KB, %d KB with a 1 MB block, %d KB after freeing it; cdram %d KB", memoryInfo.size_user / 1024,
                 withBlock.size_user / 1024, afterFree.size_user / 1024, memoryInfo.size_cdram / 1024);
    int model = sceKernelGetModel();
    result_check(AREA, "kernel_model", model == 0x10000 || model == 0x20000, "0x%X", (unsigned int)model);
}

/*
 * PSP ad hoc PTP with no ad hoc network (sceNet up, no group joined): a socket opens, a non-blocking connect finds
 * nobody (WOULD_BLOCK, nothing to resend to), a send on it before any connection is NOT_CONNECTED, and it closes.
 */
static void check_adhoc_ptp_no_medium(void)
{
    int loadResult = sceSysmoduleLoadModule(SCE_SYSMODULE_PSPNET_ADHOC);
    int initResult = sceNetAdhocInit();
    SceNetEtherAddr own;
    memset(&own, 0, sizeof(own));
    sceNetGetMacAddress(&own, 0);
    SceNetEtherAddr peer = {{0x00, 0x1F, 0xA7, 0x12, 0x34, 0x56}};
    int ptpSocket = sceNetAdhocPtpOpen(&own, 0, &peer, 0x30A, 0x2000, 50000, 10, 0);
    int connectResult = sceNetAdhocPtpConnect(ptpSocket, 0, SCE_NET_ADHOC_F_NONBLOCK);
    char data[16] = "ad hoc";
    int length = (int)sizeof(data);
    int sendResult = sceNetAdhocPtpSend(ptpSocket, data, &length, 0, SCE_NET_ADHOC_F_NONBLOCK);
    int closeResult = sceNetAdhocPtpClose(ptpSocket, 0);
    sceNetAdhocTerm();
    result_check(AREA, "adhoc_ptp_no_medium",
                 loadResult >= 0 && initResult == 0 && ptpSocket > 0 &&
                     connectResult == (int)SCE_ERROR_NET_ADHOC_WOULD_BLOCK &&
                     sendResult == (int)SCE_ERROR_NET_ADHOC_NOT_CONNECTED && closeResult == 0,
                 "load 0x%08X, init 0x%08X, open %d, connect 0x%08X, send 0x%08X, close 0x%08X",
                 (unsigned int)loadResult, (unsigned int)initResult, ptpSocket, (unsigned int)connectResult,
                 (unsigned int)sendResult, (unsigned int)closeResult);
}

/*
 * The console's address is known with or without a connection; the IP configuration only with one. libnet's interface
 * lookup always has lo0 and never eth0 on a handheld. wlan0 is reported: a console always has it, VitaSharp only with
 * the host's network (--net=real), so a run with the network off must keep saying 0.
 */
static void check_network_interfaces(int state)
{
    static uint8_t entry[INTERFACE_RECORD_SIZE];
    SceNetCtlInfo info;
    memset(&info, 0, sizeof(info));
    int addressResult = sceNetCtlInetGetInfo(SCE_NETCTL_INFO_GET_IP_ADDRESS, &info);
    bool addressOk = state == 0 ? addressResult == (int)NETCTL_ERROR_NOT_CONNECTED : true;
    result_check(AREA, "netctl_ip_only_when_connected", addressOk, "state %d, 0x%08X", state,
                 (unsigned int)addressResult);
    int loopback = SceNetInternal_235DE96C(0, entry, 1);
    bool isLoopback = loopback == 1 && strcmp((const char *)entry, "lo0") == 0;
    int ethernet = SceNetInternal_235DE96C(1, entry, 1);
    int wireless = SceNetInternal_235DE96C(4, entry, 1);
    result_check(AREA, "net_interfaces", isLoopback && ethernet == 0 && (wireless == 0 || wireless == 1),
                 "lo0 %d, eth0 %d, wlan0 %d", loopback, ethernet, wireless);
}

static void check_network(void)
{
    int loadResult = sceSysmoduleLoadModule(SCE_SYSMODULE_NET);
    result_check(AREA, "net_module_load", loadResult >= 0, "0x%08X", (unsigned int)loadResult);
    SceNetInitParam initParam;
    initParam.memory = g_netMemory;
    initParam.size = NET_MEMORY_SIZE;
    initParam.flags = 0;
    int netInit = sceNetInit(&initParam);
    /* initialised (or already, by the system): a second init is refused as busy, so the stack is really up */
    int netAgain = sceNetInit(&initParam);
    result_check(AREA, "net_init", (netInit >= 0 || netInit == (int)NET_ERROR_BUSY) && netAgain == (int)NET_ERROR_BUSY,
                 "0x%08X, again 0x%08X", (unsigned int)netInit, (unsigned int)netAgain);
    int ctlInit = sceNetCtlInit();
    int ctlAgain = sceNetCtlInit();
    result_check(AREA, "netctl_init",
                 (ctlInit >= 0 || ctlInit == (int)NETCTL_ERROR_NOT_TERMINATED) &&
                     ctlAgain == (int)NETCTL_ERROR_NOT_TERMINATED,
                 "0x%08X, again 0x%08X", (unsigned int)ctlInit, (unsigned int)ctlAgain);
    int state = -1;
    int stateResult = sceNetCtlInetGetState(&state);
    /* Any state is fine (no network is needed); the call must answer with a known one. */
    result_check(AREA, "netctl_inet_state", stateResult >= 0 && state >= 0 && state <= 3, "state %d", state);
    check_network_interfaces(state);
    check_adhoc_ptp_no_medium();
    sceNetCtlTerm();
    sceNetTerm();
}

static int message_dialog_status(void)
{
    return sceMsgDialogGetStatus();
}

static void check_message_dialog(void)
{
    SceMsgDialogUserMessageParam userMessage;
    memset(&userMessage, 0, sizeof(userMessage));
    userMessage.buttonType = SCE_MSG_DIALOG_BUTTON_TYPE_OK;
    userMessage.msg = (const SceChar8 *)"VitaSharp test game: message dialog check. Press OK.";
    SceMsgDialogParam param;
    sceMsgDialogParamInit(&param);
    param.mode = SCE_MSG_DIALOG_MODE_USER_MSG;
    param.userMsgParam = &userMessage;
    int initResult = sceMsgDialogInit(&param);
    result_check(AREA, "msg_dialog_init", initResult >= 0, "0x%08X", (unsigned int)initResult);
    if (initResult < 0)
    {
        return;
    }
    int status = app_run_dialog("System", message_dialog_status, 30);
    result_check(AREA, "msg_dialog_finished", status == SCE_COMMON_DIALOG_STATUS_FINISHED, "status %d", status);
    SceMsgDialogResult dialogResult;
    memset(&dialogResult, 0, sizeof(dialogResult));
    int getResult = sceMsgDialogGetResult(&dialogResult);
    result_check(AREA, "msg_dialog_result", getResult >= 0 && dialogResult.buttonId == SCE_MSG_DIALOG_BUTTON_ID_OK,
                 "res 0x%08X result %d button %d", (unsigned int)getResult, dialogResult.result,
                 dialogResult.buttonId);
    if (status == SCE_COMMON_DIALOG_STATUS_RUNNING)
    {
        sceMsgDialogAbort();
        app_run_dialog("System", message_dialog_status, 5);
    }
    int termResult = sceMsgDialogTerm();
    result_check(AREA, "msg_dialog_term", termResult >= 0, "0x%08X", (unsigned int)termResult);
}

static int ime_dialog_status(void)
{
    return sceImeDialogGetStatus();
}

static void check_ime_dialog(void)
{
    static const char *initialText = "VitaSharp";
    static SceWChar16 initialWide[16];
    static SceWChar16 title[32];
    const char *titleText = "VitaSharp test: IME dialog";
    for (int index = 0; index < 15 && initialText[index] != '\0'; index++)
    {
        initialWide[index] = (SceWChar16)initialText[index];
    }
    for (int index = 0; index < 31 && titleText[index] != '\0'; index++)
    {
        title[index] = (SceWChar16)titleText[index];
    }
    memset(g_imeBuffer, 0, sizeof(g_imeBuffer));

    SceImeDialogParam param;
    sceImeDialogParamInit(&param);
    param.supportedLanguages = 0;
    param.languagesForced = SCE_FALSE;
    param.type = SCE_IME_TYPE_DEFAULT;
    param.option = 0;
    param.textBoxMode = SCE_IME_DIALOG_TEXTBOX_MODE_DEFAULT;
    param.title = title;
    param.maxTextLength = 32;
    param.initialText = initialWide;
    param.inputTextBuffer = g_imeBuffer;
    int initResult = sceImeDialogInit(&param);
    result_check(AREA, "ime_dialog_init", initResult >= 0, "0x%08X", (unsigned int)initResult);
    if (initResult < 0)
    {
        return;
    }
    int status = app_run_dialog("System", ime_dialog_status, 60);
    result_check(AREA, "ime_dialog_finished", status == SCE_COMMON_DIALOG_STATUS_FINISHED, "status %d", status);
    SceImeDialogResult dialogResult;
    memset(&dialogResult, 0, sizeof(dialogResult));
    int getResult = sceImeDialogGetResult(&dialogResult);
    char narrow[40];
    int length = 0;
    while (length < 39 && g_imeBuffer[length] != 0)
    {
        narrow[length] = g_imeBuffer[length] < 128 ? (char)g_imeBuffer[length] : '?';
        length++;
    }
    narrow[length] = '\0';
    result_check(AREA, "ime_dialog_result", getResult >= 0 && length > 0, "res 0x%08X button %d text \"%s\"",
                 (unsigned int)getResult, dialogResult.button, narrow);
    if (status == SCE_COMMON_DIALOG_STATUS_RUNNING)
    {
        sceImeDialogAbort();
        app_run_dialog("System", ime_dialog_status, 5);
    }
    int termResult = sceImeDialogTerm();
    result_check(AREA, "ime_dialog_term", termResult >= 0, "0x%08X", (unsigned int)termResult);
}

/*
 * The SceRegMgr registry syscalls (version, callbacks) answer only system programs: a homebrew, a game program for
 * the access control manager, gets 0x80010058 from each, before its arguments are looked at. The prototypes are the
 * VitaSDK NID database's names (SceRegistryMgr module, SceRegMgr library).
 */
#define REGMGR_NOT_SYSTEM_PROGRAM ((int)0x80010058)
int sceRegMgrGetRegVersion(void);
int sceRegMgrRegisterCallback(SceUID callback);
int sceRegMgrAddRegistryCallback(SceUID callback, const char *category);
int sceRegMgrStartCallback(SceUID callback);
int sceRegMgrStopCallback(SceUID callback);
int sceRegMgrUnregisterCallback(SceUID callback);

static int registry_callback(int notifyId, int notifyCount, int notifyArg, void *common)
{
    (void)notifyId;
    (void)notifyCount;
    (void)notifyArg;
    (void)common;
    return 0;
}

static void check_registry_system_only(void)
{
    int version = sceRegMgrGetRegVersion();
    result_check(AREA, "regmgr_version_system_only", version == REGMGR_NOT_SYSTEM_PROGRAM, "0x%08X",
                 (unsigned int)version);
    SceUID callback = sceKernelCreateCallback("vstest_regmgr", 0, registry_callback, NULL);
    int registered = sceRegMgrRegisterCallback(callback);
    int added = sceRegMgrAddRegistryCallback(callback, "/CONFIG/SYSTEM/");
    int started = sceRegMgrStartCallback(callback);
    int stopped = sceRegMgrStopCallback(callback);
    int unregistered = sceRegMgrUnregisterCallback(callback);
    bool refused = registered == REGMGR_NOT_SYSTEM_PROGRAM && added == REGMGR_NOT_SYSTEM_PROGRAM &&
                   started == REGMGR_NOT_SYSTEM_PROGRAM && stopped == REGMGR_NOT_SYSTEM_PROGRAM &&
                   unregistered == REGMGR_NOT_SYSTEM_PROGRAM;
    result_check(AREA, "regmgr_callbacks_system_only", callback > 0 && refused,
                 "register 0x%08X add 0x%08X start 0x%08X stop 0x%08X unregister 0x%08X", (unsigned int)registered,
                 (unsigned int)added, (unsigned int)started, (unsigned int)stopped, (unsigned int)unregistered);
    if (callback > 0)
    {
        sceKernelDeleteCallback(callback);
    }
}

/*
 * The registry reset, backup and restore (SceRegistryMgr 3.74) are system-only too: a game gets 0x80010058 before
 * the path or level is looked at. The arguments are harmless even if a console answered differently: a category
 * with no keys, a backup into this app's own data folder and a restore from a file that does not exist.
 */
int sceRegMgrResetRegistryLv(const char *category, int level);
int sceRegMgrDbBackup(const char *path, int level);
int sceRegMgrDbRestore(const char *path);

static void check_registry_reset_backup_system_only(void)
{
    int reset = sceRegMgrResetRegistryLv("/CONFIG/VSTEST/", 0x10);
    int backup = sceRegMgrDbBackup(VSTEST_DATA_DIR "/registry_backup.reg", 99);
    int restore = sceRegMgrDbRestore(VSTEST_DATA_DIR "/registry_missing.reg");
    bool refused = reset == REGMGR_NOT_SYSTEM_PROGRAM && backup == REGMGR_NOT_SYSTEM_PROGRAM &&
                   restore == REGMGR_NOT_SYSTEM_PROGRAM;
    result_check(AREA, "regmgr_reset_backup_restore_system_only", refused, "reset 0x%08X backup 0x%08X restore 0x%08X",
                 (unsigned int)reset, (unsigned int)backup, (unsigned int)restore);
}

/*
 * SceAVConfig's HDMI calls (the PS TV's output settings) are system-only: a game gets 0x80010058 before the pointer,
 * the size or the model is looked at (SceAVConfig 3.74). The monitor information a system program reads after the
 * resolution is applied is the neighbour that must not leak to a game. The prototypes are the VitaSDK NID database's
 * names (SceAVConfig library).
 */
#define AVCONFIG_NOT_SYSTEM_PROGRAM ((int)0x80010058)
int sceAVConfigHdmiGetMonitorInfo(void *info);
int sceAVConfigHdmiSetResolution(int resolution, int mode);

static void check_avconfig_hdmi_system_only(void)
{
    SceUInt32 info[16];
    memset(info, 0, sizeof(info));
    info[0] = sizeof(info);
    int resolution = sceAVConfigHdmiSetResolution(0x8600, 1);
    int monitor = sceAVConfigHdmiGetMonitorInfo(info);
    bool untouched = info[0] == sizeof(info) && info[1] == 0 && info[7] == 0 && info[9] == 0 && info[11] == 0;
    result_check(AREA, "avconfig_hdmi_monitor_info_refused_to_game",
                 resolution == AVCONFIG_NOT_SYSTEM_PROGRAM && monitor == AVCONFIG_NOT_SYSTEM_PROGRAM && untouched,
                 "set resolution 0x%08X monitor info 0x%08X block %s", (unsigned int)resolution, (unsigned int)monitor,
                 untouched ? "untouched" : "written");
}

/*
 * The system's shader compiler module (sysmodule 0x3E, libshacccg) is for system and PlayStation Mobile programs:
 * a game's sceSysmoduleLoadModule is refused (0xC05A1000), which is why homebrew loads its own copy by path. The
 * PSM runtime passes the same check through its authority ID.
 */
#define SYSMODULE_SHACCCG 0x3E
#define SYSMODULE_NOT_PERMITTED ((int)0xC05A1000)

static void check_psm_only_module(void)
{
    int loaded = sceSysmoduleLoadModule(SYSMODULE_SHACCCG);
    result_check(AREA, "sysmodule_shacccg_refused", loaded == SYSMODULE_NOT_PERMITTED, "0x%08X", (unsigned int)loaded);
    if (loaded >= 0)
    {
        sceSysmoduleUnloadModule(SYSMODULE_SHACCCG);
    }
}

/*
 * SceAppMgr calls kept for system programs: this app is a safe homebrew (the game class on a real console too), so
 * the kernel refuses them before touching its application slot.
 */
static void check_appmgr(void)
{
    int suspendResult = sceAppMgrSuspendUntilActivated();
    result_check(AREA, "appmgr_suspend_until_activated_refused", suspendResult == (int)0x8080201F, "0x%08X",
                 (unsigned int)suspendResult);
    int coredumpResult = sceAppMgrEnableCoredumpForTest();
    result_check(AREA, "appmgr_enable_coredump_for_test_refused", coredumpResult == (int)0x8080201F, "0x%08X",
                 (unsigned int)coredumpResult);

    /*
     * The PSM data mounts (106 content, 107 data) are for PSM and system programs: FW 3.74 appmgr asks
     * ksceSblACMgrIsPSMProgram and ksceSblACMgrIsSystemProgram about the caller before it reads the arguments, so this
     * game gets 0x80800009 with a valid PSM title ID and mount point, and with none.
     */
    char mountPoint[16];
    memset(mountPoint, 0, sizeof(mountPoint));
    int contentResult = sceAppMgrAppDataMountById(106, "NPXS10001", mountPoint);
    int dataResult = sceAppMgrAppDataMountById(107, "NPXS10001", mountPoint);
    result_check(AREA, "appmgr_psm_mounts_refused",
                 contentResult == (int)0x80800009 && dataResult == (int)0x80800009 && mountPoint[0] == 0,
                 "106 0x%08X 107 0x%08X mount '%s'", (unsigned int)contentResult, (unsigned int)dataResult, mountPoint);
    int noArgumentsResult = sceAppMgrAppDataMountById(106, NULL, NULL);
    result_check(AREA, "appmgr_psm_mount_caller_checked_first", noArgumentsResult == (int)0x80800009, "0x%08X",
                 (unsigned int)noArgumentsResult);

    /*
     * FW 3.74 appmgr asks who calls before the arguments for the other mounts too: 110 (ux0:appmeta) is the shell's (and
     * one service's), 302 (the user's trophy file) the shell's alone, so this program gets 0x80800009, even without a
     * mount point; 100 (the photo folder) has no such rule and still mounts for anyone.
     */
    char shellMount[16];
    memset(shellMount, 0, sizeof(shellMount));
    int appMetaResult = sceAppMgrAppDataMountById(110, "NPXS10001", shellMount);
    int trophyResult = _sceAppMgrTrophyMount(302, 0, shellMount);
    int appMetaNoArgumentsResult = sceAppMgrAppDataMountById(110, NULL, NULL);
    result_check(AREA, "appmgr_shell_mounts_refused",
                 appMetaResult == (int)0x80800009 && trophyResult == (int)0x80800009 &&
                     appMetaNoArgumentsResult == (int)0x80800009 && shellMount[0] == 0,
                 "110 0x%08X 302 0x%08X 110 no arguments 0x%08X mount '%s'", (unsigned int)appMetaResult,
                 (unsigned int)trophyResult, (unsigned int)appMetaNoArgumentsResult, shellMount);
    char photoMount[16];
    memset(photoMount, 0, sizeof(photoMount));
    int photoResult = sceAppMgrAppDataMount(100, photoMount);
    int photoUmountResult = photoResult == 0 ? sceAppMgrUmount(photoMount) : -1;
    result_check(AREA, "appmgr_game_mount_still_mounts", photoResult == 0 && photoMount[0] != 0 && photoUmountResult == 0,
                 "100 0x%08X mount '%s' umount 0x%08X", (unsigned int)photoResult, photoMount,
                 (unsigned int)photoUmountResult);

    /*
     * 112 (ux0:book) is asked ksceSblACMgrIsNonGameProgram about the caller before anything else: a game is not a non-game
     * program, so it gets 0x80800009 and the mount point stays untouched, while the photo mount above (100) still works.
     */
    char bookMount[16];
    memset(bookMount, 0, sizeof(bookMount));
    int bookResult = sceAppMgrAppDataMount(112, bookMount);
    result_check(AREA, "appmgr_book_mount_refused_for_game", bookResult == (int)0x80800009 && bookMount[0] == 0,
                 "112 0x%08X mount '%s'", (unsigned int)bookResult, bookMount);

    /*
     * The memory card's space as a game gets it: the drive's numbers, at most the largest memory card (64 GiB), the same
     * through sceAppMgrGetDevInfo and the file system's devctl 0x3001 (u64 capacity, u64 free). Only the system software
     * is given a capacity that counts the card's own files as used; a game keeps these numbers on any drive size.
     */
    uint64_t cardCapacity = 0;
    uint64_t cardFree = 0;
    int devInfoResult = sceAppMgrGetDevInfo("ux0:", &cardCapacity, &cardFree);
    uint64_t devctlInfo[3];
    memset(devctlInfo, 0, sizeof(devctlInfo));
    int devctlResult = sceIoDevctl("ux0:", 0x3001, NULL, 0, devctlInfo, sizeof(devctlInfo));
    const uint64_t largestCard = 64ULL << 30;
    result_check(AREA, "appmgr_dev_info_game_numbers",
                 devInfoResult == 0 && devctlResult == 0 && cardCapacity > 0 && cardCapacity <= largestCard &&
                     cardFree <= cardCapacity && devctlInfo[0] == cardCapacity && devctlInfo[1] == cardFree,
                 "0x%08X 0x%08X capacity %llu free %llu devctl %llu %llu", (unsigned int)devInfoResult,
                 (unsigned int)devctlResult, (unsigned long long)cardCapacity, (unsigned long long)cardFree,
                 (unsigned long long)devctlInfo[0], (unsigned long long)devctlInfo[1]);

    /*
     * A game that writes a file and asks again gets the same kind of numbers: the drive's capacity, unchanged, and a free
     * space within it. Only the system software's questions count the card's files (after a change, again); a game never
     * pays for a count, and its writes keep none.
     */
    int writtenBytes = -1;
    SceUID probe = sceIoOpen(VSTEST_DATA_DIR "/devinfo_probe.bin", SCE_O_WRONLY | SCE_O_CREAT | SCE_O_TRUNC, 0666);
    if (probe >= 0)
    {
        writtenBytes = sceIoWrite(probe, "probe", 5);
        sceIoClose(probe);
    }

    uint64_t afterInfo[3];
    memset(afterInfo, 0, sizeof(afterInfo));
    int afterResult = sceIoDevctl("ux0:", 0x3001, NULL, 0, afterInfo, sizeof(afterInfo));
    sceIoRemove(VSTEST_DATA_DIR "/devinfo_probe.bin");
    result_check(AREA, "appmgr_dev_info_game_after_write",
                 writtenBytes == 5 && afterResult == 0 && afterInfo[0] == devctlInfo[0] && afterInfo[1] <= afterInfo[0],
                 "write %d devctl 0x%08X capacity %llu free %llu (before %llu)", writtenBytes, (unsigned int)afterResult,
                 (unsigned long long)afterInfo[0], (unsigned long long)afterInfo[1], (unsigned long long)devctlInfo[0]);
}

/*
 * The application cache mount (sceAppMgrWorkDirMountById 205, what apputil's cache0: mount calls from inside a game).
 * SceAppMgr 3.74 checks the title's form, then mounts ux0:cache/<the calling process's title>: asked with another
 * title, this app still gets its own cache. A file written through the mount shows up under ux0:cache/VSTEST001 and
 * not under the title asked.
 */
#define CACHE_OTHER_TITLE "ABCD12345"

static void check_appmgr_cache_mount(void)
{
    char cacheMount[16];
    memset(cacheMount, 0, sizeof(cacheMount));
    int mountResult = sceAppMgrWorkDirMountById(205, CACHE_OTHER_TITLE, cacheMount);
    int writeResult = -1;
    if (mountResult == 0)
    {
        char probePath[48];
        snprintf(probePath, sizeof(probePath), "%sappmgr_cache_probe.txt", cacheMount);
        SceUID probe = sceIoOpen(probePath, SCE_O_WRONLY | SCE_O_CREAT | SCE_O_TRUNC, 0666);
        if (probe >= 0)
        {
            writeResult = sceIoWrite(probe, "own", 3);
            sceIoClose(probe);
        }
    }

    SceIoStat ownStat;
    SceIoStat otherStat;
    int ownResult = sceIoGetstat("ux0:cache/" VSTEST_TITLE_ID "/appmgr_cache_probe.txt", &ownStat);
    int otherResult = sceIoGetstat("ux0:cache/" CACHE_OTHER_TITLE "/appmgr_cache_probe.txt", &otherStat);
    sceIoRemove("ux0:cache/" VSTEST_TITLE_ID "/appmgr_cache_probe.txt");
    int umountResult = mountResult == 0 ? sceAppMgrUmount(cacheMount) : -1;
    result_check(AREA, "appmgr_cache_mount_own_title",
                 mountResult == 0 && writeResult == 3 && ownResult >= 0 && otherResult < 0 && umountResult == 0,
                 "205 0x%08X mount '%s' write %d own 0x%08X other 0x%08X umount 0x%08X", (unsigned int)mountResult,
                 cacheMount, writeResult, (unsigned int)ownResult, (unsigned int)otherResult,
                 (unsigned int)umountResult);
}

/*
 * Launch requests by URI. SceAppMgr 3.74 (0x8100dda0) queues the URI on a new application entry with the
 * SceAppMgrLaunchParam's +0x10 callback, which it notifies with 0 when the launched application takes the parameter and
 * with 0x8080201B when the entry goes away with the parameter still queued (0x810121fc). A scheme nothing handles
 * never starts anything, so its entry is discarded: the call answers 0 and the callback runs once with 0x8080201B (the
 * PSM runtime waits for exactly that after settings_dlg:recover_psm_license). Without a parameter, or with -1 as its
 * callback, there is nothing to notify.
 */
#define URI_ENTRY_DISCARDED ((int)0x8080201B)
#define URI_UNHANDLED "vstest-unhandled:check"

typedef struct UriLaunchParam
{
    SceSize size;
    unsigned int flags;
    SceUID unused8;
    SceUID startCallback;
    SceUID parameterCallback;
    SceUID unused14;
    unsigned int reserved[10];
} UriLaunchParam;

/* VitaSDK ships the stub of this one (libSceAppMgr_stub) but no declaration. */
int sceAppMgrLaunchAppByUri2(const char *uri, UriLaunchParam *param);

static volatile int g_uriCalls;
static volatile int g_uriArgument;

static int uri_callback(int notifyId, int notifyCount, int notifyArg, void *common)
{
    (void)notifyId;
    (void)notifyCount;
    (void)common;
    g_uriCalls++;
    g_uriArgument = notifyArg;
    return 0;
}

static void fill_uri_param(UriLaunchParam *param, SceUID callback)
{
    memset(param, 0, sizeof(*param));
    param->size = sizeof(*param);
    param->flags = 0x60000;
    param->unused8 = -1;
    param->startCallback = -1;
    param->parameterCallback = callback;
    param->unused14 = -1;
}

static void check_appmgr_launch_by_uri(void)
{
    g_uriCalls = 0;
    g_uriArgument = 0;
    SceUID callback = sceKernelCreateCallback("vstest_uri", 0, uri_callback, NULL);

    int plain = sceAppMgrLaunchAppByUri(0x20000, URI_UNHANDLED);
    UriLaunchParam param;
    fill_uri_param(&param, -1);
    int noCallback = sceAppMgrLaunchAppByUri2(URI_UNHANDLED, &param);
    sceKernelCheckCallback();
    int callsWithout = g_uriCalls;
    result_check(AREA, "appmgr_uri_without_callback_notifies_nothing", plain == 0 && noCallback == 0 && callsWithout == 0,
                 "plain 0x%08X, callback -1 0x%08X, %d calls", (unsigned int)plain, (unsigned int)noCallback,
                 callsWithout);

    fill_uri_param(&param, callback);
    int withCallback = sceAppMgrLaunchAppByUri2(URI_UNHANDLED, &param);
    sceKernelCheckCallback();
    result_check(AREA, "appmgr_uri_callback_told_entry_discarded",
                 callback > 0 && withCallback == 0 && g_uriCalls == 1 && g_uriArgument == URI_ENTRY_DISCARDED,
                 "0x%08X, %d calls, argument 0x%08X", (unsigned int)withCallback, g_uriCalls,
                 (unsigned int)g_uriArgument);
    if (callback > 0)
    {
        sceKernelDeleteCallback(callback);
    }
}

/*
 * The MagicGate video (os0:kd/mgvideo.skprx) and Marlin (os0:kd/marlin_hci.skprx) syscalls check a capability bit of
 * the caller first (0x81 and 0x80, SceSblACMgr): a game, as this safe homebrew is, gets 0x80010058 from each. The
 * calls are ones that change nothing even where a console answered differently (an open with three zeros and its
 * release, the Marlin mutex taken and given back, a key kind check, a key object whose handle is released, a state
 * read). VitaSDK has no stubs for these libraries: stubs/firmware_stubs.yml names them by NID.
 */
#define CAPABILITY_REFUSED ((int)0x80010058)
int SceMgVideo_C62CA5A7(int first, int second, int third);
int SceMgVideo_8A803FB4(int handle);
int SceMgVideo_D6EE7B53(int handle);
int SceMarlinHci_4406594F(void);
int SceMarlinHci_457F6683(void);
int SceMarlinHci_E8A352C2(int kind);
int SceMarlinHci_C3E201D5(int kind, SceUID *handle);
int SceMarlinHci_A626EBBC(SceUID handle);

static void check_mgvideo_refused(void)
{
    int opened = SceMgVideo_C62CA5A7(0, 0, 0);
    int released = SceMgVideo_8A803FB4(0);
    if (opened >= 0)
    {
        SceMgVideo_D6EE7B53(opened);
    }
    bool refused = opened == CAPABILITY_REFUSED && released == CAPABILITY_REFUSED;
    result_check(AREA, "mgvideo_refused_to_a_game", refused, "open 0x%08X release 0x%08X", (unsigned int)opened,
                 (unsigned int)released);
}

static void check_marlin_refused(void)
{
    int locked = SceMarlinHci_4406594F();
    int unlocked = SceMarlinHci_457F6683();
    int kind = SceMarlinHci_E8A352C2(0);
    SceUID handle = 0;
    int made = SceMarlinHci_C3E201D5(0, &handle);
    int state = SceMarlinHci_A626EBBC(handle);
    bool refused = locked == CAPABILITY_REFUSED && unlocked == CAPABILITY_REFUSED && kind == CAPABILITY_REFUSED &&
                   made == CAPABILITY_REFUSED && state == CAPABILITY_REFUSED && handle == 0;
    result_check(AREA, "marlin_refused_to_a_game", refused,
                 "lock 0x%08X unlock 0x%08X kind 0x%08X make 0x%08X handle 0x%08X state 0x%08X", (unsigned int)locked,
                 (unsigned int)unlocked, (unsigned int)kind, (unsigned int)made, (unsigned int)handle,
                 (unsigned int)state);
}

/*
 * The game card slot's block device (sdstor0:gcd-lp-ign-entire, what a storage driver mounts when an SD card sits in
 * the slot through an adapter): this run has no image in the slot (VITASHARP_GAMECARD_IMAGE unset), so a game's open
 * of it reaches no device. The emulator's image-backed slot is covered by SdstorBlockDeviceTests; a game process
 * never opens sdstor0: on the console (only kernel storage drivers do), so the test game checks that the default
 * stays as it was.
 */
static void check_gamecard_slot_without_image(void)
{
    SceUID slot = sceIoOpen("sdstor0:gcd-lp-ign-entire", SCE_O_RDONLY, 0);
    result_check(AREA, "sdstor_gcd_not_found_without_image", slot < 0, "0x%08X", (unsigned int)slot);
    if (slot >= 0)
    {
        sceIoClose(slot);
    }
}

/*
 * Near (sysmodule 0x2B, libSceNearUtil). On the console the module asks the shell for "nearutil:", which starts the
 * background application NPXS10032, and talks to its IPMI service "NearUtilService"; that service only reads and writes
 * a database of the console, so without Sony's Near server Initialize succeeds and nobody was met and no gift was found.
 * This run has no shell: the emulator answers those same results (with the shell the firmware's own client and
 * service answer instead, when that service already runs). VitaSDK ships the stubs (libSceNearUtil_stub) but no
 * declarations.
 */
#define SYSMODULE_NEAR_UTIL 0x2B
#define NEAR_WORK_SIZE (256 * 1024)

typedef struct NearCommunicationId
{
    char data[9];
    char terminator;
    unsigned char number;
    char padding;
} NearCommunicationId;

typedef struct NearWorkMemory
{
    void *buffer;
    unsigned int size;
} NearWorkMemory;

int sceNearInitialize(const NearCommunicationId *commId, const NearWorkMemory *memory, unsigned int version);
int sceNearFinalize(const NearCommunicationId *commId);
int sceNearGetNeighbors(unsigned int *count, void **list);
int sceNearGetDiscoveredGifts(unsigned int *count, void **list);

static uint8_t g_nearWork[NEAR_WORK_SIZE];
static uint8_t g_nearEntries[5][0x200];
/* the lists are arrays of pointers to the entries the call fills */
static void *g_nearList[5] = {g_nearEntries[0], g_nearEntries[1], g_nearEntries[2], g_nearEntries[3],
                              g_nearEntries[4]};

static void check_near(void)
{
    int loaded = sceSysmoduleLoadModule(SYSMODULE_NEAR_UTIL);
    NearCommunicationId commId;
    memset(&commId, 0, sizeof(commId));
    memcpy(commId.data, "NPWR01234", 9);
    NearWorkMemory memory = {g_nearWork, NEAR_WORK_SIZE};
    int initialized = sceNearInitialize(&commId, &memory, 1);
    result_check(AREA, "near_initialize_without_shell", loaded == 0 && initialized == 0, "load 0x%08X initialize 0x%08X",
                 (unsigned int)loaded, (unsigned int)initialized);
    unsigned int neighbors = 5;
    unsigned int gifts = 5;
    int neighborResult = sceNearGetNeighbors(&neighbors, g_nearList);
    int giftResult = sceNearGetDiscoveredGifts(&gifts, g_nearList);
    result_check(AREA, "near_counts_zero_without_shell",
                 neighborResult == 0 && giftResult == 0 && neighbors == 0 && gifts == 0,
                 "neighbors 0x%08X count %u gifts 0x%08X count %u", (unsigned int)neighborResult, neighbors,
                 (unsigned int)giftResult, gifts);
    if (initialized == 0)
    {
        sceNearFinalize(&commId);
    }
}

/* SceNpBasic (np_basic.suprx: a SceIpmi client of the system's NP service) */
int sceNpBasicInit(void *option);
int sceNpBasicTerm(void);
int sceNpBasicGetFriendListEntryCount(unsigned int *count);
int sceNpBasicGetFriendListEntries(unsigned int start, void *entries, unsigned int num, unsigned int *retrieved);

#define NP_BASIC_ERROR_INVALID_ARGUMENT 0x80551D02
#define NP_BASIC_ERROR_NOT_INITIALIZED 0x80551D04
#define NP_BASIC_ERROR_ALREADY_INITIALIZED 0x80551D05
#define NP_ID_SIZE 0x24

static uint8_t g_npFriendEntries[4][NP_ID_SIZE];

/*
 * FW 3.74 np_basic keeps one "initialised" byte: before sceNpBasicInit the friend list is 0x80551D04, a second init
 * 0x80551D05, a start past 99 0x80551D02, after sceNpBasicTerm 0x80551D04 again. Initialised, the list of a console
 * without friends is empty (count 0), as the emulated NP service answers.
 */
static void check_np_basic_friend_list(void)
{
    sceSysmoduleLoadModule(SCE_SYSMODULE_NP_BASIC);
    unsigned int count = 0xFFFFFFFF;
    unsigned int retrieved = 0xFFFFFFFF;
    int beforeInit = sceNpBasicGetFriendListEntryCount(&count);
    int init = sceNpBasicInit(NULL);
    int secondInit = sceNpBasicInit(NULL);
    int countResult = sceNpBasicGetFriendListEntryCount(&count);
    int pastLast = sceNpBasicGetFriendListEntries(100, g_npFriendEntries, 4, &retrieved);
    int term = sceNpBasicTerm();
    unsigned int countAfterTerm = 0xFFFFFFFF;
    int afterTerm = sceNpBasicGetFriendListEntryCount(&countAfterTerm);
    result_check(AREA, "npbasic_friend_list_contract",
                 beforeInit == (int)NP_BASIC_ERROR_NOT_INITIALIZED && init == 0 &&
                     secondInit == (int)NP_BASIC_ERROR_ALREADY_INITIALIZED && countResult == 0 && count == 0 &&
                     pastLast == (int)NP_BASIC_ERROR_INVALID_ARGUMENT && retrieved == 0xFFFFFFFF && term == 0 &&
                     afterTerm == (int)NP_BASIC_ERROR_NOT_INITIALIZED,
                 "before init 0x%08X, init 0x%08X, again 0x%08X, count 0x%08X (%u), start 100 0x%08X, term 0x%08X, "
                 "after term 0x%08X",
                 (unsigned int)beforeInit, (unsigned int)init, (unsigned int)secondInit, (unsigned int)countResult, count,
                 (unsigned int)pastLast, (unsigned int)term, (unsigned int)afterTerm);
}

/*
 * The empty store check of the in-game store (sysmodule 0x18, libSceNpCommerce2). np_commerce2.suprx checks the type
 * (1 category, 2 product) and every pointer and the size first (0x80550F03), then asks the store; a category without
 * items writes *isEmpty = 1. This run is signed out (the default PSN setting): the store request fails with
 * SCE_NP_ERROR_SIGNED_OUT and *isEmpty is left alone; the stop is always 0. VitaSDK ships the stubs
 * (libSceNpCommerce2_stub) but no declarations.
 */
#define SYSMODULE_NP_COMMERCE2 0x18
#define NP_ERROR_SIGNED_OUT 0x80550006
#define NP_COMMERCE2_ERROR_INVALID_ARGUMENT 0x80550F03
#define STORE_CHECK_BUFFER_SIZE 0x1000

int sceNpCommerce2StartEmptyStoreCheck(int type, const char *categoryId, void *buffer, unsigned int size, int *isEmpty);
int sceNpCommerce2StopEmptyStoreCheck(void);

static uint8_t g_storeCheckBuffer[STORE_CHECK_BUFFER_SIZE];

static void check_commerce2_empty_store(void)
{
    int loaded = sceSysmoduleLoadModule(SYSMODULE_NP_COMMERCE2);
    int isEmpty = 0x55;
    int signedOut = sceNpCommerce2StartEmptyStoreCheck(1, "CATEGORY", g_storeCheckBuffer, STORE_CHECK_BUFFER_SIZE, &isEmpty);
    int badType = sceNpCommerce2StartEmptyStoreCheck(3, "CATEGORY", g_storeCheckBuffer, STORE_CHECK_BUFFER_SIZE, &isEmpty);
    int noResult = sceNpCommerce2StartEmptyStoreCheck(2, "CATEGORY", g_storeCheckBuffer, STORE_CHECK_BUFFER_SIZE, NULL);
    int stopped = sceNpCommerce2StopEmptyStoreCheck();
    result_check(AREA, "commerce2_empty_store_check_signed_out",
                 loaded == 0 && signedOut == (int)NP_ERROR_SIGNED_OUT && badType == (int)NP_COMMERCE2_ERROR_INVALID_ARGUMENT &&
                     noResult == (int)NP_COMMERCE2_ERROR_INVALID_ARGUMENT && stopped == 0 && isEmpty == 0x55,
                 "load 0x%08X check 0x%08X type3 0x%08X null 0x%08X stop 0x%08X isEmpty 0x%X", (unsigned int)loaded,
                 (unsigned int)signedOut, (unsigned int)badType, (unsigned int)noResult, (unsigned int)stopped,
                 (unsigned int)isEmpty);
}

/* np_manager's account requests (stubs/firmware_stubs.yml). The system software makes the first two: whether the console
 * has an account, and its sign-in id (0x44 bytes), password (0x24) and account id. The third is a game's. */
int SceNpManager_B24FC028(int *isBound);
int SceNpManager_DDF30B0E(char *signInId, char *password, uint64_t *accountId);
int sceNpManagerGetNpId(void *npId);

#define NP_SIGN_IN_ID_SIZE 0x44
#define NP_PASSWORD_SIZE 0x24

/*
 * This run is signed out (the default PSN setting): no account, so the account's records are empty with no error (an
 * error makes the shell delete its trophy data), and the neighbour, the NpId a game asks for, is refused as always. The
 * signed-in answers are covered by PsnAccountTests.
 */
static void check_np_account_signed_out(void)
{
    static const char empty[NP_SIGN_IN_ID_SIZE];
    char signInId[NP_SIGN_IN_ID_SIZE];
    char password[NP_PASSWORD_SIZE];
    uint8_t npId[NP_ID_SIZE];
    int isBound = 0x55;
    uint64_t accountId = 0x55;
    memset(signInId, 0x55, sizeof(signInId));
    memset(password, 0x55, sizeof(password));
    memset(npId, 0, sizeof(npId));
    int loaded = sceSysmoduleLoadModule(SCE_SYSMODULE_NP_BASIC); /* np_manager comes with it */
    int bound = SceNpManager_B24FC028(&isBound);
    int record = SceNpManager_DDF30B0E(signInId, password, &accountId);
    bool isEmpty = memcmp(signInId, empty, sizeof(signInId)) == 0 && memcmp(password, empty, sizeof(password)) == 0;
    int npIdResult = sceNpManagerGetNpId(npId);
    result_check(AREA, "np_account_signed_out",
                 bound == 0 && isBound == 0 && record == 0 && isEmpty && accountId == 0 &&
                     npIdResult == (int)NP_ERROR_SIGNED_OUT,
                 "load 0x%08X bound 0x%08X (%d) record 0x%08X %s NpId 0x%08X", (unsigned int)loaded, (unsigned int)bound,
                 isBound, (unsigned int)record, isEmpty && accountId == 0 ? "empty" : "not empty", (unsigned int)npIdResult);
}

/* SceNpMessage (sysmodule 0x26, libSceNpMessage_stub): no public header; Init and Term take nothing. */
int sceNpMessageInit(void);
int sceNpMessageTerm(void);

#define SYSMODULE_NP_MESSAGE 0x0026
#define NP_MESSAGE_ERROR_NOT_INITIALIZED 0x80551E02
#define NP_MESSAGE_ERROR_NO_COMMUNICATION_ID 0x80551E08

/* The message library: without the firmware VitaSharp answers in HLE (Init and Term 0). The firmware's np_message
 * (on the console, or VitaSharp with the firmware installed) refuses a program without NP_COMMUNICATION_ID in its
 * param.sfo, as this test game is, with 0x80551E08, and Term then finds nothing to end (0x80551E02). */
static void check_np_message(void)
{
    int loaded = sceSysmoduleLoadModule(SYSMODULE_NP_MESSAGE);
    int initialized = sceNpMessageInit();
    int terminated = sceNpMessageTerm();
    int hle = initialized == 0 && terminated == 0;
    int firmware = (unsigned int)initialized == NP_MESSAGE_ERROR_NO_COMMUNICATION_ID
                   && (unsigned int)terminated == NP_MESSAGE_ERROR_NOT_INITIALIZED;
    result_check(AREA, "npmessage_init_hle_without_firmware", loaded == 0 && (hle || firmware),
                 "load 0x%08X init 0x%08X term 0x%08X (%s)", (unsigned int)loaded, (unsigned int)initialized,
                 (unsigned int)terminated, hle ? "HLE" : firmware ? "firmware module" : "neither");
}

/*
 * The USB device side (SceUdcd). A game never sees a USB cable: on the console sceUdcdGetDeviceState asks the access
 * control manager and refuses a game (0x80010058); the emulator answers "cable unplugged". Either way the cable bits
 * (+8, 0x20 = connected, what the system's MTP service reads) never say connected to a game, also when the emulator's
 * USB host for the system's Content Manager (VITASHARP_USB_HOST) is plugged in.
 */
static void check_udcd_state_for_game(void)
{
    SceUdcdDeviceState state;
    memset(&state, 0, sizeof(state));
    int result = sceUdcdGetDeviceState(&state);
    unsigned int cable = (unsigned int)state.cable;
    bool unplugged = result < 0 || (cable & 0x30) != 0x20;
    result_check(AREA, "udcd_state_cable_unplugged_for_game", unplugged, "0x%08X state 0x%X cable 0x%X",
                 (unsigned int)result, (unsigned int)state.state, cable);
}

static ScePvfPointer pvf_alloc(ScePvfPointer userData, ScePvfU32 size)
{
    (void)userData;
    return malloc(size);
}

static ScePvfPointer pvf_realloc(ScePvfPointer userData, ScePvfPointer oldPointer, ScePvfU32 size)
{
    (void)userData;
    return realloc(oldPointer, size);
}

static void pvf_free(ScePvfPointer userData, ScePvfPointer pointer)
{
    (void)userData;
    free(pointer);
}

/*
 * The system fonts (ScePvf). A console always has them in sa0:, so opening jpn0 and ltn0 works and they have letters;
 * in the emulator without the font package a font of the host stands in for them.
 */
static void check_pvf_system_fonts(void)
{
    ScePvfInitRec init;
    memset(&init, 0, sizeof(init));
    init.maxNumFonts = 2;
    init.allocFunc = pvf_alloc;
    init.reallocFunc = pvf_realloc;
    init.freeFunc = pvf_free;
    ScePvfError error = 0;
    ScePvfLibId library = scePvfNewLib(&init, &error);
    result_check(AREA, "pvf_new_lib", library != 0 && error == 0, "0x%08X", (unsigned int)error);
    if (library == 0)
    {
        return;
    }
    static const struct
    {
        const char *name;
        int index;
        ScePvfCharCode letter;
    } fonts[] = { { "pvf_open_japanese", 0, 'A' }, { "pvf_open_latin", 4, 0xE7 } };
    for (size_t i = 0; i < ARRAY_COUNT(fonts); i++)
    {
        ScePvfFontId font = scePvfOpen(library, fonts[i].index, 0, &error);
        ScePvfIrect rect;
        memset(&rect, 0, sizeof(rect));
        bool letter = font != 0 && scePvfIsElement(font, fonts[i].letter) != 0
                      && scePvfGetCharImageRect(font, fonts[i].letter, &rect) == 0;
        result_check(AREA, fonts[i].name, letter && rect.width > 0 && rect.height > 0, "0x%08X letter %dx%d",
                     (unsigned int)error, (int)rect.width, (int)rect.height);
        if (font != 0)
        {
            scePvfClose(font);
        }
    }
    scePvfDoneLib(library);
}

void test_system_run(bool withDialogs)
{
    if (!withDialogs)
    {
        results_clear_area(AREA);
        app_show_progress("System", "clock, parameters, power, display, network ...");
        check_rtc();
        check_system_params();
        check_power();
        check_power_callback();
        check_display_and_memory();
        check_vcount_polling();
        check_network();
        check_registry_system_only();
        check_registry_reset_backup_system_only();
        check_avconfig_hdmi_system_only();
        check_psm_only_module();
        check_appmgr();
        check_appmgr_cache_mount();
        check_appmgr_launch_by_uri();
        check_mgvideo_refused();
        check_marlin_refused();
        check_near();
        check_gamecard_slot_without_image();
        check_np_basic_friend_list();
        check_commerce2_empty_store();
        check_np_account_signed_out();
        check_np_message();
        check_udcd_state_for_game();
        check_pvf_system_fonts();
        return;
    }
    app_show_progress("System", "message dialog ...");
    check_message_dialog();
    app_show_progress("System", "IME dialog ...");
    check_ime_dialog();
}
