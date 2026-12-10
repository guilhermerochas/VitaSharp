/*
 * The GXM display queue and displayQueueMaxPendingCount, before the app's own GXM starts (sceGxmInitialize runs once
 * per initialisation, so the case initialises GXM with a count of 1, then of 2, and terminates it each time).
 *
 * libgxm 3.74 keeps at most displayQueueMaxPendingCount entries pending, and an entry is pending until its callback
 * has returned: sceGxmDisplayQueueAddEntry waits, in the calling thread, on an event flag the display queue thread sets
 * after each callback. A game thread (priority 129, on the first core) adds 6 entries as fast as it can; the callback
 * holds the display queue thread for 2 vblanks (4 with a count of 1, see HOLD_VBLANKS_COUNT_1), as a game's flip
 * callback waiting for its swap interval does.
 * Checked, in the console's clocks (vblank counter):
 *   - when sceGxmDisplayQueueAddEntry of entry i returns, at least i - count callbacks have returned (count 1: the call
 *     waits for the previous callback; count 2: one entry more may wait in the queue);
 *   - with a count of 1, a thread of lower priority on the same core runs while the game thread waits for the
 *     callback (the wait is a thread manager wait: it holds no core), before the call returns. Callback 1 is held
 *     by a semaphore that only that thread releases, after it has looked at the state: entry 2 always finds
 *     callback 1 pending, however long the host held the game thread back (a vblank hold was a deadline against the
 *     host: creating and starting the thread on a loaded host took longer than 4 vblanks);
 *   - the frames are paced by the callback: 2 vblanks per frame (never fewer; more only on a busy host: SKIP).
 */
#include <stdio.h>
#include <string.h>

#include <psp2/display.h>
#include <psp2/gxm.h>
#include <psp2/kernel/threadmgr.h>

#include "app.h"

#define AREA "display"
#define ENTRY_COUNT 6
#define VBLANKS_PER_FRAME 2
/* With a count of 1 the callbacks after the first hold 4 vblanks (the first waits for the lower priority thread). */
#define HOLD_VBLANKS_COUNT_1 4
/* Callback 1 of the count-1 run waits for the lower priority thread's signal: this long only if it never comes (a
 * wait that holds the core), so the case ends instead of hanging. */
#define CALLBACK_1_RELEASE_TIMEOUT_MICROSECONDS 10000000
#define GAME_PRIORITY 129
#define OTHER_PRIORITY 160
#define STACK_SIZE 0x4000
#define FIRST_CORE 0x10000
#define OTHER_END_TIMEOUT_MICROSECONDS 2000000

typedef struct QueueRun
{
    int pendingCount;
    int holdVblanks;
    volatile int callbacksReturned;
    volatile int entryReturned;
    int returnedAtEntry[ENTRY_COUNT + 1];
    int callbackEndVcount[ENTRY_COUNT + 1];
    volatile int otherRan;
    int otherSawCallbacks;
    int otherSawEntry2Returned;
    SceUID otherThread;
    SceUID callback1Release;
    int vcountEntry1Returned;
    int vcountBeforeEntry2;
    int callbacksBeforeEntry2;
    SceGxmSyncObject *sync[2];
} QueueRun;

static QueueRun g_run;

typedef struct QueueEntryData
{
    int entry;
} QueueEntryData;

static void queue_callback(const void *callbackData)
{
    const QueueEntryData *data = (const QueueEntryData *)callbackData;
    if (data->entry == 1 && g_run.callback1Release > 0)
    {
        /* held until the lower priority thread has run (it signals after looking at the state) */
        SceUInt timeout = CALLBACK_1_RELEASE_TIMEOUT_MICROSECONDS;
        sceKernelWaitSema(g_run.callback1Release, 1, &timeout);
    }
    else
    {
        sceDisplayWaitVblankStartMulti(g_run.holdVblanks);
    }
    if (data->entry >= 1 && data->entry <= ENTRY_COUNT)
    {
        g_run.callbackEndVcount[data->entry] = sceDisplayGetVcount();
    }
    g_run.callbacksReturned++;
}

