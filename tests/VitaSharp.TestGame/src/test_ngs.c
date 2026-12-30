/*
 * NGS routing (run by the audio area): a simple voice (two outputs) plays PCM16 into the master buss. Routed from its
 * output 1 it must reach the master as from output 0 (every output of a voice definition carries the voice's sound:
 * Rayman Legends routes its sound effects from output 1, and only output 0 used to be mixed); a mixer buss has one
 * output, so its routing on output 1 carries nothing (the case that must not change).
 * VitaSDK ships the SceNgsUser stubs but no user header: the few calls are declared here.
 */
#include <stdio.h>
#include <malloc.h>
#include <stdlib.h>
#include <string.h>

#include <psp2/kernel/processmgr.h>
#include <psp2/kernel/threadmgr.h>

#include "app.h"

#define AREA "audio"
#define NGS_GRANULARITY 512
#define NGS_FRAMES 4096

typedef unsigned int NgsHandle;

typedef struct NgsSystemInitParams
{
    int maxRacks;
    int maxVoices;
    int granularity;
    int sampleRate;
    int unknown;
} NgsSystemInitParams;

typedef struct NgsRackDescription
{
    const void *definition;
    int voices;
    int channelsPerVoice;
    int maxPatchesPerInput;
    int patchesPerOutput;
    void *userReleaseData;
} NgsRackDescription;

typedef struct NgsBufferInfo
{
    void *data;
    unsigned int size;
} NgsBufferInfo;

typedef struct NgsPatchSetupInfo
{
    NgsHandle source;
    int sourceOutputIndex;
    int sourceOutputSubIndex;
    NgsHandle dest;
    int destInputIndex;
} NgsPatchSetupInfo;

/* module 0 of the simple voice: its params block (header, then the 84-byte player parameters) */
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

int sceNgsSystemGetRequiredMemorySize(const NgsSystemInitParams *params, unsigned int *size);
int sceNgsSystemInit(void *memory, unsigned int size, const NgsSystemInitParams *params, NgsHandle *system);
int sceNgsSystemRelease(NgsHandle system);
int sceNgsSystemUpdate(NgsHandle system);
int sceNgsRackGetRequiredMemorySize(NgsHandle system, const NgsRackDescription *description, unsigned int *size);
int sceNgsRackInit(NgsHandle system, NgsBufferInfo *buffer, const NgsRackDescription *description, NgsHandle *rack);
int sceNgsRackGetVoiceHandle(NgsHandle rack, unsigned int index, NgsHandle *voice);
int sceNgsRackRelease(NgsHandle rack, void *callback);
int sceNgsPatchCreateRouting(const NgsPatchSetupInfo *setup, NgsHandle *patch);
int sceNgsPatchRemoveRouting(NgsHandle patch);
int sceNgsVoicePatchSetVolumesMatrix(NgsHandle patch, const float *matrix);
int sceNgsVoiceSetParamsBlock(NgsHandle voice, const void *block, unsigned int size, int *errors);
int sceNgsVoicePlay(NgsHandle voice);
int sceNgsVoiceKill(NgsHandle voice);
int sceNgsVoiceGetStateData(NgsHandle voice, unsigned int module, void *memory, unsigned int size);
const void *sceNgsVoiceDefGetMasterBuss(void);
const void *sceNgsVoiceDefGetMixerBuss(void);
const void *sceNgsVoiceDefGetSimpleVoice(void);

static int16_t g_ngsPcm[NGS_FRAMES * 2];
static int16_t g_ngsOut[NGS_GRANULARITY * 2];

static NgsHandle ngs_rack(NgsHandle system, const void *definition, int channels)
{
    NgsRackDescription description;
    memset(&description, 0, sizeof(description));
    description.definition = definition;
    description.voices = 1;
    description.channelsPerVoice = channels;
    description.maxPatchesPerInput = 4;
    description.patchesPerOutput = 2;
    unsigned int size = 0;
    if (sceNgsRackGetRequiredMemorySize(system, &description, &size) < 0)
    {
        return 0;
    }
    NgsBufferInfo buffer;
    buffer.data = memalign(256, size);
    buffer.size = size;
    NgsHandle rack = 0;
    if (buffer.data == NULL || sceNgsRackInit(system, &buffer, &description, &rack) < 0)
    {
        return 0;
    }
    NgsHandle voice = 0;
    sceNgsRackGetVoiceHandle(rack, 0, &voice);
    return voice;
}

