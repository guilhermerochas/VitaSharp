/*
 * Threads and sync: thread create/start/wait/exit status, semaphores, mutexes (normal, recursive, lightweight),
 * condition variables, event flags, message pipes, and timer accuracy (sceKernelDelayThread against the clock).
 */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <psp2/kernel/processmgr.h>
#include <psp2/kernel/threadmgr.h>
#include <psp2/rtc.h>
#include <psp2/sysmodule.h>

#include "app.h"

#define AREA "threads"
#define DEFAULT_PRIORITY 0x10000100
#define STACK_SIZE (16 * 1024)
#define COUNTER_LOOPS 20000
/* how long the counter threads may take, in guest time; on a timeout the threads are told to stop and waited for,
 * so none of them runs on into the next case (they did: a lightweight count of 44715 of 40000) */
#define COUNTER_WAIT_US 60000000
#define IDENTITY_PRIORITY 100
#define IDENTITY_CHANGED_PRIORITY 120
#define LOCK_TIMEOUT_US 10000
#define ERROR_WAIT_TIMEOUT 0x80028005
#define MSGPIPE_MODE_FULL 1
#define MSGPIPE_MESSAGES 32

typedef struct SharedCounter
{
    SceUID mutex;
    SceKernelLwMutexWork *lwMutex;
    volatile int value;
    volatile int stop; /* set after a timed-out wait: the counter threads leave their loop */
} SharedCounter;

static SharedCounter g_counter;
static SceKernelLwMutexWork g_lwMutexWork;
static SceUID g_semaphore;
static SceUID g_eventFlag;
static SceUID g_msgPipe;
static SceUID g_condMutex;
static SceUID g_cond;
static volatile int g_condReady;
static volatile int g_semaphoreConsumed;

static SceUID start_thread(const char *name, SceKernelThreadEntry entry, int argument)
{
    SceUID thread = sceKernelCreateThread(name, entry, DEFAULT_PRIORITY, STACK_SIZE, 0, 0, NULL);
    if (thread >= 0)
    {
        sceKernelStartThread(thread, sizeof(argument), &argument);
    }
    return thread;
}

static int wait_and_delete(SceUID thread)
{
    int exitStatus = -1;
    SceUInt timeout = 5000000;
    int waitResult = sceKernelWaitThreadEnd(thread, &exitStatus, &timeout);
    sceKernelDeleteThread(thread);
    if (waitResult < 0)
    {
        return waitResult;
    }
    return exitStatus;
}

static int exit_status_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    int value = *(int *)argument;
    sceKernelExitThread(value * 2);
    return 0;
}

/* What a thread sees of itself: its UID (the one sceKernelCreateThread returned to the creator), the priority it was
 * created with, and the priority sceKernelChangeThreadPriority(SELF) gave it (its exit status). */
static volatile SceUID g_identityId;
static volatile int g_identityPriority;

static int identity_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    g_identityId = sceKernelGetThreadId();
    g_identityPriority = sceKernelGetThreadCurrentPriority();
    sceKernelChangeThreadPriority(0, IDENTITY_CHANGED_PRIORITY);
    return sceKernelGetThreadCurrentPriority();
}

static void check_thread_basics(void)
{
    SceUID thread = sceKernelCreateThread("vstest_exit", exit_status_thread, DEFAULT_PRIORITY, STACK_SIZE, 0, 0, NULL);
    result_check(AREA, "create_thread", thread >= 0, "0x%08X", (unsigned int)thread);
    if (thread < 0)
    {
        return;
    }
    int argument = 21;
    int startResult = sceKernelStartThread(thread, sizeof(argument), &argument);
    int exitStatus = -1;
    SceUInt timeout = 5000000;
    int waitResult = sceKernelWaitThreadEnd(thread, &exitStatus, &timeout);
    result_check(AREA, "start_wait_exit_status", startResult >= 0 && waitResult == 0 && exitStatus == 42,
                 "start 0x%08X wait 0x%08X status %d", (unsigned int)startResult, (unsigned int)waitResult,
                 exitStatus);
    sceKernelDeleteThread(thread);

    g_identityId = -1;
    g_identityPriority = -1;
    SceUID identity = sceKernelCreateThread("vstest_identity", identity_thread, IDENTITY_PRIORITY, STACK_SIZE, 0, 0,
                                            NULL);
    if (identity >= 0)
    {
        sceKernelStartThread(identity, 0, NULL);
    }
    int changedPriority = wait_and_delete(identity);
    int threadId = sceKernelGetThreadId();
    result_check(AREA, "get_thread_id", identity > 0 && g_identityId == identity && threadId > 0 && threadId != identity,
                 "child 0x%08X saw 0x%08X, own 0x%08X", (unsigned int)identity, (unsigned int)g_identityId,
                 (unsigned int)threadId);
    result_check(AREA, "current_priority",
                 g_identityPriority == IDENTITY_PRIORITY && changedPriority == IDENTITY_CHANGED_PRIORITY,
                 "created %d saw %d, changed to %d saw %d", IDENTITY_PRIORITY, g_identityPriority,
                 IDENTITY_CHANGED_PRIORITY, changedPriority);
}

static int mutex_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    int useLightweight = *(int *)argument;
    for (int loop = 0; loop < COUNTER_LOOPS && !g_counter.stop; loop++)
    {
        if (useLightweight)
        {
            sceKernelLockLwMutex(g_counter.lwMutex, 1, NULL);
        }
        else
        {
            sceKernelLockMutex(g_counter.mutex, 1, NULL);
        }
        int value = g_counter.value;
        if ((loop & 15) == 0)
        {
            sceKernelDelayThread(0); /* inside the locked region: the other thread gets the CPU here and must be held */
        }
        g_counter.value = value + 1;
        if (useLightweight)
        {
            sceKernelUnlockLwMutex(g_counter.lwMutex, 1);
        }
        else
        {
            sceKernelUnlockMutex(g_counter.mutex, 1);
        }
    }
    return 0;
}

/* Waits for both counter threads (COUNTER_WAIT_US each) and deletes them; a wait that timed out tells the threads to
 * stop and waits for them to end, so nothing runs on into the next case. Returns the first failed wait (0x80028005 =
 * timeout), or 0 when both threads ended in time. */
static int finish_counter_threads(SceUID first, SceUID second)
{
    SceUID threads[2] = {first, second};
    int failedWait = 0;
    for (int index = 0; index < 2; index++)
    {
        SceUInt timeout = COUNTER_WAIT_US;
        int waitResult = sceKernelWaitThreadEnd(threads[index], NULL, &timeout);
        if (waitResult < 0 && failedWait == 0)
        {
            failedWait = waitResult;
        }
        if (waitResult == (int)ERROR_WAIT_TIMEOUT)
        {
            g_counter.stop = 1;
            sceKernelWaitThreadEnd(threads[index], NULL, NULL);
        }
    }
    for (int index = 0; index < 2; index++)
    {
        sceKernelDeleteThread(threads[index]);
    }
    g_counter.stop = 0;
    return failedWait;
}

/* Another thread's try-lock of a held mutex fails and its timed lock times out, whatever the interleaving (the lock
 * is held all along); once released, its lock succeeds. Returns 0 when all held, else the step that did not. */
static int mutex_contender(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    int useLightweight = *(int *)argument;
    SceUInt timeout = LOCK_TIMEOUT_US;
    int tryResult = useLightweight ? sceKernelTryLockLwMutex(g_counter.lwMutex, 1)
                                   : sceKernelTryLockMutex(g_counter.mutex, 1);
    int timedResult = useLightweight ? sceKernelLockLwMutex(g_counter.lwMutex, 1, &timeout)
                                     : sceKernelLockMutex(g_counter.mutex, 1, &timeout);
    if (tryResult >= 0)
    {
        return 1;
    }
    if (timedResult != (int)ERROR_WAIT_TIMEOUT)
    {
        return 2;
    }
    g_counter.value = 1; /* the owner releases now */
    int lockResult = useLightweight ? sceKernelLockLwMutex(g_counter.lwMutex, 1, NULL)
                                    : sceKernelLockMutex(g_counter.mutex, 1, NULL);
    if (lockResult < 0)
    {
        return 3;
    }
    if (useLightweight)
    {
        sceKernelUnlockLwMutex(g_counter.lwMutex, 1);
    }
    else
    {
        sceKernelUnlockMutex(g_counter.mutex, 1);
    }
    return 0;
}

