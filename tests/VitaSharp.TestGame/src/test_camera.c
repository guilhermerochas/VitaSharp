/*
 * Camera: the rear camera read the way an AR game reads it (Table Top Tanks: back camera, 640x480, ABGR = format 5,
 * 60 fps, the buffer given at open, sceCameraRead waiting for the next frame from its own thread). Checks: open, start,
 * three reads that each deliver a new frame (status 0, the frame number going up), the frame in ABGR (bytes R, G, B, A
 * with the alpha byte 255: the buffer was cleared to 0 before), stop and close. The front camera follows the same
 * contract (the neighbour that must not change).
 *
 * No check depends on the host clock: "a new frame" is the status and the frame number the firmware returns.
 */
#include <stdio.h>
#include <string.h>

#include <psp2/camera.h>
#include <psp2/kernel/sysmem.h>

#include "app.h"

#define AREA "camera"
#define CAMERA_WIDTH 640
#define CAMERA_HEIGHT 480
#define CAMERA_BYTES (CAMERA_WIDTH * CAMERA_HEIGHT * 4)
#define CAMERA_READS 3

/* Reads one camera device as the game does and records the checks with the prefix (back / front). */
static void read_device(int device, const char *prefix, unsigned char *buffer)
{
    char check[48];
    memset(buffer, 0, CAMERA_BYTES);

    SceCameraInfo info;
    memset(&info, 0, sizeof(info));
    info.size = sizeof(info);
    info.priority = SCE_CAMERA_PRIORITY_SHARE;
    info.format = SCE_CAMERA_FORMAT_ABGR;
    info.resolution = SCE_CAMERA_RESOLUTION_640_480;
    info.framerate = SCE_CAMERA_FRAMERATE_60_FPS;
    info.sizeIBase = CAMERA_BYTES;
    info.pIBase = buffer;
    info.buffer = 0; /* the buffer given at open */

    int openResult = sceCameraOpen(device, &info);
    snprintf(check, sizeof(check), "%s_open", prefix);
    result_check(AREA, check, openResult == 0, "0x%08X", (unsigned int)openResult);
    if (openResult != 0)
    {
        return;
    }

    int startResult = sceCameraStart(device);
    snprintf(check, sizeof(check), "%s_start", prefix);
    result_check(AREA, check, startResult == 0, "0x%08X", (unsigned int)startResult);

    uint64_t frames[CAMERA_READS];
    int newFrames = 0;
    int readErrors = 0;
    for (int i = 0; i < CAMERA_READS; i++)
    {
        SceCameraRead read;
        memset(&read, 0, sizeof(read));
        read.size = sizeof(read);
        read.mode = 0; /* wait for the next frame */
        int readResult = sceCameraRead(device, &read);
        if (readResult != 0)
        {
            readErrors++;
        }
        if (read.status == 0)
        {
            newFrames++;
        }
        frames[i] = read.frame;
    }

    bool advancing = readErrors == 0 && newFrames == CAMERA_READS && frames[1] > frames[0] && frames[2] > frames[1];
    snprintf(check, sizeof(check), "%s_frames_advance", prefix);
    result_check(AREA, check, advancing, "%d errors, %d new, frames %llu %llu %llu", readErrors, newFrames,
        (unsigned long long)frames[0], (unsigned long long)frames[1], (unsigned long long)frames[2]);

    /* ABGR: the fourth byte of every pixel is the alpha, 255 on the camera; sample a grid over the whole picture */
    int samples = 0;
    int opaque = 0;
    for (int y = 4; y < CAMERA_HEIGHT; y += 40)
    {
        for (int x = 4; x < CAMERA_WIDTH; x += 40)
        {
            samples++;
            if (buffer[(y * CAMERA_WIDTH + x) * 4 + 3] == 0xFF)
            {
                opaque++;
            }
        }
    }
    snprintf(check, sizeof(check), "%s_abgr_alpha", prefix);
    result_check(AREA, check, opaque == samples, "%d of %d", opaque, samples);

    int stopResult = sceCameraStop(device);
    int closeResult = sceCameraClose(device);
    snprintf(check, sizeof(check), "%s_stop_close", prefix);
    result_check(AREA, check, stopResult == 0 && closeResult == 0, "0x%08X 0x%08X", (unsigned int)stopResult,
        (unsigned int)closeResult);
}

void test_camera_run(void)
{
    results_clear_area(AREA);
    SceUID block = sceKernelAllocMemBlock("vstest_camera", SCE_KERNEL_MEMBLOCK_TYPE_USER_RW, CAMERA_BYTES, NULL);
    void *buffer = NULL;
    if (block < 0 || sceKernelGetMemBlockBase(block, &buffer) < 0)
    {
        result_add(AREA, "buffer", RESULT_FAIL, "0x%08X", (unsigned int)block);
        return;
    }

    read_device(SCE_CAMERA_DEVICE_BACK, "back", (unsigned char *)buffer);
    read_device(SCE_CAMERA_DEVICE_FRONT, "front", (unsigned char *)buffer);
    sceKernelFreeMemBlock(block);
}
