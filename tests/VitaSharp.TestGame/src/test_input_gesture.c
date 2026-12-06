/*
 * Input: libsystemgesture's primitive recognizer names each primitive after the touch report it comes from.
 *
 * FW 3.74 (sceSystemGestureUpdatePrimitiveTouchRecognizer) stores primitiveID = (port << 8) | report id: a front
 * contact keeps its SceTouchReport id, a rear one becomes 0x100 | id. Games look the primitive up by the report id of
 * their own touch data (Table Football's OK button on its "IMPORTANT INFORMATION" screen); a recognizer that numbers
 * primitives with its own counter makes the lookup miss and the button never answers.
 *
 * Checks (area "input"):
 *   gesture_primitive_id_two_fingers_and_rear   two front fingers (report ids 5 and 9) and one rear finger (id 70)
 *                                               in one update: three BEGIN primitives 5, 9 and 0x146, each at its
 *                                               own report's position; the next update with the fingers moved keeps
 *                                               the three ids ACTIVE; an update without them ENDs the three
 *   gesture_primitive_id_front_70               neighbour that must not change: a front report with id 70 alone is
 *                                               primitive 70 (the rear bit only for the rear panel)
 */
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include <psp2/sysmodule.h>
#include <psp2/touch.h>

#include "app.h"

#define AREA "input"

/* VitaSDK has the libsystemgesture stubs, not the header: a 96-byte event, state at +0, primitiveID at +4, the
 * current position at +12 / +14 */
#define PRIMITIVE_EVENT_SIZE 96
#define PRIMITIVE_STATE_BEGIN 1
#define PRIMITIVE_STATE_ACTIVE 2
#define PRIMITIVE_STATE_END 3
#define PRIMITIVE_EVENTS_MAX 8
#define REAR_PRIMITIVE(id) ((uint16_t)(0x100 | (id)))

int sceSystemGestureInitializePrimitiveTouchRecognizer(void *parameter);
int sceSystemGestureFinalizePrimitiveTouchRecognizer(void);
int sceSystemGestureUpdatePrimitiveTouchRecognizer(const SceTouchData *front, const SceTouchData *back);
int sceSystemGestureGetPrimitiveTouchEvents(void *events, unsigned int capacity, unsigned int *count);

typedef struct GestureContact
{
    uint8_t reportId;
    int16_t x;
    int16_t y;
} GestureContact;

typedef struct GestureEvents
{
    int result;
    unsigned int count;
    uint8_t bytes[PRIMITIVE_EVENT_SIZE * PRIMITIVE_EVENTS_MAX];
} GestureEvents;

static void touch_fill(SceTouchData *touch, uint64_t timestamp, const GestureContact *contacts, unsigned int count)
{
    memset(touch, 0, sizeof(*touch));
    touch->timeStamp = timestamp;
    touch->reportNum = count;
    for (unsigned int index = 0; index < count; index++)
    {
        touch->report[index].id = contacts[index].reportId;
        touch->report[index].force = 128;
        touch->report[index].x = (uint16_t)contacts[index].x;
        touch->report[index].y = (uint16_t)contacts[index].y;
    }
}

/* One update with these front and rear samples, then every primitive event into events */
static void gesture_update(GestureEvents *events, uint64_t *timestamp, const GestureContact *front,
                           unsigned int frontCount, const GestureContact *rear, unsigned int rearCount)
{
    static SceTouchData frontData;
    static SceTouchData rearData;
    *timestamp += 16667;
    touch_fill(&frontData, *timestamp, front, frontCount);
    touch_fill(&rearData, *timestamp, rear, rearCount);
    memset(events, 0, sizeof(*events));
    events->result = sceSystemGestureUpdatePrimitiveTouchRecognizer(&frontData, &rearData);
    if (events->result >= 0)
    {
        events->result = sceSystemGestureGetPrimitiveTouchEvents(events->bytes, PRIMITIVE_EVENTS_MAX, &events->count);
    }
}

static uint16_t read16(const uint8_t *bytes)
{
    return (uint16_t)(bytes[0] | (bytes[1] << 8));
}

/*
 * True when the events hold a primitive with this primitiveID, in this state, at (x, y) (the position is skipped when
 * x is negative).
 */
static bool has_primitive(const GestureEvents *events, uint16_t primitiveId, uint32_t state, int x, int y)
{
    for (unsigned int index = 0; index < events->count && index < PRIMITIVE_EVENTS_MAX; index++)
    {
        const uint8_t *event = events->bytes + index * PRIMITIVE_EVENT_SIZE;
        if (read16(event + 4) != primitiveId || event[0] != state)
        {
            continue;
        }
        if (x < 0 || ((int16_t)read16(event + 12) == x && (int16_t)read16(event + 14) == y))
        {
            return true;
        }
    }
    return false;
}

