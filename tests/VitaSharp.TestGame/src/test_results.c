/*
 * The results table checks itself (area "results"), before anything else runs: a run with more checks than the table
 * holds must say so with a FAIL line counted in the "# done" line, never end as if every check had been written.
 * The filler entries and the results file written here are gone before the first real check.
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <psp2/io/fcntl.h>

#include "app.h"
#include "results.h"

#define FILLER_AREA "filler"
/* stops the filling of a table that never gets full */
#define FILLER_LIMIT 8192
/* checks added after the first one the table refused */
#define EXTRA_LOST 2

static int filler_kept(void)
{
    int okCount;
    int failCount;
    int skipCount;
    results_totals(FILLER_AREA, &okCount, &failCount, &skipCount);
    return okCount;
}

/* Adds checks until the table refused the first one plus EXTRA_LOST more; returns how many were added. */
static int fill_table(void)
{
    int added = 0;
    while (added < FILLER_LIMIT && added - filler_kept() <= EXTRA_LOST)
    {
        char check[16];
        snprintf(check, sizeof(check), "fill_%d", added);
        result_add(FILLER_AREA, check, RESULT_OK, "%d", added);
        added++;
    }
    return added;
}

/* Reads the results file back: the count of its results/table_full FAIL line (-1 without one) and the fail=N of its
 * "# done" line (-1 without one). */
static void read_back(int *lostInFile, int *failInDone)
{
    static char text[8192];
    *lostInFile = -1;
    *failInDone = -1;
    SceUID file = sceIoOpen(VSTEST_RESULTS_PATH, SCE_O_RDONLY, 0);
    if (file < 0)
    {
        return;
    }
    /* both lines are at the end of the file */
    SceOff size = sceIoLseek(file, 0, SCE_SEEK_END);
    SceOff wanted = (SceOff)sizeof(text) - 1;
    sceIoLseek(file, size > wanted ? size - wanted : 0, SCE_SEEK_SET);
    int length = sceIoRead(file, text, sizeof(text) - 1);
    sceIoClose(file);
    text[length > 0 ? length : 0] = '\0';
    static const char FULL_LINE[] = "\nresults\ttable_full\tFAIL\t";
    const char *full = strstr(text, FULL_LINE);
    if (full != NULL)
    {
        *lostInFile = atoi(full + sizeof(FULL_LINE) - 1);
    }
    const char *done = strstr(text, "\n# done ");
    const char *fail = done != NULL ? strstr(done, "fail=") : NULL;
    if (fail != NULL)
    {
        *failInDone = atoi(fail + 5);
    }
}

void test_results_table_run(void)
{
    results_set_quiet(true);
    int added = fill_table();
    int kept = filler_kept();
    results_write_file(true);
    results_set_quiet(false);
    int lostInFile;
    int failInDone;
    read_back(&lostInFile, &failInDone);

    /* the real run starts with an empty table and an empty file */
    results_init();
    result_check("results", "full_table_fails_the_run",
                 added - kept == EXTRA_LOST + 1 && lostInFile == added - kept && failInDone == 1,
                 "added %d, kept %d, lost in file %d, done fail=%d", added, kept, lostInFile, failInDone);
    results_write_file(false);
}
