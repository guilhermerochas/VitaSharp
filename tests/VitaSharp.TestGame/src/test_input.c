/*
 * Input: buttons, both analog sticks, front and rear touch, motion sensors.
 * test_input_run collects everything it sees during a time window (it ends early once every item was seen, or on
 * START+SELECT held together); test_input_live_screen shows the live values until Circle+START.
 */
#include <math.h>
#include <stdio.h>
#include <string.h>

#include <psp2/ctrl.h>
#include <psp2/display.h>
#include <psp2/motion.h>
#include <psp2/sysmodule.h>
#include <psp2/touch.h>

#include "app.h"
#include "gfx.h"

#define AREA "input"
/* An automatic run that gets no frames at all for this long is a frozen run: a timeout, not an input failure. */
#define INPUT_SAFETY_SECONDS 300

/*
 * libsystemgesture's primitive recognizer (VitaSDK has the stubs, not the header): the game hands it its own
 * SceTouchData every frame and reads 96-byte primitive events back (state at +0, primitiveID at +4).
 */
#define GESTURE_EVENT_SIZE 96
#define GESTURE_BEGIN 1
#define GESTURE_ACTIVE 2
#define GESTURE_END 3
#define GESTURE_LOCKED 4
int sceSystemGestureInitializePrimitiveTouchRecognizer(void *parameter);
int sceSystemGestureFinalizePrimitiveTouchRecognizer(void);
int sceSystemGestureUpdatePrimitiveTouchRecognizer(const SceTouchData *front, const SceTouchData *back);
int sceSystemGestureGetPrimitiveTouchEvents(void *events, unsigned int capacity, unsigned int *count);
int sceSystemGestureCreateTouchRecognizer(void *recognizer, unsigned int type, unsigned int port, const int16_t *rect,
                                          const void *parameter);
int sceSystemGestureUpdateTouchRecognizerRectangle(void *recognizer, const int16_t *rect);
#define GESTURE_RECOGNIZER_WORDS 307
#define GESTURE_TYPE_DRAG 2
#define GESTURE_ERROR_INVALID_ARG ((int)0x80890001)
#define STICK_LOW 40
#define STICK_HIGH 215

typedef struct ButtonItem
{
    const char *check;
    const char *label;
    uint32_t mask;
} ButtonItem;

static const ButtonItem BUTTONS[] = {
    {"button_cross", "CROSS", SCE_CTRL_CROSS},
    {"button_circle", "CIRCLE", SCE_CTRL_CIRCLE},
    {"button_square", "SQUARE", SCE_CTRL_SQUARE},
    {"button_triangle", "TRIANGLE", SCE_CTRL_TRIANGLE},
    {"button_up", "UP", SCE_CTRL_UP},
    {"button_down", "DOWN", SCE_CTRL_DOWN},
    {"button_left", "LEFT", SCE_CTRL_LEFT},
    {"button_right", "RIGHT", SCE_CTRL_RIGHT},
    {"button_l", "L", SCE_CTRL_LTRIGGER},
    {"button_r", "R", SCE_CTRL_RTRIGGER},
    {"button_start", "START", SCE_CTRL_START},
    {"button_select", "SELECT", SCE_CTRL_SELECT},
};

typedef struct InputSeen
{
    bool buttons[ARRAY_COUNT(BUTTONS)];
    bool leftStick;
    bool rightStick;
    bool frontTouch;
    bool backTouch;
    bool tilt;
    int frontX;
    int frontY;
    int backX;
    int backY;
    float restAcceleration;
    float maxTiltChange;
    float maxGyro;
} InputSeen;

static float vector_length(SceFVector3 vector)
{
    return sqrtf(vector.x * vector.x + vector.y * vector.y + vector.z * vector.z);
}

static bool stick_moved(int x, int y)
{
    return x < STICK_LOW || x > STICK_HIGH || y < STICK_LOW || y > STICK_HIGH;
}

/* Items seen so far (every button, both sticks, both touch panels and the tilt); only reported in the log line that
 * closes the window. */
static int seen_count(const InputSeen *seen)
{
    int count = 0;
    for (size_t index = 0; index < ARRAY_COUNT(BUTTONS); index++)
    {
        count += seen->buttons[index] ? 1 : 0;
    }
    count += seen->leftStick ? 1 : 0;
    count += seen->rightStick ? 1 : 0;
    count += seen->frontTouch ? 1 : 0;
    count += seen->backTouch ? 1 : 0;
    count += seen->tilt ? 1 : 0;
    return count;
}

