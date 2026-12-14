/*
 * A voice fed from a file by the lowest-priority thread, behind three threads that take the three cores at once; part of
 * the audio area.
 *
 * The NGS voice loops over a ring of 85 ms and each block holds its own constant level, so the master buss says which
 * block was heard. The reader (priority 170, any core) reads the next block of the file into the place of the one just
 * played. Three threads (priority 100), each pinned to a core of its own, are busy together 25 ms of every 40.
 *
 * What a Vita does: the threadmgr of firmware 3.74 picks the ready thread of the highest priority for each core and has
 * no time slice, so with a higher-priority runner pinned to each of the three cores the reader gets none until one of
 * them sleeps. It is not test_ngs.c's case, where the three threads share core 0 and the reader goes on elsewhere: here
 * an emulator has no core to give it either. The reader then has 15 ms of every 40 for four blocks of 2 KB.
 * What is not known: how long the console's memory card takes for those reads, so whether every block arrives in time
 * there. Checks (a FAIL is wrong on the console too):
 *   ngs_deadline_free_delivered, ngs_deadline_cores_taken_delivered
 *       every block was read whole and in order, the voice played every round and all threads ended
 * A block heard late is never a FAIL: the result is then a SKIP (result_timing). The value has the blocks heard late,
 * the longest time from a block's end to its refill, the longest read, and the reads that ended well inside a busy
 * stretch (by the rule above a Vita has none, unless a load thread began late).
 */
#include <string.h>

#include <psp2/io/fcntl.h>
#include <psp2/io/stat.h>
#include <psp2/kernel/cpu.h>
#include <psp2/kernel/processmgr.h>
#include <psp2/kernel/threadmgr.h>

#include "app.h"

#define AREA "audio"
#define GRANULARITY 512
#define BLOCK_SAMPLES (GRANULARITY * 2)
#define BLOCK_BYTES (BLOCK_SAMPLES * 2)
#define RING_BLOCKS 8
#define ROUNDS 150
#define ROUND_US 10667
#define LEVELS 29 /* more than the ring's blocks, no divisor in common: a stale block never has the right level */
#define VOICE_PRIORITY 70
#define LOAD_PRIORITY 100
#define READER_PRIORITY 170
#define LOAD_THREADS 3
#define LOAD_PERIOD_US 40000
#define LOAD_BUSY_US 25000
#define LOAD_PERIODS 45 /* longer than the rounds */
#define EDGE_US 3000
#define THREAD_STACK (16 * 1024)
#define END_TIMEOUT_US 20000000
#define STREAM_PATH VSTEST_DATA_DIR "/stream.bin"

typedef unsigned int NgsHandle;

/* VitaSDK ships the SceNgsUser stubs but no user header (as in test_ngs.c). */
typedef struct NgsPlayerBlock
{
    int moduleId;
    int channel;
    unsigned int descriptorId;
    unsigned int descriptorSize;
    const void *buffer;
    int bytes;
    short loops;
    short next;
    unsigned char unused[36];
    float frequency;
    float scalar;
    unsigned char tail[12];
    signed char channels;
    signed char unusedTail[7];
} NgsPlayerBlock;

int sceNgsSystemUpdate(NgsHandle system);
int sceNgsVoiceSetParamsBlock(NgsHandle voice, const void *block, unsigned int size, int *errors);
int sceNgsVoicePlay(NgsHandle voice);
int sceNgsVoiceKill(NgsHandle voice);
int sceNgsVoiceGetStateData(NgsHandle voice, unsigned int module, void *memory, unsigned int size);

static int16_t g_ring[RING_BLOCKS * BLOCK_SAMPLES];
static int16_t g_heard[BLOCK_SAMPLES];
static int16_t g_read[BLOCK_SAMPLES];
static NgsHandle g_system;
static NgsHandle g_master;
static SceUID g_room;
static SceUID g_file;
static SceUInt64 g_start;
static bool g_loaded;
static volatile SceUInt64 g_playedAt[ROUNDS];
/* each written by one thread and read after it ended */
static int g_played;
static int g_late;
static int g_firstLate;
static int g_delivered;
static int g_longestRefillUs;
static int g_longestReadUs;
static int g_readsWhileTaken;