static NgsHandle ngs_route(NgsHandle source, int output, NgsHandle dest)
{
    NgsPatchSetupInfo setup;
    setup.source = source;
    setup.sourceOutputIndex = output;
    setup.sourceOutputSubIndex = -1;
    setup.dest = dest;
    setup.destInputIndex = 0;
    NgsHandle patch = 0;
    if (sceNgsPatchCreateRouting(&setup, &patch) < 0)
    {
        return 0;
    }
    const float identity[4] = {1.0f, 0.0f, 0.0f, 1.0f};
    sceNgsVoicePatchSetVolumesMatrix(patch, identity);
    return patch;
}

/* One update; the first stereo frame of the master buss's output. */
static void ngs_render(NgsHandle system, NgsHandle master, int *left, int *right)
{
    sceNgsSystemUpdate(system);
    memset(g_ngsOut, 0, sizeof(g_ngsOut));
    sceNgsVoiceGetStateData(master, 1, g_ngsOut, sizeof(g_ngsOut));
    *left = g_ngsOut[0];
    *right = g_ngsOut[1];
}

/*
 * A streamed voice: the player loops over a ring and a low-priority reader thread refills every block once it played, as
 * a game streams its commentary. Each block holds its own constant level, so the master's output says which block was
 * heard: a block the reader did not refill in time repeats an old one (the voice stuck on the same words).
 * With the pinned load, three higher-priority threads of core 0 are busy at once for longer than the ring lasts. On the
 * Vita they share that one core and the reader, free to run on any, goes on; an emulator that lets them take all three
 * cores starves it (FIFA 13: the sound and render threads of core 0 against the file thread).
 */
#define STREAM_BLOCKS 8
#define STREAM_ROUNDS 100
#define STREAM_PERIOD_US 10667
#define STREAM_VOICE_PRIORITY 70
#define STREAM_LOAD_PRIORITY 100
#define STREAM_READER_PRIORITY 170
#define STREAM_LOAD_THREADS 3
#define STREAM_LOAD_BURSTS 3
#define STREAM_LOAD_BUSY_US 200000
#define STREAM_LOAD_PERIOD_US 320000
#define STREAM_LEVELS 29 /* more than the ring's blocks, no divisor in common: a stale block never has the right level */

static int16_t g_streamRing[STREAM_BLOCKS * NGS_GRANULARITY * 2];
static NgsHandle g_streamSystem;
static NgsHandle g_streamMaster;
static SceUID g_streamRoom;
static SceUInt64 g_streamStart;
static volatile SceUInt64 g_streamPlayedAt[STREAM_ROUNDS];
static volatile int g_streamWrong;
static volatile int g_streamFirstWrong;
static volatile int g_streamLongestRefillUs;

static int stream_level(int round)
{
    return 1000 * (1 + round % STREAM_LEVELS);
}

static void stream_fill(int round)
{
    int16_t *block = g_streamRing + (round % STREAM_BLOCKS) * NGS_GRANULARITY * 2;
    for (int sample = 0; sample < NGS_GRANULARITY * 2; sample++)
    {
        block[sample] = (int16_t)stream_level(round);
    }
}

static int stream_voice_thread(SceSize argumentSize, void *argument)
{
    for (int round = 0; round < STREAM_ROUNDS; round++)
    {
        sceNgsSystemUpdate(g_streamSystem);
        memset(g_ngsOut, 0, sizeof(g_ngsOut));
        sceNgsVoiceGetStateData(g_streamMaster, 1, g_ngsOut, sizeof(g_ngsOut));
        if (g_ngsOut[NGS_GRANULARITY] != stream_level(round)) /* the middle of the block */
        {
            if (g_streamWrong == 0)
            {
                g_streamFirstWrong = round;
            }
            g_streamWrong++;
        }
        g_streamPlayedAt[round] = sceKernelGetProcessTimeWide();
        sceKernelSignalSema(g_streamRoom, 1);
        sceKernelDelayThread(STREAM_PERIOD_US);
    }
    return 0;
}