static bool everything_seen(const InputSeen *seen)
{
    for (size_t index = 0; index < ARRAY_COUNT(BUTTONS); index++)
    {
        if (!seen->buttons[index])
        {
            return false;
        }
    }
    return seen->leftStick && seen->rightStick && seen->frontTouch && seen->backTouch && seen->tilt;
}

static void draw_checklist(const InputSeen *seen, int secondsLeft, const SceCtrlData *pad)
{
    gfx_frame_begin(COLOR_BACKGROUND);
    gfx_draw_text(24, 12, 3, COLOR_TEXT, "Input checks");
    gfx_printf(24, 46, 2, COLOR_DIM, "Press every button, move both sticks, touch front");
    gfx_printf(24, 66, 2, COLOR_DIM, "and back, tilt. %d s left; START+SELECT: stop now", secondsLeft);
    for (size_t index = 0; index < ARRAY_COUNT(BUTTONS); index++)
    {
        float x = 24.0f + (float)(index % 4) * 220.0f;
        float y = 100.0f + (float)(index / 4) * 26.0f;
        gfx_draw_text(x, y, 2, seen->buttons[index] ? COLOR_OK : COLOR_DIM, BUTTONS[index].label);
    }
    gfx_draw_text(24, 190, 2, seen->leftStick ? COLOR_OK : COLOR_DIM, "LEFT STICK");
    gfx_draw_text(244, 190, 2, seen->rightStick ? COLOR_OK : COLOR_DIM, "RIGHT STICK");
    gfx_draw_text(24, 216, 2, seen->frontTouch ? COLOR_OK : COLOR_DIM, "FRONT TOUCH");
    gfx_draw_text(244, 216, 2, seen->backTouch ? COLOR_OK : COLOR_DIM, "BACK TOUCH");
    gfx_draw_text(464, 216, 2, seen->tilt ? COLOR_OK : COLOR_DIM, "TILT");
    gfx_printf(24, 260, 2, COLOR_TEXT, "buttons %08X  L %3d,%3d  R %3d,%3d", (unsigned int)pad->buttons, pad->lx,
               pad->ly, pad->rx, pad->ry);
    gfx_frame_end();
}

/*
 * One update of the primitive recognizer with a front sample of one contact (none when id is 0), then the state of
 * the only primitive event, which must be primitive expected (0 when there is none, -1 when there are more, another
 * primitive, or the calls fail).
 */
static int gesture_step(SceTouchData *touch, uint64_t *timestamp, uint8_t id, uint16_t info, uint16_t expected)
{
    static uint8_t events[GESTURE_EVENT_SIZE * 4];
    memset(touch, 0, sizeof(*touch));
    *timestamp += 16000;
    touch->timeStamp = *timestamp;
    if (id != 0)
    {
        touch->reportNum = 1;
        touch->report[0].id = id;
        touch->report[0].force = 128;
        touch->report[0].x = 900;
        touch->report[0].y = 500;
        touch->report[0].info = info;
    }
    unsigned int count = 0;
    if (sceSystemGestureUpdatePrimitiveTouchRecognizer(touch, NULL) < 0 ||
        sceSystemGestureGetPrimitiveTouchEvents(events, 4, &count) < 0 || count > 1)
    {
        return -1;
    }
    if (count == 0)
    {
        return 0;
    }
    uint16_t primitiveId = (uint16_t)(events[4] | (events[5] << 8));
    return primitiveId == expected ? (int)events[0] : -1;
}

/*
 * The NULL arguments of libsystemgesture (FW 3.74): GetPrimitiveTouchEvents with a NULL buffer or a capacity of 0, and
 * UpdateTouchRecognizerRectangle with a NULL rectangle, answer 0x80890001 and write nothing. The neighbours that must
 * not change: a valid buffer answers 0 with the live primitive, and a valid rectangle answers 0.
 */
