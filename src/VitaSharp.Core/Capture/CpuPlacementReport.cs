using System.Globalization;

namespace VitaSharp.Core.Capture;

/// <summary>
/// The host's thread placement in a "Gravar tudo" capture (Android: Mobile.Core Performance/ThreadPlacement.cs pins the
/// hot threads to the fast cores). The front-end gives context.txt one line for the plan and one per placed thread
/// (<see cref="CaptureContext.HostCpuPlacement"/>); report.txt's "CPU placement" shows, per thread, its cores at the
/// stop and how many times it moved during the recording, so a placement that flaps between two threads shows without
/// the phone.
/// </summary>
public static class CpuPlacementReport
{
    /// <summary>Prefix of a thread's line in context.txt.</summary>
    public const string ThreadPrefix = "cpu-placement: ";

    /// <summary>Prefix of the plan's line in context.txt.</summary>
    public const string PlanPrefix = "cpu-placement-plan: ";

    /// <summary>context.txt: the clusters ("0-5 @2.0GHz cap 382, ..."), the policy and the main thread's changes so far.</summary>
    public static string PlanLine(string clusters, string policy, int mainChanges) =>
        string.Create(CultureInfo.InvariantCulture, $"{PlanPrefix}{Clean(clusters)}|{Clean(policy)}|{mainChanges}");

    /// <summary>context.txt: one thread, its cores now ("6-7"), its moves so far and its last load in fast-core units.</summary>
    public static string ThreadLine(int tid, string name, string role, string cpus, int moves, bool main, double fastCoreLoad) =>
        string.Create(CultureInfo.InvariantCulture, $"{ThreadPrefix}{tid}|{Clean(name)}|{Clean(role)}|{Clean(cpus)}|{moves}|{(main ? 1 : 0)}|{fastCoreLoad:0.00}");

    /// <summary>Prefix of a placement step's line in context.txt (the history before the stop).</summary>
    public const string StepPrefix = "cpu-placement-step: ";

    /// <summary>context.txt: one thread at one placement step: its CPU time over the window (1.0 = one core, on the cores
    /// it was allowed), the cores it was allowed before ("0-5") and the ones the step gave it, and whether the misfit rule
    /// made it busy.</summary>
    public static string StepLine(int step, int tid, string name, string role, double load, string before, string after, bool misfit) =>
        string.Create(CultureInfo.InvariantCulture, $"{StepPrefix}{step}|{tid}|{Clean(name)}|{Clean(role)}|{load:0.00}|{Clean(before)}|{Clean(after)}|{(misfit ? 1 : 0)}");

    /// <summary>Prefix of the line in context.txt that counts the masks given again after a resume.</summary>
    public const string ResumePrefix = "cpu-placement-resume: ";

    /// <summary>context.txt: the placement steps so far that gave the threads their cores again after the game went on
    /// from a pause (the system may undo the masks while the app is in the background), and how many threads the last
    /// one gave them to.</summary>
    public static string ResumeLine(int refreshes, int lastThreads) =>
        string.Create(CultureInfo.InvariantCulture, $"{ResumePrefix}{refreshes}|{lastThreads}");

    private static string Clean(string text) => text.Replace('|', '/').Replace('\n', ' ');