static int other_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    g_run.otherSawCallbacks = g_run.callbacksReturned;
    g_run.otherSawEntry2Returned = g_run.entryReturned >= 2;
    g_run.otherRan = 1;
    if (g_run.callback1Release > 0)
    {
        sceKernelSignalSema(g_run.callback1Release, 1);
    }
    return sceKernelExitThread(0);
}

static int game_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    for (int entry = 1; entry <= ENTRY_COUNT; entry++)
    {
        if (entry == 2 && g_run.pendingCount == 1)
        {
            /* lower priority, same core: it can only run while this thread waits */
            SceUID other = sceKernelCreateThread("vstest_dq_other", other_thread, OTHER_PRIORITY, STACK_SIZE, 0,
                                                 FIRST_CORE, NULL);
            if (other >= 0)
            {
                g_run.otherThread = other;
                sceKernelStartThread(other, 0, NULL);
            }
        }
        if (entry == 2)
        {
            /* with a count of 1 the first callback holds the display queue thread until the lower priority thread
             * has run: callback 1 is still pending here (the vblanks are only how long this thread took) */
            g_run.vcountBeforeEntry2 = sceDisplayGetVcount();
            g_run.callbacksBeforeEntry2 = g_run.callbacksReturned;
        }
        QueueEntryData data;
        data.entry = entry;
        SceGxmSyncObject *oldBuffer = g_run.sync[(entry + 1) % 2];
        SceGxmSyncObject *newBuffer = g_run.sync[entry % 2];
        sceGxmDisplayQueueAddEntry(oldBuffer, newBuffer, &data);
        g_run.returnedAtEntry[entry] = g_run.callbacksReturned;
        g_run.entryReturned = entry;
        if (entry == 1)
        {
            g_run.vcountEntry1Returned = sceDisplayGetVcount();
        }
    }
    sceGxmDisplayQueueFinish();
    return sceKernelExitThread(0);
}