static void check_gesture_null_args(void)
{
    static uint8_t events[GESTURE_EVENT_SIZE * 4];
    static uint64_t recognizer[GESTURE_RECOGNIZER_WORDS];
    static const int16_t area[4] = {0, 0, 960, 544};
    unsigned int nullCount = 0xFFFF;
    unsigned int zeroCount = 0xFFFF;
    unsigned int validCount = 0xFFFF;
    int nullBuffer = sceSystemGestureGetPrimitiveTouchEvents(NULL, 4, &nullCount);
    int zeroCapacity = sceSystemGestureGetPrimitiveTouchEvents(events, 0, &zeroCount);
    int valid = sceSystemGestureGetPrimitiveTouchEvents(events, 4, &validCount);
    result_check(AREA, "gesture_null_events_buffer",
                 nullBuffer == GESTURE_ERROR_INVALID_ARG && nullCount == 0xFFFF &&
                     zeroCapacity == GESTURE_ERROR_INVALID_ARG && zeroCount == 0xFFFF,
                 "NULL 0x%08X count %u, capacity 0 0x%08X count %u", (unsigned int)nullBuffer, nullCount,
                 (unsigned int)zeroCapacity, zeroCount);
    result_check(AREA, "gesture_valid_events_buffer", valid == 0 && validCount == 1, "0x%08X count %u",
                 (unsigned int)valid, validCount);

    int created = sceSystemGestureCreateTouchRecognizer(recognizer, GESTURE_TYPE_DRAG, 0, area, NULL);
    int nullRect = sceSystemGestureUpdateTouchRecognizerRectangle(recognizer, NULL);
    int validRect = sceSystemGestureUpdateTouchRecognizerRectangle(recognizer, area);
    result_check(AREA, "gesture_null_rectangle",
                 created == 0 && nullRect == GESTURE_ERROR_INVALID_ARG && validRect == 0,
                 "create 0x%08X NULL 0x%08X valid 0x%08X", (unsigned int)created, (unsigned int)nullRect,
                 (unsigned int)validRect);
}

/*
 * The panel delay lock of libsystemgesture (FW 3.74): a panel whose sample comes more than 200 ms (SceTouchData
 * timeStamp) after the sample of the previous update locks every contact of it; the live primitive leaves once in
 * state 4, when the game presented two or more frames in between (it stopped calling the update while its frames went
 * on). The neighbours that must not change: 150 ms between the samples is a plain ACTIVE, and a game the host runs
 * slowly that updates every frame (one frame, 300 ms between the samples) never locks. The timestamps are the test's
 * own, never the host's clock, and every presented frame has been flipped before the next update, so a busy host
 * changes nothing.
 */
static void gesture_present(int count)
{
    for (int i = 0; i < count; i++)
    {
        gfx_frame_begin(COLOR_BACKGROUND);
        gfx_frame_end();
    }
    sceGxmDisplayQueueFinish();
}

static void check_gesture_panel_delay(SceTouchData *touch, uint64_t *timestamp)
{
    int late[4];
    gesture_present(0);
    late[0] = gesture_step(touch, timestamp, 23, 0, 23);
    gesture_present(3);
    *timestamp += 234000; /* the next sample 250 ms after this one */
    late[1] = gesture_step(touch, timestamp, 23, 0, 23);
    late[2] = gesture_step(touch, timestamp, 23, 0, 23);
    late[3] = gesture_step(touch, timestamp, 0, 0, 23);
    result_check(AREA, "gesture_panel_delay_lock",
                 late[0] == GESTURE_BEGIN && late[1] == GESTURE_LOCKED && late[2] == 0 && late[3] == 0,
                 "states %d %d %d %d", late[0], late[1], late[2], late[3]);

    int prompt[3];
    prompt[0] = gesture_step(touch, timestamp, 24, 0, 24);
    gesture_present(3);
    *timestamp += 134000; /* the next sample 150 ms after this one */
    prompt[1] = gesture_step(touch, timestamp, 24, 0, 24);
    prompt[2] = gesture_step(touch, timestamp, 0, 0, 24);
    result_check(AREA, "gesture_panel_150ms_unchanged",
                 prompt[0] == GESTURE_BEGIN && prompt[1] == GESTURE_ACTIVE && prompt[2] == GESTURE_END,
                 "states %d %d %d", prompt[0], prompt[1], prompt[2]);

    int slow[5];
    slow[0] = gesture_step(touch, timestamp, 25, 0, 25);
    for (int i = 1; i < 4; i++)
    {
        gesture_present(1);
        *timestamp += 284000; /* one frame, 300 ms after the previous sample */
        slow[i] = gesture_step(touch, timestamp, 25, 0, 25);
    }
    slow[4] = gesture_step(touch, timestamp, 0, 0, 25);
    result_check(AREA, "gesture_panel_slow_frames_unchanged",
                 slow[0] == GESTURE_BEGIN && slow[1] == GESTURE_ACTIVE && slow[2] == GESTURE_ACTIVE &&
                     slow[3] == GESTURE_ACTIVE && slow[4] == GESTURE_END,
                 "states %d %d %d %d %d", slow[0], slow[1], slow[2], slow[3], slow[4]);
}