static int stream_reader_thread(SceSize argumentSize, void *argument)
{
    for (int round = STREAM_BLOCKS; round < STREAM_ROUNDS; round++)
    {
        sceKernelWaitSema(g_streamRoom, 1, NULL);
        stream_fill(round);
        int took = (int)(sceKernelGetProcessTimeWide() - g_streamPlayedAt[round - STREAM_BLOCKS]);
        if (took > g_streamLongestRefillUs)
        {
            g_streamLongestRefillUs = took;
        }
    }
    return 0;
}

static int stream_load_thread(SceSize argumentSize, void *argument)
{
    for (int burst = 0; burst < STREAM_LOAD_BURSTS; burst++)
    {
        SceUInt64 begin = g_streamStart + 50000 + (SceUInt64)burst * STREAM_LOAD_PERIOD_US;
        SceUInt64 now = sceKernelGetProcessTimeWide();
        if (now < begin)
        {
            sceKernelDelayThread((SceUInt)(begin - now));
        }
        while (sceKernelGetProcessTimeWide() < begin + STREAM_LOAD_BUSY_US)
        {
            for (volatile int spin = 0; spin < 2000; spin++)
            {
            }
        }
    }
    return 0;
}

static void check_stream(NgsHandle system, NgsHandle master, NgsHandle voice, const char *checkName, bool pinnedLoad)
{
    for (int round = 0; round < STREAM_BLOCKS; round++)
    {
        stream_fill(round);
    }
    NgsPlayerBlock block;
    memset(&block, 0, sizeof(block));
    block.descriptorId = 0x01015CE6u;
    block.descriptorSize = 84;
    block.buffer = g_streamRing;
    block.bytes = (int)sizeof(g_streamRing);
    block.loops = -1;
    block.next = -1;
    block.frequency = 48000.0f;
    block.scalar = 1.0f;
    block.channels = 2;
    int errors = 0;
    sceNgsVoiceKill(voice);
    sceNgsSystemUpdate(system);
    sceNgsVoiceSetParamsBlock(voice, &block, 8 + 84, &errors);
    sceNgsVoicePlay(voice);

    g_streamSystem = system;
    g_streamMaster = master;
    g_streamWrong = 0;
    g_streamFirstWrong = -1;
    g_streamLongestRefillUs = 0;
    g_streamRoom = sceKernelCreateSema("vstest_room", 0, 0, STREAM_ROUNDS, NULL);
    SceUID threads[2 + STREAM_LOAD_THREADS];
    int count = 0;
    threads[count++] = sceKernelCreateThread("vstest_reader", stream_reader_thread, STREAM_READER_PRIORITY, 16 * 1024, 0,
                                             SCE_KERNEL_CPU_MASK_USER_ALL, NULL);
    for (int load = 0; pinnedLoad && load < STREAM_LOAD_THREADS; load++)
    {
        threads[count++] = sceKernelCreateThread("vstest_core0", stream_load_thread, STREAM_LOAD_PRIORITY, 16 * 1024, 0,
                                                 SCE_KERNEL_CPU_MASK_USER_0, NULL);
    }
    threads[count++] = sceKernelCreateThread("vstest_voice", stream_voice_thread, STREAM_VOICE_PRIORITY, 16 * 1024, 0,
                                             SCE_KERNEL_CPU_MASK_USER_0, NULL);
    int started = 0;
    g_streamStart = sceKernelGetProcessTimeWide();
    for (int index = 0; index < count; index++)
    {
        started += threads[index] >= 0 && sceKernelStartThread(threads[index], 0, NULL) >= 0;
    }
    int ended = 0;
    for (int index = 0; index < count; index++)
    {
        SceUInt timeout = 20000000;
        ended += sceKernelWaitThreadEnd(threads[index], NULL, &timeout) >= 0;
        sceKernelDeleteThread(threads[index]);
    }
    sceKernelDeleteSema(g_streamRoom);
    result_check(AREA, checkName, started == count && ended == count && g_streamWrong == 0,
                 "%d of %d blocks wrong (first %d), refill up to %d us, ring %d us", g_streamWrong, STREAM_ROUNDS,
                 g_streamFirstWrong, g_streamLongestRefillUs, STREAM_BLOCKS * STREAM_PERIOD_US);
}