static void check_mutex_excludes(int useLightweight)
{
    int locked = useLightweight ? sceKernelLockLwMutex(g_counter.lwMutex, 1, NULL)
                                : sceKernelLockMutex(g_counter.mutex, 1, NULL);
    g_counter.value = 0;
    SceUID contender = start_thread("vstest_contender", mutex_contender, useLightweight);
    for (int poll = 0; poll < 5000 && g_counter.value == 0 && contender >= 0; poll++)
    {
        sceKernelDelayThread(1000);
        SceKernelThreadInfo info;
        memset(&info, 0, sizeof(info));
        info.size = sizeof(info);
        if (sceKernelGetThreadInfo(contender, &info) < 0 || info.status == SCE_THREAD_DORMANT)
        {
            break; /* it gave up early (a step failed): its exit status says which */
        }
    }
    if (useLightweight)
    {
        sceKernelUnlockLwMutex(g_counter.lwMutex, 1);
    }
    else
    {
        sceKernelUnlockMutex(g_counter.mutex, 1);
    }
    int step = wait_and_delete(contender);
    result_check(AREA, useLightweight ? "lwmutex_excludes_other_thread" : "mutex_excludes_other_thread",
                 locked >= 0 && step == 0, "lock 0x%08X, contender step %d (0: all held)", (unsigned int)locked, step);
}

static void check_mutexes(void)
{
    g_counter.mutex = sceKernelCreateMutex("vstest_mutex", 0, 0, NULL);
    SceKernelMutexInfo mutexInfo;
    memset(&mutexInfo, 0, sizeof(mutexInfo));
    mutexInfo.size = sizeof(mutexInfo);
    int mutexInfoResult = sceKernelGetMutexInfo(g_counter.mutex, &mutexInfo);
    result_check(AREA, "mutex_create",
                 g_counter.mutex >= 0 && mutexInfoResult >= 0 && mutexInfo.mutexId == g_counter.mutex &&
                     strcmp(mutexInfo.name, "vstest_mutex") == 0 && mutexInfo.currentCount == 0,
                 "0x%08X info 0x%08X '%s' count %d", (unsigned int)g_counter.mutex, (unsigned int)mutexInfoResult,
                 mutexInfo.name, mutexInfo.currentCount);
    check_mutex_excludes(0);
    g_counter.value = 0;
    SceUID first = start_thread("vstest_mutex_a", mutex_thread, 0);
    SceUID second = start_thread("vstest_mutex_b", mutex_thread, 0);
    int mutexWait = finish_counter_threads(first, second);
    result_check(AREA, "mutex_two_threads", mutexWait == 0 && g_counter.value == 2 * COUNTER_LOOPS,
                 "%scount %d (want %d), wait 0x%08X", mutexWait == (int)ERROR_WAIT_TIMEOUT ? "timeout, " : "",
                 g_counter.value, 2 * COUNTER_LOOPS, (unsigned int)mutexWait);

    int tryOwned = sceKernelTryLockMutex(g_counter.mutex, 1);
    int tryAgain = sceKernelTryLockMutex(g_counter.mutex, 1);
    sceKernelUnlockMutex(g_counter.mutex, 1);
    result_check(AREA, "mutex_trylock_not_recursive", tryOwned >= 0 && tryAgain < 0, "0x%08X 0x%08X",
                 (unsigned int)tryOwned, (unsigned int)tryAgain);
    sceKernelDeleteMutex(g_counter.mutex);

    SceUID recursive = sceKernelCreateMutex("vstest_recursive", SCE_KERNEL_MUTEX_ATTR_RECURSIVE, 0, NULL);
    int lockOne = sceKernelLockMutex(recursive, 1, NULL);
    int lockTwo = sceKernelLockMutex(recursive, 1, NULL);
    int unlockOne = sceKernelUnlockMutex(recursive, 1);
    int unlockTwo = sceKernelUnlockMutex(recursive, 1);
    int unlockExtra = sceKernelUnlockMutex(recursive, 1);
    result_check(AREA, "mutex_recursive", lockOne >= 0 && lockTwo >= 0 && unlockOne >= 0 && unlockTwo >= 0 &&
                                              unlockExtra < 0,
                 "%X %X %X %X %X", (unsigned int)lockOne, (unsigned int)lockTwo, (unsigned int)unlockOne,
                 (unsigned int)unlockTwo, (unsigned int)unlockExtra);
    sceKernelDeleteMutex(recursive);

    int lwCreate = sceKernelCreateLwMutex(&g_lwMutexWork, "vstest_lw", 0, 0, NULL);
    g_counter.lwMutex = &g_lwMutexWork;
    if (lwCreate >= 0)
    {
        check_mutex_excludes(1);
    }
    g_counter.value = 0;
    first = start_thread("vstest_lw_a", mutex_thread, 1);
    second = start_thread("vstest_lw_b", mutex_thread, 1);
    int lwWait = finish_counter_threads(first, second);
    result_check(AREA, "lwmutex_two_threads", lwCreate >= 0 && lwWait == 0 && g_counter.value == 2 * COUNTER_LOOPS,
                 "%screate 0x%08X count %d, wait 0x%08X", lwWait == (int)ERROR_WAIT_TIMEOUT ? "timeout, " : "",
                 (unsigned int)lwCreate, g_counter.value, (unsigned int)lwWait);
    sceKernelDeleteLwMutex(&g_lwMutexWork);
}

static int semaphore_consumer(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    int count = *(int *)argument;
    for (int index = 0; index < count; index++)
    {
        SceUInt timeout = 2000000;
        if (sceKernelWaitSema(g_semaphore, 1, &timeout) < 0)
        {
            return index;
        }
        g_semaphoreConsumed++;
    }
    return count;
}

static void check_semaphores(void)
{
    g_semaphore = sceKernelCreateSema("vstest_sema", 0, 0, 100, NULL);
    SceKernelSemaInfo created;
    memset(&created, 0, sizeof(created));
    created.size = sizeof(created);
    int createdInfo = sceKernelGetSemaInfo(g_semaphore, &created);
    result_check(AREA, "sema_create",
                 g_semaphore >= 0 && createdInfo >= 0 && created.semaId == g_semaphore &&
                     strcmp(created.name, "vstest_sema") == 0 && created.initCount == 0 && created.currentCount == 0 &&
                     created.maxCount == 100,
                 "0x%08X '%s' init %d count %d max %d", (unsigned int)g_semaphore, created.name, created.initCount,
                 created.currentCount, created.maxCount);
    g_semaphoreConsumed = 0;
    SceUID consumer = start_thread("vstest_consumer", semaphore_consumer, 50);
    for (int index = 0; index < 50; index++)
    {
        sceKernelSignalSema(g_semaphore, 1);
        if ((index % 10) == 0)
        {
            sceKernelDelayThread(1000);
        }
    }
    int consumed = wait_and_delete(consumer);
    result_check(AREA, "sema_producer_consumer", consumed == 50 && g_semaphoreConsumed == 50, "%d consumed",
                 consumed);

    int pollEmpty = sceKernelPollSema(g_semaphore, 1);
    sceKernelSignalSema(g_semaphore, 3);
    int pollTwo = sceKernelPollSema(g_semaphore, 2);
    SceKernelSemaInfo info;
    memset(&info, 0, sizeof(info));
    info.size = sizeof(info);
    int infoResult = sceKernelGetSemaInfo(g_semaphore, &info);
    result_check(AREA, "sema_poll_and_info", pollEmpty < 0 && pollTwo >= 0 && infoResult >= 0 && info.currentCount == 1,
                 "poll0 0x%08X poll2 0x%08X count %d", (unsigned int)pollEmpty, (unsigned int)pollTwo,
                 info.currentCount);

    uint64_t start = time_now_us();
    SceUInt timeout = 20000;
    int timedOut = sceKernelWaitSema(g_semaphore, 5, &timeout);
    uint64_t waited = time_now_us() - start;
    /* the timeout never ends the wait early (guest time); how late it ends depends on the host's load */
    result_timing(AREA, "sema_wait_timeout", timedOut == (int)ERROR_WAIT_TIMEOUT && waited >= 20000, waited < 60000,
                  "0x%08X after %llu us", (unsigned int)timedOut, (unsigned long long)waited);
    sceKernelDeleteSema(g_semaphore);
}

static int event_setter(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    sceKernelDelayThread(5000);
    sceKernelSetEventFlag(g_eventFlag, 0x1);
    sceKernelDelayThread(5000);
    sceKernelSetEventFlag(g_eventFlag, 0x4);
    return 0;
}