/*
 * The contact lock of libsystemgesture (FW 3.74): a report with info 1 locks its contact. The live primitive leaves
 * once in state 4, the id begins nothing while it stays down, and after one update without it a press begins again.
 * The neighbour that must not change: a plain contact (info 0) goes BEGIN, ACTIVE, END.
 */
static void check_gesture_contact_lock(void)
{
    int loaded = sceSysmoduleLoadModule(SCE_SYSMODULE_SYSTEM_GESTURE);
    int initialized = sceSystemGestureInitializePrimitiveTouchRecognizer(NULL);
    SceTouchData touch;
    uint64_t timestamp = 1000000;
    int plain[3];
    plain[0] = gesture_step(&touch, &timestamp, 21, 0, 21);
    plain[1] = gesture_step(&touch, &timestamp, 21, 0, 21);
    plain[2] = gesture_step(&touch, &timestamp, 0, 0, 21);
    gesture_step(&touch, &timestamp, 0, 0, 21);
    result_check(AREA, "gesture_plain_contact_unchanged",
                 loaded >= 0 && initialized >= 0 && plain[0] == GESTURE_BEGIN && plain[1] == GESTURE_ACTIVE &&
                     plain[2] == GESTURE_END,
                 "load 0x%08X init 0x%08X states %d %d %d", (unsigned int)loaded, (unsigned int)initialized, plain[0],
                 plain[1], plain[2]);

    int locked[5];
    locked[0] = gesture_step(&touch, &timestamp, 22, 0, 22);
    locked[1] = gesture_step(&touch, &timestamp, 22, 1, 22);
    locked[2] = gesture_step(&touch, &timestamp, 22, 0, 22);
    locked[3] = gesture_step(&touch, &timestamp, 0, 0, 22);
    locked[4] = gesture_step(&touch, &timestamp, 22, 0, 22);
    result_check(AREA, "gesture_contact_lock",
                 locked[0] == GESTURE_BEGIN && locked[1] == GESTURE_LOCKED && locked[2] == 0 && locked[3] == 0 &&
                     locked[4] == GESTURE_BEGIN,
                 "states %d %d %d %d %d", locked[0], locked[1], locked[2], locked[3], locked[4]);
    gesture_step(&touch, &timestamp, 0, 0, 22);
    check_gesture_panel_delay(&touch, &timestamp);
    check_gesture_null_args();
    sceSystemGestureFinalizePrimitiveTouchRecognizer();
    if (loaded >= 0)
    {
        sceSysmoduleUnloadModule(SCE_SYSMODULE_SYSTEM_GESTURE);
    }
}

/* SceCtrl 3.74's read (SceCtrlForDriver 0x9B96A1AA): sceCtrlReadBufferPositive hands over only the samples taken
 * since the previous read (one per vblank, at most n), oldest first, each with its own timestamp; a read of 8 two
 * vblanks after the last one gets 2, not 8 copies of now. The neighbours that must not change: a read of 1 and a peek
 * of 1 get one sample. */
static void check_ctrl_read_ring(void)
{
    SceCtrlData samples[8];
    memset(samples, 0, sizeof(samples));
    int first = sceCtrlReadBufferPositive(0, samples, 8);
    sceDisplayWaitVblankStart();
    sceDisplayWaitVblankStart();
    memset(samples, 0, sizeof(samples));
    int second = sceCtrlReadBufferPositive(0, samples, 8);
    bool ascending = true;
    for (int i = 1; i < second && i < 8; i++)
    {
        if (samples[i].timeStamp <= samples[i - 1].timeStamp)
        {
            ascending = false;
        }
    }

    result_check(AREA, "ctrl_read8_two_vblanks_later", first >= 1 && second >= 2 && second <= 3 && ascending,
        "first %d second %d oldest first %d", first, second, ascending ? 1 : 0);
    int readOne = sceCtrlReadBufferPositive(0, samples, 1);
    int peekOne = sceCtrlPeekBufferPositive(0, samples, 1);
    result_check(AREA, "ctrl_read1_peek1_one_sample", readOne == 1 && peekOne == 1, "read %d peek %d", readOne, peekOne);
}

