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