static void run_queue(int pendingCount)
{
    memset(&g_run, 0, sizeof(g_run));
    g_run.pendingCount = pendingCount;
    g_run.holdVblanks = pendingCount == 1 ? HOLD_VBLANKS_COUNT_1 : VBLANKS_PER_FRAME;
    char check[48];
    SceGxmInitializeParams parameters;
    memset(&parameters, 0, sizeof(parameters));
    parameters.displayQueueMaxPendingCount = (unsigned int)pendingCount;
    parameters.displayQueueCallback = queue_callback;
    parameters.displayQueueCallbackDataSize = sizeof(QueueEntryData);
    parameters.parameterBufferSize = SCE_GXM_DEFAULT_PARAMETER_BUFFER_SIZE;
    int initialized = sceGxmInitialize(&parameters);
    snprintf(check, sizeof(check), "display_queue_%d_init", pendingCount);
    result_check(AREA, check, initialized == 0, "0x%08X", (unsigned int)initialized);
    if (initialized != 0)
    {
        return;
    }

    bool synced = sceGxmSyncObjectCreate(&g_run.sync[0]) == 0 && sceGxmSyncObjectCreate(&g_run.sync[1]) == 0;
    if (pendingCount == 1)
    {
        SceUID release = sceKernelCreateSema("vstest_dq_release", 0, 0, 1, NULL);
        g_run.callback1Release = release > 0 ? release : 0;
    }
    SceUID game = sceKernelCreateThread("vstest_dq_game", game_thread, GAME_PRIORITY, STACK_SIZE, 0, FIRST_CORE, NULL);
    if (synced && game >= 0)
    {
        sceKernelStartThread(game, 0, NULL);
        sceKernelWaitThreadEnd(game, NULL, NULL);
        sceKernelDeleteThread(game);
    }
    /* the lower priority thread is ended and deleted before the next case, whatever the host did to the timing */
    int otherEnded = 1;
    if (g_run.otherThread > 0)
    {
        SceUInt waitMicroseconds = OTHER_END_TIMEOUT_MICROSECONDS;
        otherEnded = sceKernelWaitThreadEnd(g_run.otherThread, NULL, &waitMicroseconds) >= 0;
        sceKernelDeleteThread(g_run.otherThread);
    }
    if (g_run.callback1Release > 0)
    {
        sceKernelDeleteSema(g_run.callback1Release);
    }

    /* the contract of the count: entry i returns once i - count callbacks returned */
    int firstShort = 0;
    for (int entry = 1; entry <= ENTRY_COUNT && synced; entry++)
    {
        if (g_run.returnedAtEntry[entry] < entry - pendingCount && firstShort == 0)
        {
            firstShort = entry;
        }
    }
    snprintf(check, sizeof(check), "display_queue_%d_pending_limit", pendingCount);
    result_check(AREA, check, synced && game >= 0 && g_run.entryReturned == ENTRY_COUNT && firstShort == 0,
                 "callbacks returned when entries 1-6 returned: %d %d %d %d %d %d", g_run.returnedAtEntry[1],
                 g_run.returnedAtEntry[2], g_run.returnedAtEntry[3], g_run.returnedAtEntry[4],
                 g_run.returnedAtEntry[5], g_run.returnedAtEntry[6]);

    if (pendingCount == 1)
    {
        /* the check needs entry 2 to wait for callback 1: callback 1 waits for the lower priority thread, so it can only
         * have returned before entry 2 if that wait timed out (the thread never ran) */
        int waitedForCallback = g_run.callbacksBeforeEntry2 == 0;
        int passed = waitedForCallback && g_run.otherRan && !g_run.otherSawEntry2Returned &&
                     g_run.otherSawCallbacks == 0 && otherEnded;
        if (waitedForCallback)
        {
            result_check(AREA, "display_queue_1_other_thread_runs", passed,
                         "ran %d, entry 2 returned %d, callbacks returned %d, ended %d, %d of %d vblanks used",
                         g_run.otherRan, g_run.otherSawEntry2Returned, g_run.otherSawCallbacks, otherEnded,
                         g_run.vcountBeforeEntry2 - g_run.vcountEntry1Returned, g_run.holdVblanks);
        }
        else
        {
            result_check(AREA, "display_queue_1_other_thread_runs", 0,
                         "timeout: callback 1 returned before entry 2 (%d callbacks, %d of %d vblanks used)",
                         g_run.callbacksBeforeEntry2, g_run.vcountBeforeEntry2 - g_run.vcountEntry1Returned,
                         g_run.holdVblanks);
        }
    }

    /* pacing: each callback waits 2 vblanks, the next one starts right after it */
    int fewest = 1000;
    int most = 0;
    for (int entry = 2; entry <= ENTRY_COUNT; entry++)
    {
        int vblanks = (int)(g_run.callbackEndVcount[entry] - g_run.callbackEndVcount[entry - 1]);
        fewest = vblanks < fewest ? vblanks : fewest;
        most = vblanks > most ? vblanks : most;
    }
    int total = g_run.callbackEndVcount[ENTRY_COUNT] - g_run.callbackEndVcount[1];
    snprintf(check, sizeof(check), "display_queue_%d_frames_delivered", pendingCount);
    result_check(AREA, check, g_run.callbacksReturned == ENTRY_COUNT, "%d of %d entries flipped",
                 g_run.callbacksReturned, ENTRY_COUNT);
    /* frames per second in the vblank clock (59.94 Hz): 2 vblanks per frame is 29.97 fps, never faster */
    int centiFps = total > 0 ? (int)((ENTRY_COUNT - 1) * 599400LL / (total * 100LL)) : 0;
    snprintf(check, sizeof(check), "display_queue_%d_vblanks_per_frame", pendingCount);
    result_timing(AREA, check, g_run.callbacksReturned == ENTRY_COUNT && fewest >= g_run.holdVblanks,
                  most == g_run.holdVblanks, "%d vblanks for %d frames (%d-%d each, %d.%02d fps), %d callbacks", total,
                  ENTRY_COUNT - 1, fewest, most, centiFps / 100, centiFps % 100, g_run.callbacksReturned);

    if (g_run.sync[0] != NULL)
    {
        sceGxmSyncObjectDestroy(g_run.sync[0]);
    }
    if (g_run.sync[1] != NULL)
    {
        sceGxmSyncObjectDestroy(g_run.sync[1]);
    }
    sceGxmTerminate();
}

void test_display_queue_run(void)
{
    run_queue(1);
    run_queue(2);
}