static int16_t level_of(int round)
{
    return (int16_t)(1000 * (1 + round % LEVELS));
}

static void fill_block(int16_t *block, int round)
{
    for (int sample = 0; sample < BLOCK_SAMPLES; sample++)
    {
        block[sample] = level_of(round);
    }
}

static bool write_stream(void)
{
    SceUID file = sceIoOpen(STREAM_PATH, SCE_O_WRONLY | SCE_O_CREAT | SCE_O_TRUNC, 0777);
    if (file < 0)
    {
        return false;
    }
    bool complete = true;
    for (int round = 0; round < ROUNDS; round++)
    {
        fill_block(g_read, round);
        complete = sceIoWrite(file, g_read, BLOCK_BYTES) == BLOCK_BYTES && complete;
    }
    sceIoClose(file);
    return complete;
}

static int voice_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    for (int round = 0; round < ROUNDS; round++)
    {
        sceNgsSystemUpdate(g_system);
        memset(g_heard, 0, sizeof(g_heard));
        sceNgsVoiceGetStateData(g_master, 1, g_heard, sizeof(g_heard));
        if (g_heard[GRANULARITY] != level_of(round)) /* the middle of the block */
        {
            if (g_late == 0)
            {
                g_firstLate = round;
            }
            g_late++;
        }
        g_played++;
        g_playedAt[round] = sceKernelGetProcessTimeWide();
        sceKernelSignalSema(g_room, 1);
        sceKernelDelayThread(ROUND_US);
    }
    return 0;
}

/* The moment is inside a busy stretch, away from its ends. */
static bool cores_taken_at(SceUInt64 moment)
{
    if (!g_loaded || moment < g_start)
    {
        return false;
    }
    int phase = (int)((moment - g_start) % LOAD_PERIOD_US);
    return phase > EDGE_US && phase < LOAD_BUSY_US - EDGE_US;
}

static int reader_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    for (int round = RING_BLOCKS; round < ROUNDS; round++)
    {
        SceUInt timeout = END_TIMEOUT_US;
        if (sceKernelWaitSema(g_room, 1, &timeout) < 0)
        {
            return 0;
        }
        SceUInt64 begin = sceKernelGetProcessTimeWide();
        int bytes = sceIoRead(g_file, g_read, BLOCK_BYTES);
        SceUInt64 end = sceKernelGetProcessTimeWide();
        if (bytes == BLOCK_BYTES && g_read[0] == level_of(round) && g_read[BLOCK_SAMPLES - 1] == level_of(round))
        {
            g_delivered++;
        }
        memcpy(g_ring + (round % RING_BLOCKS) * BLOCK_SAMPLES, g_read, BLOCK_BYTES);
        int readUs = (int)(end - begin);
        int refillUs = (int)(sceKernelGetProcessTimeWide() - g_playedAt[round - RING_BLOCKS]);
        g_longestReadUs = readUs > g_longestReadUs ? readUs : g_longestReadUs;
        g_longestRefillUs = refillUs > g_longestRefillUs ? refillUs : g_longestRefillUs;
        g_readsWhileTaken += cores_taken_at(end);
    }
    return 0;
}

static int load_thread(SceSize argumentSize, void *argument)
{
    (void)argumentSize;
    (void)argument;
    for (int period = 0; period < LOAD_PERIODS; period++)
    {
        SceUInt64 begin = g_start + (SceUInt64)period * LOAD_PERIOD_US;
        SceUInt64 now = sceKernelGetProcessTimeWide();
        if (now < begin)
        {
            sceKernelDelayThread((SceUInt)(begin - now));
        }
        while (sceKernelGetProcessTimeWide() < begin + LOAD_BUSY_US)
        {
            for (volatile int spin = 0; spin < 2000; spin++)
            {
            }
        }
    }
    return 0;
}

static void play_ring(NgsHandle voice)
{
    NgsPlayerBlock block;
    memset(&block, 0, sizeof(block));
    block.descriptorId = 0x01015CE6u;
    block.descriptorSize = 84;
    block.buffer = g_ring;
    block.bytes = (int)sizeof(g_ring);
    block.loops = -1;
    block.next = -1;
    block.frequency = 48000.0f;
    block.scalar = 1.0f;
    block.channels = 2;
    int errors = 0;
    sceNgsVoiceKill(voice);
    sceNgsSystemUpdate(g_system);
    sceNgsVoiceSetParamsBlock(voice, &block, 8 + 84, &errors);
    sceNgsVoicePlay(voice);
}