/*
 * A stream spliced in two steps: the low-priority reader, free to run on any core, says which clip comes next, wakes the
 * sound thread of core 0 and only then stores the clip's first block. Cores 0 and 1 are busy. On the Vita the sound
 * thread takes core 0 from the load and the reader stores its block meanwhile on the third core; an emulator that takes
 * the reader's core instead shows the sound thread a clip without its block (FIFA 13: the commentary repeated its ring
 * from then on). The sound thread keeps its core while it looks, so the reader gets none back from it.
 */
#define SPLICE_ROUNDS 40
#define SPLICE_LOOK_US 1500 /* under 2 ms, when an emulator that looks after starved threads would help the reader */
#define SPLICE_PERIOD_US 6000
#define SPLICE_STORE_LOOPS 2000

static SceUID g_spliceWake;
static volatile int g_spliceHeader;
static volatile int g_spliceBlock;
static volatile int g_spliceMissing;
static volatile int g_spliceFirstMissing;
static volatile int g_spliceSeen;
static volatile bool g_spliceEnd;

static int splice_sound_thread(SceSize argumentSize, void *argument)
{
    for (int round = 1; round <= SPLICE_ROUNDS; round++)
    {
        if (sceKernelWaitSema(g_spliceWake, 1, NULL) < 0)
        {
            return 0;
        }
        SceUInt64 until = sceKernelGetProcessTimeWide() + SPLICE_LOOK_US;
        while (sceKernelGetProcessTimeWide() < until)
        {
        }
        g_spliceSeen++;
        if (g_spliceBlock < round)
        {
            if (g_spliceMissing == 0)
            {
                g_spliceFirstMissing = round;
            }
            g_spliceMissing++;
        }
    }
    return 0;
}

static int splice_reader_thread(SceSize argumentSize, void *argument)
{
    for (int round = 1; round <= SPLICE_ROUNDS; round++)
    {
        g_spliceHeader = round;
        sceKernelSignalSema(g_spliceWake, 1);
        for (volatile int store = 0; store < SPLICE_STORE_LOOPS; store++)
        {
        }
        g_spliceBlock = round;
        sceKernelDelayThread(SPLICE_PERIOD_US);
    }
    g_spliceEnd = true;
    return 0;
}

/*
 * The same splice with nobody woken between its two steps: the sound thread and the loads of cores 0 and 1 sleep and wake
 * on their own clock, all at the same moment, around the time the reader stores the header and the block. On the Vita the
 * third core is the reader's; an emulator whose loads fill every core takes the reader's between the two.
 */
#define SPLICE_TIMED_ROUNDS 150
#define SPLICE_TIMED_STORE_LOOPS 4000
#define SPLICE_TIMED_WORK_US 3000

static SceUInt64 g_spliceStart;

static void splice_sleep_until(SceUInt64 when)
{
    SceUInt64 now = sceKernelGetProcessTimeWide();
    if (now < when)
    {
        sceKernelDelayThread((SceUInt)(when - now));
    }
}

static int splice_timed_sound_thread(SceSize argumentSize, void *argument)
{
    for (int round = 1; round <= SPLICE_TIMED_ROUNDS; round++)
    {
        splice_sleep_until(g_spliceStart + (SceUInt64)round * SPLICE_PERIOD_US);
        int header = g_spliceHeader;
        SceUInt64 until = sceKernelGetProcessTimeWide() + SPLICE_LOOK_US;
        while (sceKernelGetProcessTimeWide() < until)
        {
        }
        g_spliceSeen++;
        if (g_spliceBlock < header)
        {
            if (g_spliceMissing == 0)
            {
                g_spliceFirstMissing = round;
            }
            g_spliceMissing++;
        }
    }
    return 0;
}

static int splice_timed_load_thread(SceSize argumentSize, void *argument)
{
    for (int round = 1; round <= SPLICE_TIMED_ROUNDS; round++)
    {
        SceUInt64 begin = g_spliceStart + (SceUInt64)round * SPLICE_PERIOD_US;
        splice_sleep_until(begin);
        while (sceKernelGetProcessTimeWide() < begin + SPLICE_TIMED_WORK_US)
        {
            for (volatile int spin = 0; spin < 500; spin++)
            {
            }
        }
    }
    return 0;
}

