#include "results.h"

#include <stdarg.h>
#include <stdio.h>
#include <string.h>

#include <psp2/io/fcntl.h>
#include <psp2/io/stat.h>
#include <psp2/kernel/clib.h>
#include <psp2/kernel/modulemgr.h>
#include <psp2/kernel/processmgr.h>

/* checks of one run; one more entry is kept for the line that says the table was full */
#define MAX_RESULTS 1024
#define FULL_AREA "results"
#define FULL_CHECK "table_full"

static ResultEntry g_results[MAX_RESULTS + 1];
static int g_resultCount = 0;
/* results that did not fit; the FULL_CHECK entry exists from the first one on */
static int g_droppedCount = 0;
static bool g_quiet = false;

uint64_t time_now_us(void)
{
    return sceKernelGetProcessTimeWide();
}

void log_line(const char *format, ...)
{
    char buffer[256];
    va_list args;
    va_start(args, format);
    vsnprintf(buffer, sizeof(buffer), format, args);
    va_end(args);
    sceClibPrintf("%s\n", buffer);
}

void results_init(void)
{
    g_resultCount = 0;
    g_droppedCount = 0;
    sceIoMkdir("ux0:data", 0777);
    sceIoMkdir(VSTEST_DATA_DIR, 0777);
}

void results_set_quiet(bool quiet)
{
    g_quiet = quiet;
}

const char *result_status_name(ResultStatus status)
{
    if (status == RESULT_OK)
    {
        return "OK";
    }
    if (status == RESULT_FAIL)
    {
        return "FAIL";
    }
    return "SKIP";
}

static ResultEntry *find_entry(const char *area, const char *check)
{
    for (int index = 0; index < g_resultCount; index++)
    {
        if (strcmp(g_results[index].area, area) == 0 && strcmp(g_results[index].check, check) == 0)
        {
            return &g_results[index];
        }
    }
    return NULL;
}

/* Counts a result that did not fit in the FULL_CHECK entry, a FAIL: a run that lost results never ends as a good one.
 * The entry names the first one lost. */
static void record_dropped(const char *area, const char *check)
{
    static char firstDropped[64];
    g_droppedCount++;
    ResultEntry *entry = find_entry(FULL_AREA, FULL_CHECK);
    if (entry == NULL)
    {
        snprintf(firstDropped, sizeof(firstDropped), "%.15s/%.47s", area, check);
        entry = &g_results[g_resultCount];
        g_resultCount++;
        snprintf(entry->area, sizeof(entry->area), "%s", FULL_AREA);
        snprintf(entry->check, sizeof(entry->check), "%s", FULL_CHECK);
        entry->status = RESULT_FAIL;
    }
    snprintf(entry->value, sizeof(entry->value), "%d over %d, first %s", g_droppedCount, MAX_RESULTS,
             firstDropped);
    if (!g_quiet)
    {
        log_line("VSTEST\t%s\t%s\tFAIL\t%s", entry->area, entry->check, entry->value);
    }
}

/* NULL when the table is full: the result is counted in the FULL_CHECK entry instead. */
static ResultEntry *find_or_add(const char *area, const char *check)
{
    ResultEntry *known = find_entry(area, check);
    if (known != NULL)
    {
        return known;
    }
    int reserved = find_entry(FULL_AREA, FULL_CHECK) != NULL ? 1 : 0;
    if (g_resultCount - reserved >= MAX_RESULTS)
    {
        record_dropped(area, check);
        return NULL;
    }
    ResultEntry *entry = &g_results[g_resultCount];
    g_resultCount++;
    return entry;
}

static void add_entry(const char *area, const char *check, ResultStatus status, const char *valueFormat, va_list args)
{
    ResultEntry *entry = find_or_add(area, check);
    if (entry == NULL)
    {
        if (!g_quiet)
        {
            log_line("VSTEST results table full, dropping %s %s", area, check);
        }
        return;
    }
    snprintf(entry->area, sizeof(entry->area), "%s", area);
    snprintf(entry->check, sizeof(entry->check), "%s", check);
    entry->status = status;
    vsnprintf(entry->value, sizeof(entry->value), valueFormat, args);
    if (!g_quiet)
    {
        log_line("VSTEST\t%s\t%s\t%s\t%s", entry->area, entry->check, result_status_name(status), entry->value);
    }
}