static void check_event_flags(void)
{
    g_eventFlag = sceKernelCreateEventFlag("vstest_evf", 0, 0, NULL);
    SceKernelEventFlagInfo created;
    memset(&created, 0, sizeof(created));
    created.size = sizeof(created);
    int createdInfo = sceKernelGetEventFlagInfo(g_eventFlag, &created);
    result_check(AREA, "evf_create",
                 g_eventFlag >= 0 && createdInfo >= 0 && strcmp(created.name, "vstest_evf") == 0 &&
                     created.initPattern == 0 && created.currentPattern == 0,
                 "0x%08X '%s' init 0x%X now 0x%X", (unsigned int)g_eventFlag, created.name, created.initPattern,
                 created.currentPattern);
    SceUID setter = start_thread("vstest_evf_set", event_setter, 0);
    unsigned int outBits = 0;
    SceUInt timeout = 2000000;
    int waitAnd = sceKernelWaitEventFlag(g_eventFlag, 0x5, SCE_EVENT_WAITAND, &outBits, &timeout);
    wait_and_delete(setter);
    result_check(AREA, "evf_wait_and", waitAnd >= 0 && (outBits & 0x5) == 0x5, "0x%08X bits 0x%X",
                 (unsigned int)waitAnd, outBits);

    unsigned int pollBits = 0;
    int pollOr = sceKernelPollEventFlag(g_eventFlag, 0x6, SCE_EVENT_WAITOR | SCE_EVENT_WAITCLEAR, &pollBits);
    unsigned int afterClear = 0;
    int pollAfter = sceKernelPollEventFlag(g_eventFlag, 0x5, SCE_EVENT_WAITOR, &afterClear);
    result_check(AREA, "evf_poll_or_clear", pollOr >= 0 && pollBits == 0x5 && pollAfter < 0,
                 "poll 0x%08X bits 0x%X after 0x%08X", (unsigned int)pollOr, pollBits, (unsigned int)pollAfter);

    /* sceKernelClearEventFlag ANDs the flag with its argument: the bits given are the ones kept. */
    sceKernelSetEventFlag(g_eventFlag, 0xF0);
    sceKernelClearEventFlag(g_eventFlag, ~0x30u);
    unsigned int remaining = 0;
    sceKernelPollEventFlag(g_eventFlag, 0xFF, SCE_EVENT_WAITOR, &remaining);
    result_check(AREA, "evf_set_clear", remaining == 0xC0, "bits 0x%X (want 0xC0)", remaining);
    sceKernelDeleteEventFlag(g_eventFlag);
}

static int pipe_sender(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    for (int index = 0; index < MSGPIPE_MESSAGES; index++)
    {
        uint32_t message[4] = {0xC0DE0000u + (uint32_t)index, (uint32_t)index, (uint32_t)(index * index), 0xFEEDu};
        unsigned int sent = 0;
        sceKernelSendMsgPipe(g_msgPipe, message, sizeof(message), MSGPIPE_MODE_FULL, &sent, NULL);
    }
    return 0;
}

static void check_message_pipe(void)
{
    g_msgPipe = sceKernelCreateMsgPipe("vstest_pipe", 0x40, 12, 0x1000, NULL);
    SceKernelMppInfo created;
    memset(&created, 0, sizeof(created));
    created.size = sizeof(created);
    int createdInfo = g_msgPipe >= 0 ? sceKernelGetMsgPipeInfo(g_msgPipe, &created) : -1;
    result_check(AREA, "msgpipe_create",
                 g_msgPipe >= 0 && createdInfo >= 0 && strcmp(created.name, "vstest_pipe") == 0 &&
                     created.bufSize == 0x1000 && created.freeSize == 0x1000,
                 "0x%08X '%s' buffer %d free %d", (unsigned int)g_msgPipe, created.name, created.bufSize,
                 created.freeSize);
    if (g_msgPipe < 0)
    {
        return;
    }
    SceUID sender = start_thread("vstest_pipe_tx", pipe_sender, 0);
    int good = 0;
    for (int index = 0; index < MSGPIPE_MESSAGES; index++)
    {
        uint32_t message[4] = {0, 0, 0, 0};
        unsigned int received = 0;
        SceUInt timeout = 2000000;
        int result = sceKernelReceiveMsgPipe(g_msgPipe, message, sizeof(message), MSGPIPE_MODE_FULL, &received,
                                             &timeout);
        bool expected = result >= 0 && message[0] == 0xC0DE0000u + (uint32_t)index &&
                        message[2] == (uint32_t)(index * index) && message[3] == 0xFEEDu;
        if (expected)
        {
            good++;
        }
    }
    wait_and_delete(sender);
    result_check(AREA, "msgpipe_send_receive", good == MSGPIPE_MESSAGES, "%d/%d messages in order", good,
                 MSGPIPE_MESSAGES);
    uint32_t nothing[4];
    unsigned int received = 0;
    int tryEmpty = sceKernelTryReceiveMsgPipe(g_msgPipe, nothing, sizeof(nothing), MSGPIPE_MODE_FULL, &received);
    result_check(AREA, "msgpipe_try_empty", tryEmpty < 0, "0x%08X", (unsigned int)tryEmpty);
    sceKernelDeleteMsgPipe(g_msgPipe);
}

/*
 * threadmgr 3.74 refuses a message pipe whose size rounds to no 4 KB page with ILLEGAL_SIZE (0x8002000B) before it
 * allocates anything (0x81015DB4); size 1 already makes a one-page pipe.
 */
static void check_message_pipe_size_zero(void)
{
    SceUID zero = sceKernelCreateMsgPipe("vstest_pipe0", 0x40, 0, 0, NULL);
    result_check(AREA, "msgpipe0_create_refused", zero == (SceUID)0x8002000B, "0x%08X", (unsigned int)zero);
    if (zero >= 0)
    {
        sceKernelDeleteMsgPipe(zero);
    }
    SceUID one = sceKernelCreateMsgPipe("vstest_pipe1", 0x40, 0, 1, NULL);
    SceKernelMppInfo oneInfo;
    memset(&oneInfo, 0, sizeof(oneInfo));
    oneInfo.size = sizeof(oneInfo);
    int oneInfoResult = one >= 0 ? sceKernelGetMsgPipeInfo(one, &oneInfo) : -1;
    result_check(AREA, "msgpipe1_create", one >= 0 && oneInfoResult >= 0 && oneInfo.bufSize == 0x1000,
                 "0x%08X buffer %d (one page)", (unsigned int)one, oneInfo.bufSize);
    if (one >= 0)
    {
        sceKernelDeleteMsgPipe(one);
    }
}

static int cond_signaller(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    sceKernelDelayThread(5000);
    sceKernelLockMutex(g_condMutex, 1, NULL);
    g_condReady = 1;
    sceKernelSignalCond(g_cond);
    sceKernelUnlockMutex(g_condMutex, 1);
    return 0;
}

static void check_condition_variable(void)
{
    g_condMutex = sceKernelCreateMutex("vstest_cond_mutex", 0, 0, NULL);
    g_cond = sceKernelCreateCond("vstest_cond", 0, g_condMutex, NULL);
    SceUID orphan = sceKernelCreateCond("vstest_cond_bad", 0, -1, NULL); /* no such mutex: refused */
    result_check(AREA, "cond_create", g_cond >= 0 && g_cond != g_condMutex && orphan < 0, "0x%08X, bad mutex 0x%08X",
                 (unsigned int)g_cond, (unsigned int)orphan);
    if (orphan >= 0)
    {
        sceKernelDeleteCond(orphan);
    }
    g_condReady = 0;
    sceKernelLockMutex(g_condMutex, 1, NULL);
    SceUID signaller = start_thread("vstest_cond_sig", cond_signaller, 0);
    int waitResult = 0;
    while (!g_condReady && waitResult >= 0)
    {
        unsigned int timeout = 2000000;
        waitResult = sceKernelWaitCond(g_cond, &timeout);
    }
    sceKernelUnlockMutex(g_condMutex, 1);
    wait_and_delete(signaller);
    result_check(AREA, "cond_wait_signal", waitResult >= 0 && g_condReady, "0x%08X", (unsigned int)waitResult);
    sceKernelDeleteCond(g_cond);
    sceKernelDeleteMutex(g_condMutex);
}

static void check_timing(void)
{
    /* A delay never returns before the time asked (the threadmgr wakes the thread from its timer list at the deadline
     * or later); how much later depends on how busy the machine is (on the console, higher-priority threads; on an
     * emulator, the host), so the lateness is reported and does not decide. */
    const unsigned int delays[3] = {1000, 10000, 100000};
    const char *names[3] = {"delay_1ms", "delay_10ms", "delay_100ms"};
    for (int index = 0; index < 3; index++)
    {
        uint64_t start = time_now_us();
        sceKernelDelayThread(delays[index]);
        uint64_t elapsed = time_now_us() - start;
        bool notEarly = elapsed >= delays[index];
        result_check(AREA, names[index], notEarly, "%llu us (%+lld us late)", (unsigned long long)elapsed,
                     (long long)elapsed - (long long)delays[index]);
    }

    SceRtcTick rtcStart;
    SceRtcTick rtcEnd;
    sceRtcGetCurrentTick(&rtcStart);
    uint64_t processStart = time_now_us();
    sceKernelDelayThread(500000);
    sceRtcGetCurrentTick(&rtcEnd);
    uint64_t processElapsed = time_now_us() - processStart;
    int64_t rtcElapsed = (int64_t)(rtcEnd.tick - rtcStart.tick);
    int64_t drift = rtcElapsed - (int64_t)processElapsed;
    result_check(AREA, "rtc_vs_process_clock", drift > -5000 && drift < 5000, "rtc %lld us process %llu us",
                 (long long)rtcElapsed, (unsigned long long)processElapsed);

    uint64_t previous = time_now_us();
    bool monotonic = true;
    for (int index = 0; index < 10000; index++)
    {
        uint64_t now = time_now_us();
        if (now < previous)
        {
            monotonic = false;
        }
        previous = now;
    }
    result_check(AREA, "process_time_monotonic", monotonic, "10000 reads");

    SceInt64 systemTime = sceKernelGetSystemTimeWide();
    result_check(AREA, "system_time_wide", systemTime > 0, "%lld", (long long)systemTime);
}