    /// <summary>report.txt's "CPU placement": the plan at the stop and each thread's cores and moves during the
    /// recording (stop minus start); empty when the front-end does not place threads.</summary>
    public static List<string> Section(List<string> ctxStart, List<string> ctxStop)
    {
        var lines = new List<string>();
        string[]? planStop = LastFields(ctxStop, PlanPrefix);
        if (planStop == null || planStop.Length < 3)
        {
            return lines;
        }

        string[]? planStart = LastFields(ctxStart, PlanPrefix);
        int changesStop = ParseInt(planStop[2]);
        int changesStart = planStart is { Length: >= 3 } ? ParseInt(planStart[2]) : 0;
        lines.Add("CPU placement (host threads pinned by the front-end; cores at the stop, moves during the recording; Mobile.Core Performance/ThreadPlacement.cs):");
        lines.Add($"  clusters {planStop[0]}; policy {planStop[1]}; main guest thread changes {changesStop - changesStart} during the recording ({changesStop} in the session)");

        AddResumes(lines, ctxStart, ctxStop);
        var startMoves = new Dictionary<string, int>();
        foreach (string[] fields in AllFields(ctxStart, ThreadPrefix))
        {
            if (fields.Length >= 5)
            {
                startMoves[fields[0]] = ParseInt(fields[4]);
            }
        }

        var rows = new List<(int Moves, string Line)>();
        foreach (string[] fields in AllFields(ctxStop, ThreadPrefix))
        {
            if (fields.Length < 7)
            {
                continue;
            }

            int moves = ParseInt(fields[4]);
            int during = moves - startMoves.GetValueOrDefault(fields[0]);
            string main = fields[5] == "1" ? ", the main guest thread" : "";
            rows.Add((during, $"  '{fields[1]}' (tid {fields[0]}, {fields[2]}{main}): cores {fields[3]}, load {fields[6]} of a fast core; moved {during} time(s) during the recording ({moves} in the session)"));
        }

        foreach ((int _, string line) in rows.OrderByDescending(r => r.Moves))
        {
            lines.Add(line);
        }

        AddHistory(lines, ctxStop);
        return lines;
    }

    /// <summary>The masks given again after a resume (context.txt <see cref="ResumePrefix"/>), when the front-end
    /// counts them.</summary>
    private static void AddResumes(List<string> lines, List<string> ctxStart, List<string> ctxStop)
    {
        string[]? stop = LastFields(ctxStop, ResumePrefix);
        if (stop == null || stop.Length < 2)
        {
            return;
        }

        string[]? start = LastFields(ctxStart, ResumePrefix);
        int refreshes = ParseInt(stop[0]);
        int during = refreshes - (start is { Length: >= 1 } ? ParseInt(start[0]) : 0);
        lines.Add(refreshes == 0
            ? "  masks given again after a resume (pause menu, app back from the background): none in the session"
            : $"  masks given again after a resume (pause menu, app back from the background): {during} time(s) during the recording ({refreshes} in the session), the last one to {ParseInt(stop[1])} thread(s)");
    }

    /// <summary>The placement steps before the stop (context.txt <see cref="StepPrefix"/> lines), one line per step:
    /// each thread's CPU time, cores before -> cores given, "*" when the misfit rule made it busy.</summary>
    private static void AddHistory(List<string> lines, List<string> ctxStop)
    {
        var steps = new List<(string Step, List<string> Threads)>();
        int misfits = 0;
        foreach (string[] fields in AllFields(ctxStop, StepPrefix))
        {
            if (fields.Length < 8)
            {
                continue;
            }

            if (steps.Count == 0 || steps[^1].Step != fields[0])
            {
                steps.Add((fields[0], new List<string>()));
            }

            bool misfit = fields[7] == "1";
            if (misfit)
            {
                misfits++;
            }

            steps[^1].Threads.Add($"'{fields[2]}' {fields[4]} {fields[5]} -> {fields[6]}{(misfit ? "*" : "")}");
        }

        if (steps.Count == 0)
        {
            return;
        }

        lines.Add($"  history: {steps.Count} step(s) before the stop, about one a second; per thread its CPU time over the step (1.0 = one core, on the cores it was allowed), cores before -> cores given; * = the misfit rule made it busy ({misfits} time(s)):");
        foreach ((string step, List<string> threads) in steps)
        {
            lines.Add($"    step {step}: {string.Join(", ", threads)}");
        }
    }

    private static int ParseInt(string text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;

    private static string[]? LastFields(List<string> lines, string prefix)
    {
        string[]? last = null;
        foreach (string[] fields in AllFields(lines, prefix))
        {
            last = fields;
        }

        return last;
    }

    private static IEnumerable<string[]> AllFields(List<string> lines, string prefix)
    {
        foreach (string line in lines)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                yield return line[prefix.Length..].Split('|');
            }
        }
    }
}