void result_add(const char *area, const char *check, ResultStatus status, const char *valueFormat, ...)
{
    va_list args;
    va_start(args, valueFormat);
    add_entry(area, check, status, valueFormat, args);
    va_end(args);
}

void result_check(const char *area, const char *check, bool condition, const char *valueFormat, ...)
{
    va_list args;
    va_start(args, valueFormat);
    add_entry(area, check, condition ? RESULT_OK : RESULT_FAIL, valueFormat, args);
    va_end(args);
}

void result_timing(const char *area, const char *check, bool contract, bool withinBound, const char *valueFormat, ...)
{
    ResultStatus status = RESULT_FAIL;
    if (contract)
    {
        status = withinBound ? RESULT_OK : RESULT_SKIP;
    }
    va_list args;
    va_start(args, valueFormat);
    add_entry(area, check, status, valueFormat, args);
    va_end(args);
}

void results_clear_area(const char *area)
{
    int kept = 0;
    for (int index = 0; index < g_resultCount; index++)
    {
        if (strcmp(g_results[index].area, area) != 0)
        {
            g_results[kept] = g_results[index];
            kept++;
        }
    }
    g_resultCount = kept;
}

int results_count(void)
{
    return g_resultCount;
}

const ResultEntry *results_get(int index)
{
    if (index < 0 || index >= g_resultCount)
    {
        return NULL;
    }
    return &g_results[index];
}

void results_totals(const char *area, int *okCount, int *failCount, int *skipCount)
{
    *okCount = 0;
    *failCount = 0;
    *skipCount = 0;
    for (int index = 0; index < g_resultCount; index++)
    {
        if (area != NULL && strcmp(g_results[index].area, area) != 0)
        {
            continue;
        }
        if (g_results[index].status == RESULT_OK)
        {
            (*okCount)++;
        }
        else if (g_results[index].status == RESULT_FAIL)
        {
            (*failCount)++;
        }
        else
        {
            (*skipCount)++;
        }
    }
}

static void write_text(SceUID file, const char *text)
{
    sceIoWrite(file, text, strlen(text));
}

void results_write_file(bool finished)
{
    SceUID file = sceIoOpen(VSTEST_RESULTS_PATH, SCE_O_WRONLY | SCE_O_CREAT | SCE_O_TRUNC, 0777);
    if (file < 0)
    {
        log_line("VSTEST cannot write %s: 0x%08X", VSTEST_RESULTS_PATH, (unsigned int)file);
        return;
    }
    char line[256];
    write_text(file, "# VitaSharp test game results: area\tcheck\tOK|FAIL|SKIP\tvalue\n");
    /* the firmware the run saw: a recording made on a real console (build/testgame-compare.sh --record) keeps it */
    SceKernelSystemSwVersion version;
    memset(&version, 0, sizeof(version));
    version.size = sizeof(version);
    if (sceKernelGetSystemSwVersion(&version) == 0)
    {
        snprintf(line, sizeof(line), "# firmware %.27s 0x%08X\n", version.versionString, (unsigned int)version.version);
        write_text(file, line);
    }
    for (int index = 0; index < g_resultCount; index++)
    {
        const ResultEntry *entry = &g_results[index];
        snprintf(line, sizeof(line), "%.15s\t%.47s\t%s\t%.95s\n", entry->area, entry->check, result_status_name(entry->status),
                 entry->value);
        write_text(file, line);
    }
    if (finished)
    {
        int okCount;
        int failCount;
        int skipCount;
        results_totals(NULL, &okCount, &failCount, &skipCount);
        snprintf(line, sizeof(line), "# done ok=%d fail=%d skip=%d\n", okCount, failCount, skipCount);
        write_text(file, line);
        if (!g_quiet)
        {
            log_line("VSTEST done ok=%d fail=%d skip=%d", okCount, failCount, skipCount);
        }
    }
    sceIoClose(file);
}