/*
 * Producer / consumer with a deadline, the shape of an audio port's mixer (Dead Space's Android port): an output
 * thread sleeps one audio period (11 ms) and signals a mixer through a semaphore polled the way pthread-embedded's
 * sem_wait does (500 us timed waits); each mixer round hands four jobs to worker threads that run VFP short-vector
 * code (FPSCR LEN = 4) and waits for them. Every round, the first one included (cold code), must end within the
 * period in guest time: on the console a round takes about a millisecond, and a round over the period leaves the
 * output thread signalling a busy mixer (the port's audio stopped for good).
 */
#define MIXER_PERIOD_US 11000
#define MIXER_ROUNDS 12
#define MIXER_WORKERS 4
#define MIXER_JOB_ITERATIONS 8000

static SceUID g_mixSema;
static SceUID g_jobSema[MIXER_WORKERS];
static SceUID g_jobDoneSema;
static volatile int g_mixerStop;
static volatile unsigned int g_jobResult[MIXER_WORKERS];
static SceUInt64 g_roundUs[MIXER_ROUNDS];
static volatile int g_roundsDone;

/* s8..s11 += s16..s19 (and s16..s19 *= s24..s27 = 1.0) in short-vector mode: s11 ends at 1 + iterations only when
 * the vector length applied. Returns the bits of s11. */
static unsigned int vector_job(int iterations)
{
    unsigned int bits;
    __asm__ volatile(
        "vmov.f32 s8, #1.0\n\t"
        "vmov.f32 s9, #1.0\n\t"
        "vmov.f32 s10, #1.0\n\t"
        "vmov.f32 s11, #1.0\n\t"
        "vmov.f32 s16, #1.0\n\t"
        "vmov.f32 s17, #1.0\n\t"
        "vmov.f32 s18, #1.0\n\t"
        "vmov.f32 s19, #1.0\n\t"
        "vmov.f32 s24, #1.0\n\t"
        "vmov.f32 s25, #1.0\n\t"
        "vmov.f32 s26, #1.0\n\t"
        "vmov.f32 s27, #1.0\n\t"
        "vmrs r1, fpscr\n\t"
        "orr r2, r1, #0x30000\n\t"
        "vmsr fpscr, r2\n\t"
        "1:\n\t"
        "vadd.f32 s8, s8, s16\n\t"
        "vmul.f32 s16, s16, s24\n\t"
        "subs %[n], %[n], #1\n\t"
        "bne 1b\n\t"
        "vmsr fpscr, r1\n\t"
        "vmov %[bits], s11\n\t"
        : [n] "+r"(iterations), [bits] "=r"(bits)
        :
        : "r1", "r2", "s8", "s9", "s10", "s11", "s16", "s17", "s18", "s19", "s24", "s25", "s26", "s27", "cc",
          "memory");
    return bits;
}

/* pthread-embedded's sem_wait: 500 us timed waits until a unit comes. */
static void embedded_sem_wait(SceUID sema)
{
    while (true)
    {
        SceUInt timeout = 500;
        if (sceKernelWaitSema(sema, 1, &timeout) >= 0)
        {
            return;
        }
    }
}

static int mixer_worker(SceSize argumentSize, void *argument)
{
    int index = *(int *)argument;
    while (true)
    {
        embedded_sem_wait(g_jobSema[index]);
        if (g_mixerStop)
        {
            return 0;
        }
        g_jobResult[index] = vector_job(MIXER_JOB_ITERATIONS);
        sceKernelSignalSema(g_jobDoneSema, 1);
    }
}

static int mixer_thread(SceSize argumentSize, void *argument)
{
    while (g_roundsDone < MIXER_ROUNDS)
    {
        embedded_sem_wait(g_mixSema);
        if (g_mixerStop)
        {
            return 0;
        }
        SceUInt64 start = sceKernelGetProcessTimeWide();
        for (int worker = 0; worker < MIXER_WORKERS; worker++)
        {
            sceKernelSignalSema(g_jobSema[worker], 1);
        }
        for (int worker = 0; worker < MIXER_WORKERS; worker++)
        {
            embedded_sem_wait(g_jobDoneSema);
        }
        g_roundUs[g_roundsDone] = sceKernelGetProcessTimeWide() - start;
        g_roundsDone++;
    }
    return 0;
}

/* A thread that holds a core the whole time (a game's loader): guest code with no wait until the mixer stops. On a
 * loaded host its host thread falls behind its emulated CPU for the whole case, and the time the emulator's clock
 * leaves out for it must not use up what the mixer worker's cold first job needs (Dead Space: the loader spent the
 * one budget shared by every thread and the first round met the next period). */
static int mixer_loader(SceSize argumentSize, void *argument)
{
    unsigned int sink = 0;
    while (!g_mixerStop)
    {
        sink += vector_job(200);
    }
    return (int)(sink & 1);
}

static void check_mixer_deadline(const char *checkName, bool withLoader)
{
    g_mixSema = sceKernelCreateSema("vstest_mix", 0, 0, 1000, NULL);
    g_jobDoneSema = sceKernelCreateSema("vstest_jobdone", 0, 0, 1000, NULL);
    SceUID workers[MIXER_WORKERS];
    g_mixerStop = 0;
    g_roundsDone = 0;
    for (int worker = 0; worker < MIXER_WORKERS; worker++)
    {
        g_jobSema[worker] = sceKernelCreateSema("vstest_job", 0, 0, 1000, NULL);
        g_jobResult[worker] = 0;
        workers[worker] = start_thread("vstest_mixworker", mixer_worker, worker);
    }
    SceUID mixer = start_thread("vstest_mixer", mixer_thread, 0);
    SceUID loader = -1;
    if (withLoader)
    {
        /* lower priority than the mixer's threads, as a loader: it runs on whatever core they leave */
        loader = sceKernelCreateThread("vstest_mixloader", mixer_loader, DEFAULT_PRIORITY + 10, STACK_SIZE, 0, 0, NULL);
        if (loader >= 0)
        {
            sceKernelStartThread(loader, 0, NULL);
        }
    }
    int busySignals = 0;
    int signals = 0;
    int periods = 0;
    /* the output thread's loop (here: this thread): one period, then a signal to the mixer */
    while (g_roundsDone < MIXER_ROUNDS && periods < MIXER_ROUNDS * 4)
    {
        sceKernelDelayThread(MIXER_PERIOD_US);
        periods++;
        if (signals > g_roundsDone)
        {
            busySignals++; /* the previous round is still running: the period finds the mixer busy */
            continue;
        }
        sceKernelSignalSema(g_mixSema, 1);
        signals++;
    }
    g_mixerStop = 1;
    sceKernelSignalSema(g_mixSema, 1);
    for (int worker = 0; worker < MIXER_WORKERS; worker++)
    {
        sceKernelSignalSema(g_jobSema[worker], 1);
    }
    wait_and_delete(mixer);
    if (loader >= 0)
    {
        wait_and_delete(loader);
    }
    for (int worker = 0; worker < MIXER_WORKERS; worker++)
    {
        wait_and_delete(workers[worker]);
        sceKernelDeleteSema(g_jobSema[worker]);
    }
    sceKernelDeleteSema(g_mixSema);
    sceKernelDeleteSema(g_jobDoneSema);

    SceUInt64 worst = 0;
    for (int round = 0; round < g_roundsDone; round++)
    {
        if (g_roundUs[round] > worst)
        {
            worst = g_roundUs[round];
        }
    }
    float expected = 1.0f + MIXER_JOB_ITERATIONS;
    unsigned int expectedBits;
    memcpy(&expectedBits, &expected, sizeof(expectedBits));
    bool vectorOk = true;
    for (int worker = 0; worker < MIXER_WORKERS; worker++)
    {
        vectorOk = vectorOk && g_jobResult[worker] == expectedBits;
    }
    if (!withLoader)
    {
        result_check(AREA, "mixer_vector_jobs", vectorOk, "s11 0x%08X (want 0x%08X)", g_jobResult[0], expectedBits);
    }
    /* contract: every round ran (the semaphore protocol); the deadline in guest time depends on the host's load */
    result_timing(AREA, checkName, g_roundsDone == MIXER_ROUNDS, worst <= MIXER_PERIOD_US && busySignals == 0,
                 "%d rounds, first %llu us, worst %llu us (period %d us), %d signals to a busy mixer", g_roundsDone,
                 (unsigned long long)(g_roundsDone > 0 ? g_roundUs[0] : 0), (unsigned long long)worst,
                 MIXER_PERIOD_US, busySignals);
}