/*
 * "primitiveID (hex)/state" of up to four events for the result line (a value holds 95 characters; the positions of every
 * update are in the log's "[touch] gesture update" lines)
 */
static void describe(const GestureEvents *events, char *text, size_t size)
{
    size_t used = 0;
    text[0] = '\0';
    for (unsigned int index = 0; index < events->count && index < 4 && used < size; index++)
    {
        const uint8_t *event = events->bytes + index * PRIMITIVE_EVENT_SIZE;
        int written = snprintf(text + used, size - used, " %X/%u", (unsigned int)read16(event + 4),
                               (unsigned int)event[0]);
        if (written < 0)
        {
            break;
        }
        used += (size_t)written;
    }
}

void test_input_gesture_run(void)
{
    int loaded = sceSysmoduleLoadModule(SCE_SYSMODULE_SYSTEM_GESTURE);
    int initialized = sceSystemGestureInitializePrimitiveTouchRecognizer(NULL);
    uint64_t timestamp = 2000000;
    GestureEvents events;
    char begun[32];
    char moved[32];
    char ended[32];

    static const GestureContact frontDown[] = {{5, 300, 200}, {9, 1500, 700}};
    static const GestureContact rearDown[] = {{70, 900, 500}};
    gesture_update(&events, &timestamp, frontDown, 2, rearDown, 1);
    bool beginOk = events.result >= 0 && events.count == 3 &&
                   has_primitive(&events, 5, PRIMITIVE_STATE_BEGIN, 300, 200) &&
                   has_primitive(&events, 9, PRIMITIVE_STATE_BEGIN, 1500, 700) &&
                   has_primitive(&events, REAR_PRIMITIVE(70), PRIMITIVE_STATE_BEGIN, 900, 500);
    describe(&events, begun, sizeof(begun));

    static const GestureContact frontMoved[] = {{5, 320, 210}, {9, 1480, 690}};
    static const GestureContact rearMoved[] = {{70, 920, 520}};
    gesture_update(&events, &timestamp, frontMoved, 2, rearMoved, 1);
    bool activeOk = events.result >= 0 && events.count == 3 &&
                    has_primitive(&events, 5, PRIMITIVE_STATE_ACTIVE, 320, 210) &&
                    has_primitive(&events, 9, PRIMITIVE_STATE_ACTIVE, 1480, 690) &&
                    has_primitive(&events, REAR_PRIMITIVE(70), PRIMITIVE_STATE_ACTIVE, 920, 520);
    describe(&events, moved, sizeof(moved));

    gesture_update(&events, &timestamp, NULL, 0, NULL, 0);
    bool endOk = events.result >= 0 && events.count == 3 && has_primitive(&events, 5, PRIMITIVE_STATE_END, -1, 0) &&
                 has_primitive(&events, 9, PRIMITIVE_STATE_END, -1, 0) &&
                 has_primitive(&events, REAR_PRIMITIVE(70), PRIMITIVE_STATE_END, -1, 0);
    describe(&events, ended, sizeof(ended));
    result_check(AREA, "gesture_primitive_id_two_fingers_and_rear",
                 loaded >= 0 && initialized >= 0 && beginOk && activeOk && endOk,
                 "load %08X init %08X begin%s move%s end%s", (unsigned int)loaded, (unsigned int)initialized, begun,
                 moved, ended);

    /* the ENDed primitives leave at the next update; a front id 70 is then primitive 70 */
    static const GestureContact frontSeventy[] = {{70, 600, 400}};
    gesture_update(&events, &timestamp, frontSeventy, 1, NULL, 0);
    bool frontOk = events.result >= 0 && events.count == 1 &&
                   has_primitive(&events, 70, PRIMITIVE_STATE_BEGIN, 600, 400);
    describe(&events, begun, sizeof(begun));
    result_check(AREA, "gesture_primitive_id_front_70", frontOk, "0x%08X count %u:%s", (unsigned int)events.result,
                 events.count, begun);
    gesture_update(&events, &timestamp, NULL, 0, NULL, 0);

    sceSystemGestureFinalizePrimitiveTouchRecognizer();
    if (loaded >= 0)
    {
        sceSysmoduleUnloadModule(SCE_SYSMODULE_SYSTEM_GESTURE);
    }
}