static int splice_timed_reader_thread(SceSize argumentSize, void *argument)
{
    for (int round = 1; round <= SPLICE_TIMED_ROUNDS; round++)
    {
        /* from 150 us before the others wake to the moment they do */
        splice_sleep_until(g_spliceStart + (SceUInt64)round * SPLICE_PERIOD_US - 150 + (round % 16) * 10);
        g_spliceHeader = round;
        for (volatile int store = 0; store < SPLICE_TIMED_STORE_LOOPS; store++)
        {
        }
        g_spliceBlock = round;
    }
    return 0;
}

/* a second loader of the reader's priority, at work around each splice: on the Vita an equal never takes a core */
static int splice_timed_equal_thread(SceSize argumentSize, void *argument)
{
    for (int round = 1; round <= SPLICE_TIMED_ROUNDS; round++)
    {
        SceUInt64 begin = g_spliceStart + (SceUInt64)round * SPLICE_PERIOD_US - 300;
        splice_sleep_until(begin);
        while (sceKernelGetProcessTimeWide() < begin + 100)
        {
        }
        sceKernelDelayThread(50);
        while (sceKernelGetProcessTimeWide() < begin + 600)
        {
        }
    }
    return 0;
}

static int splice_load_thread(SceSize argumentSize, void *argument)
{
    SceUInt64 until = sceKernelGetProcessTimeWide() + 5000000; /* the reader ends it long before */
    while (!g_spliceEnd && sceKernelGetProcessTimeWide() < until)
    {
        for (volatile int spin = 0; spin < 500; spin++)
        {
        }
    }
    return 0;
}

static void check_splice_timed(const char *check, bool withEqual)
{
    g_spliceHeader = 0;
    g_spliceBlock = 0;
    g_spliceMissing = 0;
    g_spliceFirstMissing = 0;
    g_spliceSeen = 0;
    int count = withEqual ? 5 : 4;
    SceUID threads[5];
    threads[0] = sceKernelCreateThread("vstest_splice_sound", splice_timed_sound_thread, STREAM_VOICE_PRIORITY, 16 * 1024,
                                       0, SCE_KERNEL_CPU_MASK_USER_0, NULL);
    threads[1] = sceKernelCreateThread("vstest_splice_load0", splice_timed_load_thread, STREAM_LOAD_PRIORITY, 16 * 1024,
                                       0, SCE_KERNEL_CPU_MASK_USER_0, NULL);
    threads[2] = sceKernelCreateThread("vstest_splice_load1", splice_timed_load_thread, STREAM_LOAD_PRIORITY, 16 * 1024,
                                       0, SCE_KERNEL_CPU_MASK_USER_1, NULL);
    threads[3] = sceKernelCreateThread("vstest_splice_reader", splice_timed_reader_thread, STREAM_READER_PRIORITY,
                                       16 * 1024, 0, SCE_KERNEL_CPU_MASK_USER_ALL, NULL);
    if (withEqual)
    {
        threads[4] = sceKernelCreateThread("vstest_splice_equal", splice_timed_equal_thread, STREAM_READER_PRIORITY,
                                           16 * 1024, 0, SCE_KERNEL_CPU_MASK_USER_ALL, NULL);
    }
    int started = 0;
    int ended = 0;
    g_spliceStart = sceKernelGetProcessTimeWide() + 20000;
    for (int index = 0; index < count; index++)
    {
        started += threads[index] >= 0 && sceKernelStartThread(threads[index], 0, NULL) >= 0;
    }
    for (int index = 0; index < count; index++)
    {
        SceUInt timeout = 20000000;
        ended += sceKernelWaitThreadEnd(threads[index], NULL, &timeout) >= 0;
        sceKernelDeleteThread(threads[index]);
    }
    result_check(AREA, check,
                 started == count && ended == count && g_spliceSeen == SPLICE_TIMED_ROUNDS && g_spliceMissing == 0,
                 "%d of %d clips still without their block after %d us (first %d), %d seen", g_spliceMissing,
                 SPLICE_TIMED_ROUNDS, SPLICE_LOOK_US, g_spliceFirstMissing, g_spliceSeen);
}