/*
 * Wake-up latency, in guest time: how long after a sceKernelSignalSema the thread waiting on that semaphore runs
 * again (a plain wait and pthread-embedded's 500 us polling wait), and how late sceKernelDelayThread of 500 / 1000 us
 * returns. A mixer round is four signals to workers and four waits for them: on the console a wake-up costs tens of
 * microseconds, so a round fits its 11 ms period many times over; a host that wakes guest threads a millisecond late
 * per wait (timer slack, a thread on a slow core) makes every round miss it (Dead Space's audio on the phone).
 */
#define WAKE_SAMPLES 100
#define WAKE_P99_LIMIT_US 1000

static SceUID g_wakeSema;
static volatile SceUInt64 g_wakeSignalAt;
static SceUInt64 g_wakeLatency[WAKE_SAMPLES];
static volatile int g_wakeCount;
static volatile int g_wakeStop;

static int wake_waiter(SceSize argumentSize, void *argument)
{
    int polling = *(int *)argument;
    while (true)
    {
        if (polling)
        {
            embedded_sem_wait(g_wakeSema);
        }
        else
        {
            sceKernelWaitSema(g_wakeSema, 1, NULL);
        }
        if (g_wakeStop)
        {
            return 0;
        }
        SceUInt64 now = sceKernelGetProcessTimeWide();
        if (g_wakeCount < WAKE_SAMPLES)
        {
            g_wakeLatency[g_wakeCount] = now - g_wakeSignalAt;
            g_wakeCount++;
        }
    }
}

static int compare_u64(const void *a, const void *b)
{
    SceUInt64 x = *(const SceUInt64 *)a;
    SceUInt64 y = *(const SceUInt64 *)b;
    return x < y ? -1 : x > y ? 1 : 0;
}

/* p50 / p99 / max of the first `count` samples (sorted in place). */
static void percentiles(SceUInt64 *samples, int count, SceUInt64 *p50, SceUInt64 *p99, SceUInt64 *max)
{
    qsort(samples, count, sizeof(samples[0]), compare_u64);
    *p50 = count > 0 ? samples[count / 2] : 0;
    *p99 = count > 0 ? samples[(count * 99) / 100 < count ? (count * 99) / 100 : count - 1] : 0;
    *max = count > 0 ? samples[count - 1] : 0;
}

static void check_signal_wake(const char *name, int polling)
{
    g_wakeSema = sceKernelCreateSema("vstest_wake", 0, 0, 1000, NULL);
    g_wakeCount = 0;
    g_wakeStop = 0;
    SceUID waiter = start_thread("vstest_waker", wake_waiter, polling);
    for (int sample = 0; sample < WAKE_SAMPLES; sample++)
    {
        sceKernelDelayThread(2000); /* the waiter is blocked again */
        g_wakeSignalAt = sceKernelGetProcessTimeWide();
        sceKernelSignalSema(g_wakeSema, 1);
        for (int poll = 0; poll < 1000 && g_wakeCount <= sample; poll++)
        {
            sceKernelDelayThread(100);
        }
    }
    int count = g_wakeCount;
    g_wakeStop = 1;
    sceKernelSignalSema(g_wakeSema, 1);
    wait_and_delete(waiter);
    sceKernelDeleteSema(g_wakeSema);

    SceUInt64 p50, p99, max;
    percentiles(g_wakeLatency, count, &p50, &p99, &max);
    result_timing(AREA, name, count == WAKE_SAMPLES, p99 <= WAKE_P99_LIMIT_US,
                 "%d wakes: p50 %llu us, p99 %llu us, max %llu us (limit p99 %d us)", count, (unsigned long long)p50,
                 (unsigned long long)p99, (unsigned long long)max, WAKE_P99_LIMIT_US);
}

static void check_delay_lateness(const char *name, SceUInt delayUs)
{
    SceUInt64 late[WAKE_SAMPLES];
    int early = 0;
    for (int sample = 0; sample < WAKE_SAMPLES; sample++)
    {
        SceUInt64 start = sceKernelGetProcessTimeWide();
        sceKernelDelayThread(delayUs);
        SceUInt64 elapsed = sceKernelGetProcessTimeWide() - start;
        if (elapsed < delayUs)
        {
            early++;
        }
        late[sample] = elapsed > delayUs ? elapsed - delayUs : 0;
    }
    SceUInt64 p50, p99, max;
    percentiles(late, WAKE_SAMPLES, &p50, &p99, &max);
    result_timing(AREA, name, early == 0, p99 <= WAKE_P99_LIMIT_US,
                  "%d delays of %u us, %d early, late by: p50 %llu us, p99 %llu us, max %llu us (limit p99 %d us)",
                  WAKE_SAMPLES, delayUs, early, (unsigned long long)p50, (unsigned long long)p99,
                  (unsigned long long)max, WAKE_P99_LIMIT_US);
}

/*
 * Four 1 ms delays in a row, as a mixer round of a pthread-embedded port does (its sem_destroy sleeps 1 ms per job
 * semaphore): threadmgr ends each one on its microsecond timer, so the four cost about 4 ms of the 11 ms period.
 * A host timer that fires half a millisecond late (Windows' high-resolution timer) made them 4.5-4.6 ms (each delay
 * starts where the last one should have ended, so the lateness does not add up four times). The
 * median of the rounds decides (a preemption on a busy host reaches only the slowest rounds).
 */
#define DELAY_ROUNDS 25
#define DELAY_ROUND_SLACK_US 400

static void check_delay_round(void)
{
    SceUInt64 rounds[DELAY_ROUNDS];
    for (int round = 0; round < DELAY_ROUNDS; round++)
    {
        SceUInt64 start = sceKernelGetProcessTimeWide();
        for (int delay = 0; delay < 4; delay++)
        {
            sceKernelDelayThread(1000);
        }
        rounds[round] = sceKernelGetProcessTimeWide() - start;
    }
    int shortRounds = 0;
    for (int round = 0; round < DELAY_ROUNDS; round++)
    {
        if (rounds[round] < 4000)
        {
            shortRounds++;
        }
    }
    SceUInt64 p50, p99, max;
    percentiles(rounds, DELAY_ROUNDS, &p50, &p99, &max);
    /* contract: no round shorter than its four delays (guest time); the median is the host's timer and load */
    result_timing(AREA, "delay_round_4x1ms", shortRounds == 0, p50 <= 4000 + DELAY_ROUND_SLACK_US,
                  "%d rounds of 4 x 1000 us, %d short: p50 %llu us, max %llu us (limit p50 %d us)", DELAY_ROUNDS,
                  shortRounds, (unsigned long long)p50, (unsigned long long)max, 4000 + DELAY_ROUND_SLACK_US);
}

/* SceNpTrophy (np_trophy: a SceIpmi client of the system's trophy server; every call is an IPC request) */
int sceNpTrophyCreateHandle(int *handle);
int sceNpTrophyDestroyHandle(int handle);

#define SERVICE_RACE_CALLS 50
#define SERVICE_RACE_WORK_US 1000
#define SERVICE_RACE_STARTED 3
#define SERVICE_RACE_DONE 4

static volatile int g_serviceRaceState;
static volatile int g_serviceRaceHold;

static int service_race_spinner(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    while (g_serviceRaceHold)
    {
    }
    return 0;
}

static int service_race_worker(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    for (int i = 0; i < SERVICE_RACE_CALLS; i++)
    {
        int handle = -1;
        if (sceNpTrophyCreateHandle(&handle) >= 0)
        {
            sceNpTrophyDestroyHandle(handle);
        }
    }
    g_serviceRaceState = SERVICE_RACE_DONE;
    return 0;
}

/*
 * A thread started with a higher priority than its starter, that only makes service calls (IPC requests to a system
 * service, which block it until the server replies), ends after its starter recorded the start. The starter does 1 ms
 * of its own work after sceKernelStartThread and then writes "started"; the worker writes "done" at its end; the final
 * state must be "done". Two spinners of a higher priority than the worker's keep the other cores, so the worker takes
 * the starter's core: if its service calls did not block it, it would end before the starter writes and "started"
 * would overwrite "done". Minecraft's boot waits for its trophy list thread this way.
 */