void test_input_run(int timeoutSeconds)
{
    test_input_run_frames(timeoutSeconds, 0);
}

/* The window closes when every item was seen, or when timeoutSeconds have passed AND minFrames frames were presented
 * (a person at 60 fps has 20 s = 1200 frames, so the time rules; an automatic run feeds its steps by frame number
 * (--input ...@fN), so a host too busy to present them in time must get the frames, not lose them to the clock). A
 * frozen run is cut by INPUT_SAFETY_SECONDS and reported as a timeout, never as buttons nobody pressed. */
void test_input_run_frames(int timeoutSeconds, int minFrames)
{
    results_clear_area(AREA);
    check_gesture_contact_lock();
    test_input_gesture_run();
    InputSeen seen;
    memset(&seen, 0, sizeof(seen));

    SceCtrlData pad;
    memset(&pad, 0, sizeof(pad));
    int peekResult = sceCtrlPeekBufferPositive(0, &pad, 1);
    result_check(AREA, "ctrl_peek", peekResult >= 0, "0x%08X", (unsigned int)peekResult);
    check_ctrl_read_ring();
    bool centered = !stick_moved(pad.lx, pad.ly) && !stick_moved(pad.rx, pad.ry);
    result_check(AREA, "sticks_centered_at_rest", centered, "L %d,%d R %d,%d", pad.lx, pad.ly, pad.rx, pad.ry);
    int samplingMode = -1;
    sceCtrlGetSamplingMode((SceCtrlPadInputMode *)&samplingMode);
    result_check(AREA, "ctrl_sampling_mode", samplingMode == SCE_CTRL_MODE_ANALOG_WIDE, "%d", samplingMode);

    SceTouchPanelInfo panelInfo;
    memset(&panelInfo, 0, sizeof(panelInfo));
    int panelResult = sceTouchGetPanelInfo(SCE_TOUCH_PORT_FRONT, &panelInfo);
    result_check(AREA, "touch_front_panel_info", panelResult >= 0 && panelInfo.maxAaX > 1000,
                 "0x%08X area %d..%d x %d..%d", (unsigned int)panelResult, panelInfo.minAaX, panelInfo.maxAaX,
                 panelInfo.minAaY, panelInfo.maxAaY);
    memset(&panelInfo, 0, sizeof(panelInfo));
    panelResult = sceTouchGetPanelInfo(SCE_TOUCH_PORT_BACK, &panelInfo);
    result_check(AREA, "touch_back_panel_info", panelResult >= 0 && panelInfo.maxAaX > 1000,
                 "0x%08X area %d..%d x %d..%d", (unsigned int)panelResult, panelInfo.minAaX, panelInfo.maxAaX,
                 panelInfo.minAaY, panelInfo.maxAaY);

    /* the sensors work between a start and a stop only: a read without a start is refused, and a new start gives
       samples again (the checks after this one read them) */
    SceMotionState motion;
    memset(&motion, 0, sizeof(motion));
    int stopResult = sceMotionStopSampling();
    int stoppedResult = sceMotionGetState(&motion);
    int startResult = sceMotionStartSampling();
    result_check(AREA, "motion_read_needs_start",
                 stopResult == 0 && (unsigned int)stoppedResult == 0x80360206u && startResult == 0,
                 "stop 0x%08X, read 0x%08X (expected 0x80360206), start 0x%08X", (unsigned int)stopResult,
                 (unsigned int)stoppedResult, (unsigned int)startResult);
    for (int frame = 0; frame < 3; frame++)
    {
        sceDisplayWaitVblankStart();
    }

    memset(&motion, 0, sizeof(motion));
    int motionResult = sceMotionGetState(&motion);
    seen.restAcceleration = vector_length(motion.acceleration);
    /* a sample a vblank later is a newer one (the sensor's microsecond timestamp moves on) */
    sceDisplayWaitVblankStart();
    SceMotionState later;
    memset(&later, 0, sizeof(later));
    int laterResult = sceMotionGetState(&later);
    result_check(AREA, "motion_get_state",
                 motionResult >= 0 && laterResult >= 0 && motion.hostTimestamp > 0 &&
                     later.hostTimestamp > motion.hostTimestamp,
                 "0x%08X, timestamps %llu then %llu us", (unsigned int)motionResult,
                 (unsigned long long)motion.hostTimestamp, (unsigned long long)later.hostTimestamp);
    result_check(AREA, "motion_gravity_1g", seen.restAcceleration > 0.8f && seen.restAcceleration < 1.2f,
                 "|a| %.3f g (%.2f %.2f %.2f)", (double)seen.restAcceleration, (double)motion.acceleration.x,
                 (double)motion.acceleration.y, (double)motion.acceleration.z);
    SceFVector3 restVector = motion.acceleration;

    /* the raw records an AR tracker reads (32 per frame, like Table Football and Table Top Tanks): with nobody moving
       the console, every record is about 1 g, the gyro is still and no record jumps from the one before it (a
       virtual Vita that moves in steps would read jolts of 1-2 g here) */
    for (int frame = 0; frame < 3; frame++)
    {
        sceDisplayWaitVblankStart();
    }

    static SceMotionSensorState records[32];
    memset(records, 0, sizeof(records));
    int recordsResult = sceMotionGetSensorState(records, 32);
    float largestJump = 0.0f;
    float largestGyro = 0.0f;
    float smallestG = 10.0f;
    float largestG = 0.0f;
    bool ordered = true;
    for (int i = 0; i < 32; i++)
    {
        float g = vector_length(records[i].accelerometer);
        smallestG = g < smallestG ? g : smallestG;
        largestG = g > largestG ? g : largestG;
        float spin = vector_length(records[i].gyro);
        largestGyro = spin > largestGyro ? spin : largestGyro;
        if (i > 0)
        {
            SceFVector3 change = {records[i].accelerometer.x - records[i - 1].accelerometer.x,
                                  records[i].accelerometer.y - records[i - 1].accelerometer.y,
                                  records[i].accelerometer.z - records[i - 1].accelerometer.z};
            float jump = vector_length(change);
            largestJump = jump > largestJump ? jump : largestJump;
            if (records[i].timestamp <= records[i - 1].timestamp)
            {
                ordered = false;
            }
        }
    }

    result_check(AREA, "motion_records_steady",
                 recordsResult >= 0 && ordered && smallestG > 0.8f && largestG < 1.2f && largestJump < 0.25f &&
                     largestGyro < 0.05f,
                 "0x%08X, |a| %.3f..%.3f g, largest jump %.3f g, gyro up to %.3f rad/s, timestamps %s",
                 (unsigned int)recordsResult, (double)smallestG, (double)largestG, (double)largestJump,
                 (double)largestGyro, ordered ? "increasing" : "out of order");

    uint64_t start = time_now_us();
    uint64_t deadline = start + (uint64_t)timeoutSeconds * 1000000ull;
    uint64_t safetyDeadline = start + INPUT_SAFETY_SECONDS * 1000000ull;
    uint64_t openFrame = gfx_frame_count();
    uint64_t lastNewFrame = openFrame;
    int lastSeenCount = 0;
    bool stopped = false;
    bool timedOut = false;
    log_line("VSTEST input window opens at frame %llu for %d s", (unsigned long long)gfx_frame_count(),
             timeoutSeconds);
    while (!everything_seen(&seen))
    {
        uint64_t now = time_now_us();
        if (now >= deadline && (int)(gfx_frame_count() - openFrame) >= minFrames)
        {
            break;
        }
        if (now >= safetyDeadline)
        {
            timedOut = true;
            break;
        }
        memset(&pad, 0, sizeof(pad));
        sceCtrlPeekBufferPositive(0, &pad, 1);
        if ((pad.buttons & SCE_CTRL_START) && (pad.buttons & SCE_CTRL_SELECT))
        {
            stopped = true;
            break;
        }
        for (size_t index = 0; index < ARRAY_COUNT(BUTTONS); index++)
        {
            if (pad.buttons & BUTTONS[index].mask)
            {
                seen.buttons[index] = true;
            }
        }
        if (stick_moved(pad.lx, pad.ly))
        {
            seen.leftStick = true;
        }
        if (stick_moved(pad.rx, pad.ry))
        {
            seen.rightStick = true;
        }
        SceTouchData touch;
        memset(&touch, 0, sizeof(touch));
        if (sceTouchPeek(SCE_TOUCH_PORT_FRONT, &touch, 1) >= 0 && touch.reportNum > 0)
        {
            seen.frontTouch = true;
            seen.frontX = touch.report[0].x;
            seen.frontY = touch.report[0].y;
        }
        memset(&touch, 0, sizeof(touch));
        if (sceTouchPeek(SCE_TOUCH_PORT_BACK, &touch, 1) >= 0 && touch.reportNum > 0)
        {
            seen.backTouch = true;
            seen.backX = touch.report[0].x;
            seen.backY = touch.report[0].y;
        }
        memset(&motion, 0, sizeof(motion));
        if (sceMotionGetState(&motion) >= 0)
        {
            float dx = motion.acceleration.x - restVector.x;
            float dy = motion.acceleration.y - restVector.y;
            float dz = motion.acceleration.z - restVector.z;
            float change = sqrtf(dx * dx + dy * dy + dz * dz);
            float gyro = vector_length(motion.angularVelocity);
            if (change > seen.maxTiltChange)
            {
                seen.maxTiltChange = change;
            }
            if (gyro > seen.maxGyro)
            {
                seen.maxGyro = gyro;
            }
            if (change > 0.3f)
            {
                seen.tilt = true;
            }
        }
        int count = seen_count(&seen);
        if (count != lastSeenCount)
        {
            lastSeenCount = count;
            lastNewFrame = gfx_frame_count();
        }
        uint64_t afterPoll = time_now_us();
        int secondsLeft = afterPoll < deadline ? (int)((deadline - afterPoll) / 1000000ull) : 0;
        draw_checklist(&seen, secondsLeft, &pad);
    }

    uint64_t windowFrames = gfx_frame_count() - openFrame;
    double windowSeconds = (double)(time_now_us() - start) / 1000000.0;
    double windowFps = windowSeconds > 0.0 ? (double)windowFrames / windowSeconds : 0.0;
    log_line("VSTEST input window closed at frame %llu after %.1f s (%llu frames, %.1f frames/s; seen %d of %d, last new item at frame %llu%s)",
             (unsigned long long)gfx_frame_count(), windowSeconds, (unsigned long long)windowFrames, windowFps,
             seen_count(&seen), (int)ARRAY_COUNT(BUTTONS) + 5, (unsigned long long)lastNewFrame,
             timedOut ? ", TIMEOUT" : stopped ? ", stopped" : "");

    ResultStatus missing = stopped ? RESULT_SKIP : RESULT_FAIL;
    char timeoutText[96];
    timeoutText[0] = ' ';
    if (timedOut)
    {
        snprintf(timeoutText, sizeof(timeoutText), "timeout: window cut after %d s at %llu frames (%.1f frames/s)",
                 INPUT_SAFETY_SECONDS, (unsigned long long)windowFrames, windowFps);
    }
    for (size_t index = 0; index < ARRAY_COUNT(BUTTONS); index++)
    {
        result_add(AREA, BUTTONS[index].check, seen.buttons[index] ? RESULT_OK : missing,
                   seen.buttons[index] ? "seen" : timedOut ? timeoutText : "not pressed");
    }
    result_add(AREA, "left_stick", seen.leftStick ? RESULT_OK : missing, seen.leftStick ? "moved" : timedOut ? timeoutText : "not moved");
    result_add(AREA, "right_stick", seen.rightStick ? RESULT_OK : missing, seen.rightStick ? "moved" : timedOut ? timeoutText : "not moved");
    result_add(AREA, "touch_front", seen.frontTouch ? RESULT_OK : missing, "last %d,%d%s", seen.frontX, seen.frontY,
               !seen.frontTouch && timedOut ? " (timeout: window cut by the safety limit)" : "");
    result_add(AREA, "touch_back", seen.backTouch ? RESULT_OK : missing, "last %d,%d%s", seen.backX, seen.backY,
               !seen.backTouch && timedOut ? " (timeout: window cut by the safety limit)" : "");
    result_add(AREA, "motion_tilt", seen.tilt ? RESULT_OK : missing, "max change %.2f g, gyro %.2f rad/s%s",
               (double)seen.maxTiltChange, (double)seen.maxGyro,
               !seen.tilt && timedOut ? " (timeout: window cut by the safety limit)" : "");
}