static void check_splice(void)
{
    g_spliceHeader = 0;
    g_spliceBlock = 0;
    g_spliceMissing = 0;
    g_spliceFirstMissing = 0;
    g_spliceSeen = 0;
    g_spliceEnd = false;
    g_spliceWake = sceKernelCreateSema("vstest_splice", 0, 0, SPLICE_ROUNDS, NULL);
    SceUID threads[4];
    threads[0] = sceKernelCreateThread("vstest_splice_sound", splice_sound_thread, STREAM_VOICE_PRIORITY, 16 * 1024, 0,
                                       SCE_KERNEL_CPU_MASK_USER_0, NULL);
    threads[1] = sceKernelCreateThread("vstest_splice_load0", splice_load_thread, STREAM_LOAD_PRIORITY, 16 * 1024, 0,
                                       SCE_KERNEL_CPU_MASK_USER_0, NULL);
    threads[2] = sceKernelCreateThread("vstest_splice_load1", splice_load_thread, STREAM_LOAD_PRIORITY, 16 * 1024, 0,
                                       SCE_KERNEL_CPU_MASK_USER_1, NULL);
    threads[3] = sceKernelCreateThread("vstest_splice_reader", splice_reader_thread, STREAM_READER_PRIORITY, 16 * 1024,
                                       0, SCE_KERNEL_CPU_MASK_USER_ALL, NULL);
    int started = 0;
    int ended = 0;
    for (int index = 0; index < 4; index++)
    {
        started += threads[index] >= 0 && sceKernelStartThread(threads[index], 0, NULL) >= 0;
    }
    for (int index = 0; index < 4; index++)
    {
        SceUInt timeout = 20000000;
        ended += sceKernelWaitThreadEnd(threads[index], NULL, &timeout) >= 0;
        sceKernelDeleteThread(threads[index]);
    }
    sceKernelDeleteSema(g_spliceWake);
    result_check(AREA, "ngs_stream_splice_header_then_block",
                 started == 4 && ended == 4 && g_spliceSeen == SPLICE_ROUNDS && g_spliceMissing == 0,
                 "%d of %d clips seen without their block (first %d), %d seen", g_spliceMissing, SPLICE_ROUNDS,
                 g_spliceFirstMissing, g_spliceSeen);
}

/*
 * The draw thread's share: the sound and draw threads are pinned to core 0, one more thread to each of cores 1 and 2,
 * and all but the sound thread, which works half the time, always have work. On the Vita the draw thread is off its core
 * only while the sound works, whatever the other two do. An emulator that runs the pinned threads on any core can keep
 * it running meanwhile, but not give it less. A busy machine stops threads too, so more than that is a SKIP.
 */
#define DRAW_TOTAL_US 600000
#define DRAW_SOUND_BUSY_US 5000
#define DRAW_SOUND_PERIOD_US 10000
#define DRAW_GAP_US 300 /* a longer step of the clock: the thread was off its core */
#define DRAW_MARGIN_US (DRAW_TOTAL_US / 4)

static SceUInt64 g_drawStart;
static volatile int g_drawOffUs;
static volatile int g_drawLongestUs;
static volatile int g_drawStops;
static volatile int g_drawSoundUs;

static int draw_sound_thread(SceSize argumentSize, void *argument)
{
    SceUInt64 end = g_drawStart + DRAW_TOTAL_US;
    for (SceUInt64 begin = g_drawStart; begin < end; begin += DRAW_SOUND_PERIOD_US)
    {
        SceUInt64 now = sceKernelGetProcessTimeWide();
        if (now < begin)
        {
            sceKernelDelayThread((SceUInt)(begin - now));
        }
        SceUInt64 from = sceKernelGetProcessTimeWide();
        while (sceKernelGetProcessTimeWide() < from + DRAW_SOUND_BUSY_US)
        {
        }
        g_drawSoundUs += (int)(sceKernelGetProcessTimeWide() - from);
    }
    return 0;
}

static int draw_render_thread(SceSize argumentSize, void *argument)
{
    SceUInt64 last = sceKernelGetProcessTimeWide();
    while (last < g_drawStart + DRAW_TOTAL_US)
    {
        SceUInt64 now = sceKernelGetProcessTimeWide();
        int step = (int)(now - last);
        if (step > DRAW_GAP_US)
        {
            g_drawOffUs += step;
            g_drawStops++;
            if (step > g_drawLongestUs)
            {
                g_drawLongestUs = step;
            }
        }
        last = now;
    }
    return 0;
}

static int draw_load_thread(SceSize argumentSize, void *argument)
{
    while (sceKernelGetProcessTimeWide() < g_drawStart + DRAW_TOTAL_US)
    {
    }
    return 0;
}