static void check_service_call_start_race(void)
{
    sceSysmoduleLoadModule(SCE_SYSMODULE_NP_TROPHY);
    int priority = sceKernelGetThreadCurrentPriority();
    g_serviceRaceState = 0;
    g_serviceRaceHold = 1;
    SceUID spinners[2];
    for (int i = 0; i < 2; i++)
    {
        spinners[i] = sceKernelCreateThread("service_race_spin", service_race_spinner, priority - 2, STACK_SIZE, 0, 0, NULL);
        sceKernelStartThread(spinners[i], 0, NULL);
    }
    sceKernelDelayThread(1000);
    SceUID worker = sceKernelCreateThread("service_race_worker", service_race_worker, priority - 1, STACK_SIZE, 0, 0, NULL);
    int startResult = sceKernelStartThread(worker, 0, NULL);
    /* the starter's own work before it records the start (Minecraft logs a line there): long enough to pass a
     * preemption point, where the higher-priority worker takes the core */
    SceUInt64 workEnd = sceKernelGetProcessTimeWide() + SERVICE_RACE_WORK_US;
    while (sceKernelGetProcessTimeWide() < workEnd)
    {
    }
    g_serviceRaceState = SERVICE_RACE_STARTED;
    SceUInt timeout = 5000000;
    int waitResult = sceKernelWaitThreadEnd(worker, NULL, &timeout);
    int finalState = g_serviceRaceState;
    g_serviceRaceHold = 0;
    for (int i = 0; i < 2; i++)
    {
        wait_and_delete(spinners[i]);
    }
    sceKernelDeleteThread(worker);
    result_check(AREA, "service_call_start_race", startResult >= 0 && waitResult >= 0 && finalState == SERVICE_RACE_DONE,
                 "state %d (want %d: the worker ends after the start was recorded), start 0x%08X wait 0x%08X", finalState,
                 SERVICE_RACE_DONE, (unsigned int)startResult, (unsigned int)waitResult);
}

#define START_FLAG_ROUNDS 20
#define START_FLAG_PRIORITY_STEP 3

static volatile int g_startFlagRunning;

static int start_flag_worker(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    return g_startFlagRunning;
}

/*
 * A thread started with a lower priority than its starter, on another core, reads a byte its starter sets right after
 * sceKernelStartThread, as its first act: it must always see 1. On the Vita the starter goes on at once and the new
 * thread starts on its core microseconds later; Rayman Legends' 'Audio Update Thread' (priority 67, core 2, started by
 * main at 64) ends at once when it reads 0, and the game is mute. Rounds with a lower and an equal priority; the
 * neighbour with a higher priority (it preempts the starter) is service_call_start_race.
 */
static void check_start_then_set_flag(void)
{
    int priority = sceKernelGetThreadCurrentPriority();
    int sawZero = 0;
    int failedStart = 0;
    for (int round = 0; round < START_FLAG_ROUNDS; round++)
    {
        int workerPriority = round % 2 == 0 ? priority + START_FLAG_PRIORITY_STEP : priority;
        g_startFlagRunning = 0;
        SceUID worker = sceKernelCreateThread("start_flag_worker", start_flag_worker, workerPriority, STACK_SIZE, 0,
                                              SCE_KERNEL_CPU_MASK_USER_2, NULL);
        if (worker < 0 || sceKernelStartThread(worker, 0, NULL) < 0)
        {
            failedStart++;
            continue;
        }
        g_startFlagRunning = 1;
        if (wait_and_delete(worker) != 1)
        {
            sawZero++;
        }
    }
    result_check(AREA, "start_then_set_flag", sawZero == 0 && failedStart == 0,
                 "%d of %d started threads read the byte before their starter set it (want 0), %d starts failed", sawZero,
                 START_FLAG_ROUNDS, failedStart);
}

/*
 * Signals that go round a ring of three threads, each on its own core, as a game's job threads pass work on: the first
 * signals the second, makes a slow call (a thread with a large stack made and deleted) and only then takes the signal
 * that came back to it through the second and the third, usually without blocking. Every thread then runs on for some
 * tens of microseconds and makes one more call. On the console no one waits for anyone there. VitaSharp keeps a woken
 * thread in step with the one that signalled it, and the three could end up each waiting for the next one's progress
 * until a 100 ms limit (FIFA's frozen frames). The neighbour, the order right after a signal, is start_then_set_flag.
 * Contract: every signal is taken once and every round ends; how long the slowest round took depends on the host.
 */
#define RING_ROUNDS 200
#define RING_ROUND_LIMIT_US 80000
#define RING_STACK_SIZE (4 * 1024 * 1024)

static SceUID g_ringSema[3];
static volatile int g_ringTaken[3];

static void ring_work(int iterations)
{
    for (volatile int i = 0; i < iterations; i++)
    {
    }
}

static int ring_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    int place = *(int *)argument;
    int next = (place + 1) % 3;
    for (int round = 0; round < RING_ROUNDS; round++)
    {
        if (sceKernelWaitSema(g_ringSema[place], 1, NULL) < 0)
        {
            return -1;
        }
        g_ringTaken[place]++;
        if (place == 1)
        {
            sceKernelSignalSema(g_ringSema[next], 1);
            ring_work(4000);
        }
        else
        {
            ring_work(1500);
            sceKernelSignalSema(g_ringSema[next], 1);
            ring_work(3500);
        }
        sceKernelGetThreadId();
    }
    return 0;
}

static void check_signal_ring(void)
{
    static const int cores[3] = {SCE_KERNEL_CPU_MASK_USER_0, SCE_KERNEL_CPU_MASK_USER_1, SCE_KERNEL_CPU_MASK_USER_2};
    int oldAffinity = sceKernelGetThreadCpuAffinityMask(sceKernelGetThreadId());
    sceKernelChangeThreadCpuAffinityMask(sceKernelGetThreadId(), cores[0]);
    SceUID threads[3] = {-1, -1, -1};
    for (int place = 0; place < 3; place++)
    {
        g_ringTaken[place] = 0;
        g_ringSema[place] = sceKernelCreateSema("vstest_ring", 0, 0, RING_ROUNDS, NULL);
    }
    for (int place = 1; place < 3; place++)
    {
        threads[place] = sceKernelCreateThread("vstest_ring", ring_thread, DEFAULT_PRIORITY, STACK_SIZE, 0, cores[place],
                                               NULL);
        sceKernelStartThread(threads[place], sizeof(place), &place);
    }

    SceUInt64 slowest = 0;
    int slowRounds = 0;
    SceUInt timeout = 5000000;
    for (int round = 0; round < RING_ROUNDS; round++)
    {
        SceUInt64 start = sceKernelGetProcessTimeWide();
        sceKernelSignalSema(g_ringSema[1], 1);
        SceUID slowCall = sceKernelCreateThread("vstest_ring_slow", exit_status_thread, DEFAULT_PRIORITY, RING_STACK_SIZE,
                                                0, 0, NULL);
        sceKernelDeleteThread(slowCall);
        if (sceKernelWaitSema(g_ringSema[0], 1, &timeout) < 0)
        {
            break;
        }
        g_ringTaken[0]++;
        ring_work(3800);
        sceKernelGetThreadId();
        SceUInt64 elapsed = sceKernelGetProcessTimeWide() - start;
        slowest = elapsed > slowest ? elapsed : slowest;
        slowRounds += elapsed > RING_ROUND_LIMIT_US;
    }
    int ends = wait_and_delete(threads[1]) | wait_and_delete(threads[2]);
    for (int place = 0; place < 3; place++)
    {
        sceKernelDeleteSema(g_ringSema[place]);
    }
    sceKernelChangeThreadCpuAffinityMask(sceKernelGetThreadId(), oldAffinity);
    result_timing(AREA, "signal_ring",
                  ends == 0 && g_ringTaken[0] == RING_ROUNDS && g_ringTaken[1] == RING_ROUNDS && g_ringTaken[2] == RING_ROUNDS,
                  slowRounds == 0, "signals taken %d %d %d (want %d each), %d rounds over %d us, slowest %llu us",
                  g_ringTaken[0], g_ringTaken[1], g_ringTaken[2], RING_ROUNDS, slowRounds, RING_ROUND_LIMIT_US,
                  (unsigned long long)slowest);
}