void test_input_live_screen(void)
{
    while (true)
    {
        SceCtrlData pad;
        memset(&pad, 0, sizeof(pad));
        sceCtrlPeekBufferPositive(0, &pad, 1);
        if ((pad.buttons & SCE_CTRL_CIRCLE) && (pad.buttons & SCE_CTRL_START))
        {
            return;
        }
        SceTouchData front;
        SceTouchData back;
        memset(&front, 0, sizeof(front));
        memset(&back, 0, sizeof(back));
        sceTouchPeek(SCE_TOUCH_PORT_FRONT, &front, 1);
        sceTouchPeek(SCE_TOUCH_PORT_BACK, &back, 1);
        SceMotionState motion;
        memset(&motion, 0, sizeof(motion));
        sceMotionGetState(&motion);

        gfx_frame_begin(COLOR_BACKGROUND);
        gfx_draw_text(24, 12, 3, COLOR_TEXT, "Input: live values");
        gfx_draw_text(24, 46, 2, COLOR_DIM, "Circle+START: back");
        gfx_printf(24, 80, 2, COLOR_TEXT, "buttons %08X", (unsigned int)pad.buttons);
        for (size_t index = 0; index < ARRAY_COUNT(BUTTONS); index++)
        {
            bool down = (pad.buttons & BUTTONS[index].mask) != 0;
            gfx_draw_text(24.0f + (float)(index % 6) * 150.0f, 104.0f + (float)(index / 6) * 22.0f, 2,
                          down ? COLOR_OK : COLOR_DIM, BUTTONS[index].label);
        }
        gfx_printf(24, 160, 2, COLOR_TEXT, "left stick  %3d %3d", pad.lx, pad.ly);
        gfx_printf(24, 182, 2, COLOR_TEXT, "right stick %3d %3d", pad.rx, pad.ry);
        gfx_draw_rect(600, 150, 128, 128, 0xFF404040u);
        gfx_draw_rect(600.0f + (float)pad.lx / 2.0f - 4.0f, 150.0f + (float)pad.ly / 2.0f - 4.0f, 8, 8, COLOR_OK);
        gfx_draw_rect(760, 150, 128, 128, 0xFF404040u);
        gfx_draw_rect(760.0f + (float)pad.rx / 2.0f - 4.0f, 150.0f + (float)pad.ry / 2.0f - 4.0f, 8, 8, COLOR_SKIP);
        gfx_printf(24, 220, 2, COLOR_TEXT, "front touch %u: %d,%d", (unsigned int)front.reportNum,
                   front.reportNum > 0 ? front.report[0].x : -1, front.reportNum > 0 ? front.report[0].y : -1);
        gfx_printf(24, 242, 2, COLOR_TEXT, "back touch  %u: %d,%d", (unsigned int)back.reportNum,
                   back.reportNum > 0 ? back.report[0].x : -1, back.reportNum > 0 ? back.report[0].y : -1);
        for (unsigned int report = 0; report < front.reportNum && report < SCE_TOUCH_MAX_REPORT; report++)
        {
            float x = (float)front.report[report].x * DISPLAY_WIDTH / 1920.0f;
            float y = (float)front.report[report].y * DISPLAY_HEIGHT / 1088.0f;
            gfx_draw_rect(x - 10.0f, y - 10.0f, 20, 20, COLOR_OK);
        }
        for (unsigned int report = 0; report < back.reportNum && report < SCE_TOUCH_MAX_REPORT; report++)
        {
            float x = (float)back.report[report].x * DISPLAY_WIDTH / 1920.0f;
            float y = (float)back.report[report].y * DISPLAY_HEIGHT / 890.0f;
            gfx_draw_rect(x - 10.0f, y - 10.0f, 20, 20, COLOR_SKIP);
        }
        gfx_printf(24, 290, 2, COLOR_TEXT, "accel %+.3f %+.3f %+.3f g", (double)motion.acceleration.x,
                   (double)motion.acceleration.y, (double)motion.acceleration.z);
        gfx_printf(24, 312, 2, COLOR_TEXT, "gyro  %+.3f %+.3f %+.3f rad/s", (double)motion.angularVelocity.x,
                   (double)motion.angularVelocity.y, (double)motion.angularVelocity.z);
        gfx_printf(24, 334, 2, COLOR_TEXT, "quat  %+.3f %+.3f %+.3f %+.3f", (double)motion.deviceQuat.x,
                   (double)motion.deviceQuat.y, (double)motion.deviceQuat.z, (double)motion.deviceQuat.w);
        gfx_frame_end();
    }
}