static void check_draw_share(void)
{
    g_drawOffUs = 0;
    g_drawLongestUs = 0;
    g_drawStops = 0;
    g_drawSoundUs = 0;
    SceUID threads[4];
    threads[0] = sceKernelCreateThread("vstest_draw_sound", draw_sound_thread, STREAM_VOICE_PRIORITY, 16 * 1024, 0,
                                       SCE_KERNEL_CPU_MASK_USER_0, NULL);
    threads[1] = sceKernelCreateThread("vstest_draw_render", draw_render_thread, 94, 16 * 1024, 0,
                                       SCE_KERNEL_CPU_MASK_USER_0, NULL);
    threads[2] = sceKernelCreateThread("vstest_draw_main", draw_load_thread, 96, 16 * 1024, 0,
                                       SCE_KERNEL_CPU_MASK_USER_1, NULL);
    threads[3] = sceKernelCreateThread("vstest_draw_job", draw_load_thread, 98, 16 * 1024, 0,
                                       SCE_KERNEL_CPU_MASK_USER_2, NULL);
    int started = 0;
    int ended = 0;
    g_drawStart = sceKernelGetProcessTimeWide();
    for (int index = 0; index < 4; index++)
    {
        started += threads[index] >= 0 && sceKernelStartThread(threads[index], 0, NULL) >= 0;
    }
    for (int index = 0; index < 4; index++)
    {
        SceUInt timeout = 20000000;
        ended += sceKernelWaitThreadEnd(threads[index], NULL, &timeout) >= 0;
        sceKernelDeleteThread(threads[index]);
    }
    result_timing(AREA, "draw_share_beside_sound", started == 4 && ended == 4,
                  g_drawOffUs <= g_drawSoundUs + DRAW_MARGIN_US,
                  "off its core %d of %d us, %d stops (longest %d), sound %d us", g_drawOffUs, DRAW_TOTAL_US, g_drawStops,
                  g_drawLongestUs, g_drawSoundUs); /* a value holds 95 characters */
}

/* The rack memory contract of SceNgs 3.74: the required size is the firmware's area in the game's buffer (a stereo
 * simple voice with 2 patches per output: 0x700 bytes) and the init writes nothing past it (Geten no Hana budgets a
 * fixed pool with these sizes); a buffer below it is refused with 0x804A000D and left alone. */
static void check_rack_memory(NgsHandle system)
{
    NgsRackDescription description;
    memset(&description, 0, sizeof(description));
    description.definition = sceNgsVoiceDefGetSimpleVoice();
    description.voices = 1;
    description.channelsPerVoice = 2;
    description.maxPatchesPerInput = 0;
    description.patchesPerOutput = 2;
    unsigned int size = 0;
    int query = sceNgsRackGetRequiredMemorySize(system, &description, &size);
    unsigned char *memory = memalign(256, size + 64);
    if (memory == NULL)
    {
        result_check(AREA, "ngs_rack_firmware_size", false, "no memory");
        return;
    }
    memset(memory, 0xA5, size + 64);
    NgsBufferInfo buffer;
    buffer.data = memory;
    buffer.size = size - 0x100;
    NgsHandle rack = 0;
    int small = sceNgsRackInit(system, &buffer, &description, &rack);
    bool smallUntouched = memory[0] == 0xA5;
    buffer.size = size;
    int init = sceNgsRackInit(system, &buffer, &description, &rack);
    bool canary = true;
    for (unsigned int i = size; i < size + 64; i++)
    {
        if (memory[i] != 0xA5)
        {
            canary = false;
        }
    }
    result_check(AREA, "ngs_rack_firmware_size", query >= 0 && size == 0x700, "0x%08X, size 0x%X", (unsigned int)query, size);
    result_check(AREA, "ngs_rack_init_inside_buffer", init >= 0 && canary, "0x%08X, canary %s", (unsigned int)init,
                 canary ? "intact" : "overwritten");
    result_check(AREA, "ngs_rack_small_buffer_refused", (unsigned int)small == 0x804A000Du && smallUntouched, "0x%08X",
                 (unsigned int)small);
    if (init >= 0)
    {
        sceNgsRackRelease(rack, NULL);
    }
    free(memory);
}