/* ---- game scenario (The Deer God, Unity/Mono; .claude catalogue and the suite's GameScenarios.UnityMonoAbortRedirectTests):
 * the process's exception thread waits in sceKernelWaitExceptionForMono, as Mono's does. (1) A Thumb copy's preload
 * (PLD / PLI [r1, #0xC0]) past its block into unmapped memory never aborts: the copy goes on, the runtime gets nothing.
 * (2) A real load of an unmapped address goes to the runtime, which redirects the thread the way Mono does (pc = its
 * handler, r0 = 0, r1 = the return address, lr = the faulting pc, the CPSR as read) and resumes it in its handler.
 * Had the preload aborted, the runtime would send the Thumb thread to Mono's ARM handler with T still set (the kernel
 * takes T from the context's CPSR), the handler would abort again and the thread would loop: a second abort of the
 * thread goes to a bail-out that ends it with 0xDEAD, so the check ends instead of looping. */
#define MONO_KIND_DATA_ABORT 0x1
#define MONO_INFO_SIZE 0x18
#define MONO_CONTEXT_SIZE 0x58
#define MONO_COPIED 0x55
#define MONO_HANDLED 0x78
#define MONO_BAILED 0xDEAD
#define MONO_WAIT_US 1000000

/* SceKernelForMono (libkernel 3.74, stubs/firmware_stubs.yml) */
int sceKernelWaitExceptionForMono(unsigned int mask, void *info, SceUInt32 *timeout);
int sceKernelGetThreadContextForMono(SceUID thread, void *cpuContext, void *vfpContext);
int sceKernelSetThreadContextForMono(SceUID thread, const void *cpuContext, const void *vfpContext);
int sceKernelResumeThreadForMono(SceUID thread);

static volatile unsigned int g_monoHandler;
static volatile SceUID g_monoUids[2];
static volatile uintptr_t g_monoNullObject; /* a null object: its field at +8 is unmapped */
/* game scenario (Merum and the other PlayStation Mobile titles; the suite's GameScenarios.PsmMonoBridgeExceptionTests):
 * Mono's ARM JIT code reads a field of a null object, and the PSM runtime sends the thread to a Thumb function of its
 * own (CPSR.T set, sp - 0x10) */
#define MONO_CPSR_THUMB 0x20
static volatile bool g_monoPsmRedirect;

void vstest_mono_handler_exit(unsigned int value)
{
    sceKernelExitThread((int)value);
}

/* Mono's handler as ARM code; its first word does nothing as ARM (mov r6, #0) and is "ldr r0, [r0]" as Thumb, so run
 * as Thumb it aborts at once (r0 = 0) as the game's did */
__attribute__((naked, target("arm"))) void vstest_mono_arm_handler(void)
{
    __asm__ volatile(".word 0xE3A06800\n\t"
                     "mov r0, #0x77\n\t"
                     "ldr r3, =vstest_mono_handler_exit\n\t"
                     "bx r3\n\t"
                     ".ltorg\n\t");
}

__attribute__((target("thumb"), noinline)) static void mono_thumb_handler(void)
{
    sceKernelExitThread(MONO_HANDLED);
}

__attribute__((target("thumb"), noinline)) static void mono_thumb_bail(void)
{
    sceKernelExitThread(MONO_BAILED);
}

/* the end of the game's Thumb memcpy: preloads 0xC0 bytes past r1 = 0 (page 0, unmapped) */
__attribute__((target("thumb"), noinline)) static int mono_copy_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    __asm__ volatile("movs r1, #0\n\t"
                     "pld [r1, #0xC0]\n\t"
                     "pli [r1, #0xC0]\n\t"
                     :
                     :
                     : "r1", "memory");
    sceKernelExitThread(MONO_COPIED);
    return 0;
}

/* Thumb game code reading a field of a null object */
__attribute__((target("thumb"), noinline)) static int mono_null_load_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    volatile unsigned int *field = (volatile unsigned int *)(g_monoNullObject + 8);
    unsigned int value = *field;
    sceKernelExitThread((int)value);
    return 0;
}

/* Mono's ARM JIT code reading a field of a null object (PlayStation Mobile's implicit null check) */
__attribute__((target("arm"), noinline)) static int mono_jit_null_load_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    volatile unsigned int *field = (volatile unsigned int *)(g_monoNullObject + 8);
    unsigned int value = *field;
    sceKernelExitThread((int)value);
    return 0;
}

static int mono_exception_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    for (int i = 0; i < 2; i++)
    {
        unsigned int info[MONO_INFO_SIZE / 4];
        unsigned int context[MONO_CONTEXT_SIZE / 4];
        memset(info, 0, sizeof(info));
        info[0] = MONO_INFO_SIZE;
        SceUInt32 timeout = MONO_WAIT_US;
        if (sceKernelWaitExceptionForMono(MONO_KIND_DATA_ABORT, info, &timeout) < 0)
        {
            break;
        }

        SceUID thread = (SceUID)info[1];
        g_monoUids[i] = thread;
        memset(context, 0, sizeof(context));
        context[0] = MONO_CONTEXT_SIZE;
        sceKernelGetThreadContextForMono(thread, context, NULL);
        unsigned int *registers = &context[2];
        if (i == 0)
        {
            unsigned int returnAddress = registers[14];
            registers[0] = 0;
            registers[1] = returnAddress;
            registers[14] = registers[15];
            registers[15] = g_monoHandler & ~1u;
            if (g_monoPsmRedirect)
            {
                /* the PSM runtime's redirect of ARM JIT code: its Thumb throw path, CPSR.T set, sp - 0x10 */
                context[1] |= MONO_CPSR_THUMB;
                registers[13] -= 0x10;
            }
        }
        else
        {
            registers[0] = MONO_BAILED;
            registers[15] = (unsigned int)(uintptr_t)mono_thumb_bail & ~1u;
        }

        /* the CPSR (context[1]) goes back as it was read, as Mono leaves it */
        sceKernelSetThreadContextForMono(thread, context, NULL);
        sceKernelResumeThreadForMono(thread);
    }
    return 0;
}

static void check_mono_scenario(const char *check, SceKernelThreadEntry game, unsigned int handler, int expected,
                                int expectedAborts)
{
    g_monoHandler = handler;
    g_monoUids[0] = 0;
    g_monoUids[1] = 0;
    SceUID runtime = start_thread("VsMonoExceptions", mono_exception_thread, 0);
    bool waiting = false;
    for (int poll = 0; poll < 1000 && runtime >= 0 && !waiting; poll++)
    {
        SceKernelThreadInfo threadInfo;
        memset(&threadInfo, 0, sizeof(threadInfo));
        threadInfo.size = sizeof(threadInfo);
        waiting = sceKernelGetThreadInfo(runtime, &threadInfo) >= 0 && (threadInfo.status & SCE_THREAD_WAITING) != 0;
        if (!waiting)
        {
            sceKernelDelayThread(1000);
        }
    }

    SceUID gameThread = start_thread("VsMonoGameThread", game, 0);
    int gameStatus = gameThread >= 0 ? wait_and_delete(gameThread) : gameThread;
    int runtimeStatus = runtime >= 0 ? wait_and_delete(runtime) : runtime;
    int aborts = (g_monoUids[0] != 0) + (g_monoUids[1] != 0);
    result_check(AREA, check, waiting && gameStatus == expected && aborts == expectedAborts && runtimeStatus == 0,
                 "thread ended with 0x%X (want 0x%X; 0xDEAD = it aborted again in the runtime's handler), aborts to the runtime %d (want %d)",
                 (unsigned int)gameStatus, (unsigned int)expected, aborts, expectedAborts);
}

/* ---- a jump to an address without code (lr = 0x10, the register state of Jak and Daxter Collection's
 * F3DPlaybackThread in the report): the ARM takes a prefetch abort at the target, never a host exception; a runtime
 * waiting for the process's prefetch aborts gets the thread with pc and lr as they were, and resumes it in its handler.
 * The parent only observes the thread's end. */
#define MONO_KIND_PREFETCH_ABORT 0x100
#define PREFETCH_TARGET 0x10u
#define PREFETCH_NOT_TAKEN 0x99

static volatile unsigned int g_prefetchKind;
static volatile unsigned int g_prefetchPc;
static volatile unsigned int g_prefetchLr;

__attribute__((target("thumb"), noinline)) static int prefetch_jump_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    __asm__ volatile("movs r1, #0x10\n\t"
                     "mov lr, r1\n\t"
                     "movs r0, #0x11\n\t"
                     "bx r0\n\t"
                     :
                     :
                     : "r0", "r1", "lr", "memory");
    sceKernelExitThread(PREFETCH_NOT_TAKEN);
    return 0;
}