/* Starts the threads and waits for their end; false when one could not be made or did not end. */
static bool run_threads(void)
{
    static const int cores[LOAD_THREADS] = {SCE_KERNEL_CPU_MASK_USER_0, SCE_KERNEL_CPU_MASK_USER_1,
                                            SCE_KERNEL_CPU_MASK_USER_2};
    SceUID threads[2 + LOAD_THREADS];
    int count = 0;
    threads[count++] = sceKernelCreateThread("vstest_file_reader", reader_thread, READER_PRIORITY, THREAD_STACK, 0,
                                             SCE_KERNEL_CPU_MASK_USER_ALL, NULL);
    for (int load = 0; g_loaded && load < LOAD_THREADS; load++)
    {
        threads[count++] = sceKernelCreateThread("vstest_core_load", load_thread, LOAD_PRIORITY, THREAD_STACK, 0,
                                                 cores[load], NULL);
    }
    threads[count++] = sceKernelCreateThread("vstest_file_voice", voice_thread, VOICE_PRIORITY, THREAD_STACK, 0,
                                             SCE_KERNEL_CPU_MASK_USER_0, NULL);
    bool complete = true;
    g_start = sceKernelGetProcessTimeWide() + 5000;
    for (int index = 0; index < count; index++)
    {
        complete = threads[index] >= 0 && sceKernelStartThread(threads[index], 0, NULL) >= 0 && complete;
    }
    for (int index = 0; index < count; index++)
    {
        SceUInt timeout = END_TIMEOUT_US;
        complete = sceKernelWaitThreadEnd(threads[index], NULL, &timeout) >= 0 && complete;
        sceKernelDeleteThread(threads[index]);
    }
    return complete;
}

static void check_file_stream(NgsHandle voice, const char *check, bool loaded)
{
    g_loaded = loaded;
    g_played = 0;
    g_late = 0;
    g_firstLate = -1;
    g_delivered = 0;
    g_longestRefillUs = 0;
    g_longestReadUs = 0;
    g_readsWhileTaken = 0;
    for (int round = 0; round < RING_BLOCKS; round++)
    {
        fill_block(g_ring + round * BLOCK_SAMPLES, round);
    }
    g_file = sceIoOpen(STREAM_PATH, SCE_O_RDONLY, 0);
    g_room = sceKernelCreateSema("vstest_file_room", 0, 0, ROUNDS, NULL);
    bool complete = g_file >= 0 && g_room >= 0;
    if (complete)
    {
        sceIoLseek(g_file, RING_BLOCKS * BLOCK_BYTES, SCE_SEEK_SET);
        play_ring(voice);
        complete = run_threads();
    }
    if (g_room >= 0)
    {
        sceKernelDeleteSema(g_room);
    }
    if (g_file >= 0)
    {
        sceIoClose(g_file);
    }
    bool delivered = complete && g_played == ROUNDS && g_delivered == ROUNDS - RING_BLOCKS;
    result_timing(AREA, check, delivered, g_late == 0,
                  "%d/%d; late %d (first %d), refill %d/%d us, read %d us, %d in busy", g_delivered,
                  ROUNDS - RING_BLOCKS, g_late, g_firstLate, g_longestRefillUs, RING_BLOCKS * ROUND_US, g_longestReadUs,
                  g_readsWhileTaken); /* a value holds 95 characters */
}

void test_ngs_deadline_run(unsigned int system, unsigned int master, unsigned int voice)
{
    g_system = system;
    g_master = master;
    sceIoMkdir(VSTEST_DATA_DIR, 0777);
    if (!write_stream())
    {
        result_add(AREA, "ngs_deadline_free_delivered", RESULT_FAIL, "cannot write %s", STREAM_PATH);
        return;
    }
    check_file_stream(voice, "ngs_deadline_free_delivered", false);
    check_file_stream(voice, "ngs_deadline_cores_taken_delivered", true);
    sceIoRemove(STREAM_PATH);
}