void test_ngs_run(void)
{
    NgsSystemInitParams params;
    memset(&params, 0, sizeof(params));
    params.maxRacks = 4;
    params.maxVoices = 4;
    params.granularity = NGS_GRANULARITY;
    params.sampleRate = 48000;
    unsigned int systemSize = 0;
    sceNgsSystemGetRequiredMemorySize(&params, &systemSize);
    void *systemMemory = memalign(256, systemSize);
    NgsHandle system = 0;
    int init = systemMemory != NULL ? sceNgsSystemInit(systemMemory, systemSize, &params, &system) : -1;
    NgsHandle master = init >= 0 ? ngs_rack(system, sceNgsVoiceDefGetMasterBuss(), 2) : 0;
    NgsHandle mixer = init >= 0 ? ngs_rack(system, sceNgsVoiceDefGetMixerBuss(), 2) : 0;
    NgsHandle voice = init >= 0 ? ngs_rack(system, sceNgsVoiceDefGetSimpleVoice(), 2) : 0;
    result_check(AREA, "ngs_setup", init >= 0 && master != 0 && mixer != 0 && voice != 0, "0x%08X", (unsigned int)init);
    if (init < 0 || master == 0 || mixer == 0 || voice == 0)
    {
        free(systemMemory);
        return;
    }

    check_rack_memory(system);
    for (int frame = 0; frame < NGS_FRAMES; frame++)
    {
        g_ngsPcm[frame * 2] = 0x4000;
        g_ngsPcm[frame * 2 + 1] = -0x2000;
    }
    NgsPlayerBlock block;
    memset(&block, 0, sizeof(block));
    block.moduleId = 0;
    block.descriptorId = 0x01015CE6u;
    block.descriptorSize = 84;
    block.buffer = g_ngsPcm;
    block.bytes = (int)sizeof(g_ngsPcm);
    block.loops = -1;
    block.next = -1;
    block.frequency = 48000.0f;
    block.scalar = 1.0f;
    block.channels = 2;
    int errors = 0;
    int setParams = sceNgsVoiceSetParamsBlock(voice, &block, 8 + 84, &errors);
    result_check(AREA, "ngs_player_params", setParams >= 0 && errors == 0, "0x%08X, %d errors", (unsigned int)setParams,
                 errors);

    /* the fix: the voice routed from output 1 straight to the master */
    NgsHandle fromOutput1 = ngs_route(voice, 1, master);
    sceNgsVoicePlay(master);
    sceNgsVoicePlay(voice);
    int left = 0;
    int right = 0;
    ngs_render(system, master, &left, &right);
    result_check(AREA, "ngs_output1_reaches_master", fromOutput1 != 0 && left == 16384 && right == -8192, "%d %d", left,
                 right);

    /* neighbour: the same voice from output 0 (the path every game used) */
    sceNgsPatchRemoveRouting(fromOutput1);
    NgsHandle fromOutput0 = ngs_route(voice, 0, master);
    ngs_render(system, master, &left, &right);
    result_check(AREA, "ngs_output0_reaches_master", fromOutput0 != 0 && left == 16384 && right == -8192, "%d %d", left,
                 right);

    /* a streamed voice: first with the cores free, then with core 0's threads busy */
    check_stream(system, master, voice, "ngs_stream_refilled", false);
    check_stream(system, master, voice, "ngs_stream_refilled_core0_busy", true);
    check_splice();
    check_splice_timed("ngs_stream_splice_nobody_woken", false);
    check_splice_timed("ngs_stream_splice_two_loaders", true);
    check_draw_share();

    test_ngs_deadline_run(system, master, voice);

    /* neighbour: through a mixer buss, which has one output: its routing on output 1 carries nothing */
    sceNgsPatchRemoveRouting(fromOutput0);
    NgsHandle toMixer = ngs_route(voice, 0, mixer);
    NgsHandle mixerOutput1 = ngs_route(mixer, 1, master);
    sceNgsVoicePlay(mixer);
    ngs_render(system, master, &left, &right);
    result_check(AREA, "ngs_buss_output1_silent", toMixer != 0 && mixerOutput1 != 0 && left == 0 && right == 0, "%d %d",
                 left, right);

    sceNgsVoiceKill(voice);
    sceNgsSystemRelease(system);
    free(systemMemory);
}