static int prefetch_runtime_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    unsigned int info[MONO_INFO_SIZE / 4];
    unsigned int context[MONO_CONTEXT_SIZE / 4];
    memset(info, 0, sizeof(info));
    info[0] = MONO_INFO_SIZE;
    SceUInt32 timeout = MONO_WAIT_US;
    if (sceKernelWaitExceptionForMono(MONO_KIND_PREFETCH_ABORT, info, &timeout) < 0)
    {
        return 1;
    }

    SceUID thread = (SceUID)info[1];
    g_prefetchKind = info[2];
    memset(context, 0, sizeof(context));
    context[0] = MONO_CONTEXT_SIZE;
    sceKernelGetThreadContextForMono(thread, context, NULL);
    unsigned int *registers = &context[2];
    g_prefetchPc = registers[15];
    g_prefetchLr = registers[14];
    registers[15] = (unsigned int)(uintptr_t)mono_thumb_handler & ~1u;
    context[1] |= MONO_CPSR_THUMB;
    sceKernelSetThreadContextForMono(thread, context, NULL);
    sceKernelResumeThreadForMono(thread);
    return 0;
}

static void check_prefetch_abort_to_runtime(void)
{
    g_prefetchKind = 0;
    g_prefetchPc = 0;
    g_prefetchLr = 0;
    SceUID runtime = start_thread("VsPrefetchRuntime", prefetch_runtime_thread, 0);
    bool waiting = false;
    for (int poll = 0; poll < 1000 && runtime >= 0 && !waiting; poll++)
    {
        SceKernelThreadInfo threadInfo;
        memset(&threadInfo, 0, sizeof(threadInfo));
        threadInfo.size = sizeof(threadInfo);
        waiting = sceKernelGetThreadInfo(runtime, &threadInfo) >= 0 && (threadInfo.status & SCE_THREAD_WAITING) != 0;
        if (!waiting)
        {
            sceKernelDelayThread(1000);
        }
    }

    SceUID jumper = start_thread("VsPrefetchJumper", prefetch_jump_thread, 0);
    int jumperStatus = jumper >= 0 ? wait_and_delete(jumper) : jumper;
    int runtimeStatus = runtime >= 0 ? wait_and_delete(runtime) : runtime;
    result_check(AREA, "prefetch_abort_jump_to_0x10", waiting && jumperStatus == MONO_HANDLED && runtimeStatus == 0
                 && g_prefetchKind == MONO_KIND_PREFETCH_ABORT && (g_prefetchPc & ~1u) == PREFETCH_TARGET
                 && g_prefetchLr == PREFETCH_TARGET,
                 "thread ended with 0x%X (want 0x%X), runtime 0x%X, kind 0x%X (want 0x100), pc 0x%X lr 0x%X (want 0x10)",
                 (unsigned int)jumperStatus, (unsigned int)MONO_HANDLED, (unsigned int)runtimeStatus, g_prefetchKind,
                 g_prefetchPc, g_prefetchLr);
}

/* A deleted thread's stack goes back with it, as the Vita's kernel frees a thread's stack when the thread is deleted:
 * a thread with a 4 MiB stack made and deleted 512 times (2 GiB in all, more than the user memory holds at once) is
 * made every time. A game that makes and deletes threads all the time ran out of memory when the stacks stayed. */
static void check_delete_gives_back_stack(void)
{
    const int rounds = 512;
    const SceSize bigStack = 4 * 1024 * 1024;
    int made = 0;
    SceUID refused = 0;
    for (int round = 0; round < rounds; round++)
    {
        SceUID thread = sceKernelCreateThread("vstest_big_stack", exit_status_thread, DEFAULT_PRIORITY, bigStack, 0, 0,
                                              NULL);
        if (thread < 0)
        {
            refused = thread;
            break;
        }
        sceKernelDeleteThread(thread);
        made++;
    }
    result_check(AREA, "delete_gives_back_stack", made == rounds, "%d of %d made (0x%08X)", made, rounds,
                 (unsigned int)refused);
}

#define EXIT_DELETE_ROUNDS 20
#define EXIT_DELETE_STACK (32 * 1024)
#define EXIT_DELETE_STATUS 0x55
#define ERROR_UNKNOWN_THREAD_ID 0x80028021

static int exit_delete_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    sceKernelExitDeleteThread(EXIT_DELETE_STATUS);
    return 0;
}

static void *thread_stack(SceUID thread)
{
    SceKernelThreadInfo info;
    memset(&info, 0, sizeof(info));
    info.size = sizeof(info);
    if (sceKernelGetThreadInfo(thread, &info) < 0)
    {
        return NULL;
    }
    return info.stack;
}

/* A thread that ends with sceKernelExitDeleteThread has its stack back by the time the thread waiting for its end
 * runs again: the next thread made with the same stack size gets the same stack, 20 times in a row. On a phone the
 * waiter ran before the stack was given back (the ending host thread was still writing its log line) and what it
 * allocated next moved, one boot in five; a save state then found its modules elsewhere. The wait may also come
 * after the thread is gone (UNKNOWN_THREAD_ID): both are a finished thread. */
static void check_exit_delete_gives_back_stack_before_wake(void)
{
    int same = 0;
    int waitsOk = 0;
    void *firstStack = NULL;
    void *lastStack = NULL;
    int lastWait = 0;
    for (int round = 0; round < EXIT_DELETE_ROUNDS; round++)
    {
        SceUID thread = sceKernelCreateThread("vstest_exit_delete", exit_delete_thread, DEFAULT_PRIORITY,
                                              EXIT_DELETE_STACK, 0, 0, NULL);
        if (thread < 0)
        {
            lastWait = thread;
            break;
        }
        lastStack = thread_stack(thread);
        if (round == 0)
        {
            firstStack = lastStack;
        }
        if (lastStack != NULL && lastStack == firstStack)
        {
            same++;
        }
        sceKernelStartThread(thread, 0, NULL);
        int exitStatus = -1;
        SceUInt timeout = 5000000;
        lastWait = sceKernelWaitThreadEnd(thread, &exitStatus, &timeout);
        if ((lastWait == 0 && exitStatus == EXIT_DELETE_STATUS) || (unsigned int)lastWait == ERROR_UNKNOWN_THREAD_ID)
        {
            waitsOk++;
        }
    }
    result_check(AREA, "exit_delete_stack_back_before_wake", same == EXIT_DELETE_ROUNDS && waitsOk == EXIT_DELETE_ROUNDS,
                 "%d of %d on the first stack %p (last %p), %d waits ok (last 0x%08X)", same, EXIT_DELETE_ROUNDS,
                 firstStack, lastStack, waitsOk, (unsigned int)lastWait);
}

void test_threads_run(void)
{
    results_clear_area(AREA);
    app_show_progress("Threads and sync", "threads, mutexes, semaphores ...");
    check_thread_basics();
    check_delete_gives_back_stack();
    check_exit_delete_gives_back_stack_before_wake();
    check_mutexes();
    check_semaphores();
    app_show_progress("Threads and sync", "event flags, message pipes, condition variables, timers ...");
    check_event_flags();
    check_message_pipe();
    check_message_pipe_size_zero();
    check_condition_variable();
    check_service_call_start_race();
    check_start_then_set_flag();
    check_signal_ring();
    check_timing();
    app_show_progress("Threads and sync", "mixer round deadline (VFP vector jobs) ...");
    check_mixer_deadline("mixer_round_deadline", false);
    app_show_progress("Threads and sync", "mixer round deadline with a busy loader thread ...");
    check_mixer_deadline("mixer_round_deadline_loader", true);
    app_show_progress("Threads and sync", "wake-up latency (signal to wait, short delays) ...");
    check_signal_wake("wake_latency_sema", 0);
    check_signal_wake("wake_latency_sema_polling", 1);
    check_delay_lateness("delay_late_500us", 500);
    check_delay_lateness("delay_late_1000us", 1000);
    check_delay_round();
    test_jit_state_store_groups("jit_state_store_groups_no_handler"); /* the waiting runtime below is the first handler */
    app_show_progress("Threads and sync", "a managed runtime taking aborts (Mono) ...");
    check_mono_scenario("mono_preload_never_aborts", mono_copy_thread, (unsigned int)(uintptr_t)vstest_mono_arm_handler,
                        MONO_COPIED, 0);
    check_mono_scenario("mono_null_load_to_runtime", mono_null_load_thread, (unsigned int)(uintptr_t)mono_thumb_handler,
                        MONO_HANDLED, 1);
    g_monoPsmRedirect = true;
    check_mono_scenario("psm_jit_null_to_thumb_throw_path", mono_jit_null_load_thread,
                        (unsigned int)(uintptr_t)mono_thumb_handler, MONO_HANDLED, 1);
    g_monoPsmRedirect = false;
    check_prefetch_abort_to_runtime();
    app_show_progress("Threads and sync", "VFP NaN results (sign and order) ...");
    test_vfp_nan_run();
    app_show_progress("Threads and sync", "guest registers across blocks, HLE calls and threads ...");
    test_jit_state_run();
    app_show_progress("Threads and sync", "code written and rewritten in executable memory ...");
    test_vm_code_run();
    app_show_progress("Threads and sync", "code that an earlier run translated ...");
    test_code_store_run();
}
