using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The cause of a hang in one line, at the top of a stall dump (desktop watchdog, Android session, F8 capture): who holds
/// whom, read from the guest threads' waits without the game. In order:
/// <list type="number">
/// <item>a deadlock: a chain of owned objects (a mutex's owner, the thread a thread-end wait waits for) that comes back
/// to a thread in it;</item>
/// <item>a probable impasse: threads that wait with no timeout for objects without an owner (event flag, semaphore,
/// cond, message pipe) whose last signaller is the next thread of a cycle, itself waiting with no timeout (the Metal
/// Gear Solid HD kind: main waits the End Frame thread's flag, End Frame waits main's);</item>
/// <item>every guest thread waiting (or sleeping in a delay): with no timeout and no delay, no deadline is armed and only
/// a host event (vblank, an I/O or audio completion, a callback) or another process can wake one; the waited objects
/// follow, grouped, with their last signallers, then the delays;</item>
/// <item>otherwise the threads that run (in guest code, in an HLE call, blocked in the host): the hang is no guest
/// wait.</item>
/// </list>
/// The GPU worker's command and queue follow as the host side. docs/notes/debug-mode.md describes the lines.
/// </summary>
public static unsafe class HangCause
{
    /// <summary>The first line's prefix (the F8 report finds the last stall's line in the log by it).</summary>
    public const string Prefix = "hang cause: ";

    /// <summary>The lines for a whole system: one verdict per process (the first one with <see cref="Prefix"/>, the
    /// others' processes named), then the GPU worker.</summary>
    public static List<string> Lines(Emulator emu)
    {
        var lines = new List<string>();
        Emulator[] others = emu.Vita?.Processes.Where(p => !ReferenceEquals(p, emu)).ToArray() ?? [];
        AddProcess(lines, emu.Kernel.Threads.ToArray(), others.Length > 0 ? emu.Describe() : null);
        foreach (Emulator process in others)
        {
            AddProcess(lines, process.Kernel.Threads.ToArray(), process.Describe() + (process.Suspended ? " (suspended)" : ""));
        }

        if (GpuLine(emu.Gpu, System.Diagnostics.Stopwatch.GetTimestamp()) is { } gpu)
        {
            lines.Add("  " + gpu);
        }

        AddUnansweredRequests(lines, emu);
        foreach (Emulator process in others)
        {
            AddUnansweredRequests(lines, process);
        }

        return lines;
    }

    /// <summary>"  system screen not opened: X (no system shell runs; the title waits for it)" and the PSM license line
    /// behind it, for a process that asked the system for a screen nobody opened.</summary>
    private static void AddUnansweredRequests(List<string> lines, Emulator process)
    {
        if (process.UnansweredSystemRequest is { } request)
        {
            lines.Add(process.SystemRequestCanceled
                ? $"  system screen not opened: {request} (no system shell runs; the request was discarded and the title's launch parameter callback told 0x8080201B)"
                : $"  system screen not opened: {request} (no system shell runs; the title waits for it)");
        }

        if (process.PsmLicenseProblem is { } license)
        {
            lines.Add("  " + license);
        }
    }

    /// <summary>"host: the GPU worker is executing X waiting N ms for sync object 0x.. to leave the display (...), M
    /// commands pending (...); K threads wait for the GPU's progress (up to command S)", or null when the GPU is idle
    /// with nothing waited.</summary>
    public static string? GpuLine(VitaSharp.Core.Gpu.GpuQueue gpu, long nowTimestamp)
    {
        string waiting = gpu.DescribeWorkerWait(nowTimestamp);
        int progressWaiters = gpu.ProgressWaiters;
        if (gpu.Executing == null && gpu.Pending <= 0 && waiting.Length == 0 && progressWaiters == 0)
        {
            return null;
        }

        string executing = gpu.Executing?.GetType().Name ?? "nothing";
        string line = $"host: the GPU worker is executing {executing}{waiting}, {gpu.Pending} commands pending (submitted {gpu.Submitted}, completed {gpu.Completed})";
        if (progressWaiters > 0)
        {
            line += $"; {progressWaiters} threads wait for the GPU's progress (up to command {gpu.MaxWaited})";
        }

        return line;
    }

    private static void AddProcess(List<string> lines, GuestThread[] threads, string? process)
    {
        List<string> verdict = Analyze(threads);
        string head = verdict[0];
        if (process != null)
        {
            head = $"{process}: {head}";
        }

        lines.Add(lines.Count == 0 ? Prefix + head : "  " + head);
        for (int i = 1; i < verdict.Count; i++)
        {
            lines.Add("  " + verdict[i]);
        }
    }

    /// <summary>The verdict for one process's threads: the first line, then its details.</summary>
    public static List<string> Analyze(IReadOnlyList<GuestThread> threads) => Analyze(threads, Environment.TickCount64);

    /// <summary>A thread that runs guest code this long (host ms) without an HLE call is named as a loop with no kernel
    /// call: a game thread calls the kernel many times a second, a spin on a variable no other thread writes does not.</summary>
    public const long LoopWithoutCallMs = 1000;

    /// <summary><see cref="Analyze(IReadOnlyList{GuestThread})"/> at host time <paramref name="nowMs"/>
    /// (Environment.TickCount64: the open gap since each running thread's last HLE call).</summary>
    public static List<string> Analyze(IReadOnlyList<GuestThread> threads, long nowMs)
    {
        var live = new List<GuestThread>();
        foreach (GuestThread thread in threads)
        {
            if (thread.Status is not (ThreadStatus.Dormant or ThreadStatus.Dead))
            {
                live.Add(thread);
            }
        }

        if (live.Count == 0)
        {
            return ["no live guest thread"];
        }

        if (FindCycle(live, threads, softEdges: false) is { } deadlock)
        {
            return ["DEADLOCK: each thread holds what the next one waits for: " + deadlock];
        }

        if (FindCycle(live, threads, softEdges: true) is { } impasse)
        {
            return ["probable impasse: each thread waits with no timeout for an object the next one signalled last, and that one waits too: " + impasse];
        }

        var running = new List<GuestThread>();
        int timed = 0;
        int delaying = 0;
        GuestThread? firstTimed = null;
        foreach (GuestThread thread in live)
        {
            if (IsDelaying(thread))
            {
                delaying++;
            }
            else if (!IsWaiting(thread))
            {
                running.Add(thread);
            }
            else if (thread.WaitLimitUs >= 0)
            {
                timed++;
                firstTimed ??= thread;
            }
        }

        if (running.Count > 0)
        {
            int looping = 0;
            int busy = 0;
            foreach (GuestThread thread in running)
            {
                if (LoopGap(thread, nowMs) != null)
                {
                    looping++;
                }
                else if (IsBusyLoop(thread))
                {
                    busy++;
                }
            }

            string head = $"no guest wait holds it: {running.Count} of {live.Count} threads run";
            if (looping > 0)
            {
                head += $", {looping} in a loop of guest code with no kernel call for over {LoopWithoutCallMs} ms";
            }

            if (busy > 0)
            {
                head += $", {busy} in a busy loop (over {BusyLoopCalls} HLE calls with no wait: polling a word another thread should write)";
            }

            head += ": ";
            var sb = new StringBuilder(head);
            for (int i = 0; i < running.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(Running(running[i], nowMs));
            }

            var details = new List<string> { sb.ToString() };
            details.AddRange(NeverSignalled(live, threads));
            return details;
        }

        string verdict;
        if (timed == 0 && delaying == 0)
        {
            verdict = $"every guest thread waits with no timeout ({live.Count}): none runs until a host event (vblank, an I/O or audio completion, a callback) or another process signals one";
        }
        else if (delaying == 0)
        {
            verdict = $"every guest thread waits ({live.Count}, {timed} with a timeout: those wake by themselves and, with no progress, wait again)";
        }
        else
        {
            verdict = $"every guest thread waits or sleeps ({live.Count}, {timed} waits with a timeout, {delaying} in a delay: those wake by themselves and, with no progress, wait again)";
        }

        if (firstTimed?.CurrentWaitSync is { } timedSync && LastOp(timedSync) is { Length: > 0 } timedLastOp)
        {
            // the timed wait's object: what last happened there says whether the loop can ever be satisfied
            verdict += $"; {WaitGraph.Hop(timedSync, threads, firstTimed).What}{timedLastOp}";
        }

        var result = new List<string> { verdict };
        result.AddRange(WaitedObjects(live, threads));
        foreach (GuestThread thread in live)
        {
            if (IsDelaying(thread))
            {
                result.Add(string.Create(CultureInfo.InvariantCulture, $"{WaitGraph.Named(thread)} sleeps {thread.WaitLimitUs} us ({thread.ShortState()})"));
            }
        }

        return result;
    }

    private static bool IsWaiting(GuestThread thread) => thread.Status == ThreadStatus.Waiting && thread.CurrentWaitSync != null;

    /// <summary>" [last op: -3.0 ms [cycle N] set 0x2 by 0x..]": the waited object's last operation
    /// (<see cref="SyncHistory"/>), so the verdict line itself says what last happened on the object of an impasse or a
    /// timed wait; empty for an object without a history.</summary>
    private static string LastOp(object? sync)
    {
        if (sync is not KernelObject kernelObject)
        {
            return "";
        }

        string last = kernelObject.DescribeHistory(SyncHistory.Now(), 1);
        return last.Length == 0 ? "" : $" [{last}]";
    }

    /// <summary>In a delay (sceKernelDelayThread): Running, with a deadline armed.</summary>
    private static bool IsDelaying(GuestThread thread) => thread.Status != ThreadStatus.Waiting && thread.WaitLimitUs >= 0;

    private static bool WaitsForever(GuestThread thread) => IsWaiting(thread) && thread.WaitLimitUs < 0;

    /// <summary>
    /// The thread a waiting thread depends on: the owner of what it waits for (a mutex's owner, the thread a thread-end
    /// wait waits for) or, with <paramref name="softEdges"/>, for an object without an owner that it waits for with no
    /// timeout, the object's last signaller when that thread also waits with no timeout.
    /// </summary>
    private static (string What, GuestThread? Next, bool Owned) Hop(GuestThread thread, IReadOnlyList<GuestThread> threads, bool softEdges)
    {
        object? sync = thread.CurrentWaitSync;
        if (sync == null || !IsWaiting(thread))
        {
            return ("", null, false);
        }

        (string what, GuestThread? holder) = WaitGraph.Hop(sync, threads, thread);
        if (holder != null || !softEdges)
        {
            return (what, holder, true);
        }

        if (sync is KernelObject kernelObject && WaitsForever(thread) && kernelObject.Signaller is { } signaller
            && !ReferenceEquals(signaller, thread) && WaitsForever(signaller))
        {
            return (what + " (no timeout)", signaller, false);
        }

        return (what, null, false);
    }

    /// <summary>The first cycle of the wait graph, one hop per thread: "'a' 0x.. waits mutex 'm2' held by 'b' 0x..;
    /// 'b' 0x.. waits mutex 'm1' held by 'a' 0x.. (back to 'a' 0x..)" (an object without an owner names its last
    /// signaller itself: "waits eventflag f, last signalled by 'b' 0x.. (no timeout)").</summary>
    private static string? FindCycle(List<GuestThread> live, IReadOnlyList<GuestThread> threads, bool softEdges)
    {
        foreach (GuestThread start in live)
        {
            var path = new List<(GuestThread Thread, string What, GuestThread Next, bool Owned)>();
            var index = new Dictionary<GuestThread, int>();
            GuestThread? current = start;
            while (current != null && !index.ContainsKey(current))
            {
                (string what, GuestThread? next, bool owned) = Hop(current, threads, softEdges);
                if (next == null)
                {
                    break;
                }

                index[current] = path.Count;
                path.Add((current, what, next, owned));
                current = next;
            }

            if (current == null || !index.TryGetValue(current, out int first))
            {
                continue;
            }

            var sb = new StringBuilder();
            for (int i = first; i < path.Count; i++)
            {
                if (i > first)
                {
                    sb.Append("; ");
                }

                sb.Append(WaitGraph.Named(path[i].Thread)).Append(" waits ").Append(path[i].What);
                if (path[i].Owned)
                {
                    sb.Append(' ').Append(WaitGraph.Named(path[i].Next));
                }

                sb.Append(LastOp(path[i].Thread.CurrentWaitSync));
            }

            sb.Append(" (back to ").Append(WaitGraph.Named(current)).Append(')');
            return sb.ToString();
        }

        return null;
    }

    /// <summary>The waited objects of an all-waiting process, one line each: the object, its waiters (with or without a
    /// timeout) and, from the wait graph, its owner or last signaller.</summary>
    private static List<string> WaitedObjects(List<GuestThread> live, IReadOnlyList<GuestThread> threads)
    {
        var order = new List<object>();
        var waiters = new Dictionary<object, List<GuestThread>>(ReferenceEqualityComparer.Instance);
        foreach (GuestThread thread in live)
        {
            object? sync = thread.CurrentWaitSync;
            if (sync == null)
            {
                continue;
            }

            if (!waiters.TryGetValue(sync, out List<GuestThread>? list))
            {
                list = [];
                waiters[sync] = list;
                order.Add(sync);
            }

            list.Add(thread);
        }

        var lines = new List<string>();
        foreach (object sync in order)
        {
            List<GuestThread> syncWaiters = waiters[sync];
            (string what, GuestThread? holder) = WaitGraph.Hop(sync, threads, syncWaiters.Count == 1 ? syncWaiters[0] : null);
            var sb = new StringBuilder(what);
            if (holder != null)
            {
                sb.Append(' ').Append(WaitGraph.Named(holder)).Append(" (").Append(holder.ShortState()).Append(')');
            }

            sb.Append(LastOp(sync));

            sb.Append(": waited by ");
            List<GuestThread> list = waiters[sync];
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }

                GuestThread waiter = list[i];
                sb.Append(WaitGraph.Named(waiter));
                sb.Append(waiter.WaitLimitUs < 0 ? " (no timeout)" : string.Create(CultureInfo.InvariantCulture, $" (timeout {waiter.WaitLimitUs} us)"));
                if (sync is KernelObject kernelObject && ReferenceEquals(kernelObject.Signaller, waiter))
                {
                    sb.Append(" (it signalled it last itself)");
                }
            }

            lines.Add(sb.ToString());
        }

        return lines;
    }

    /// <summary>HLE calls with no wait and no core release after which a running thread is named a busy loop: a game
    /// thread waits (vblank, a flag, I/O) many times a second, a thread polling a word under a lock (lock, read,
    /// unlock, again: Metal Gear Solid 2's main inside a movie read callback) makes millions of calls and never
    /// waits.</summary>
    public const long BusyLoopCalls = 1_000_000;

    internal static bool IsBusyLoop(GuestThread thread) => !thread.BlockedInHost && thread.CallsSinceLastBlock > BusyLoopCalls;

    /// <summary>", busy loop: N HLE calls with no wait, pc=0x.., calling sceA(0x..) lr=0x.. and sceB(0x..) lr=0x..,
    /// word at 0x..: 0x..": the loop's pc, its two calls and the first word of the object the last call took.</summary>
    private static string BusyLoop(GuestThread thread)
    {
        string text = string.Create(CultureInfo.InvariantCulture, $", busy loop: {thread.CallsSinceLastBlock} HLE calls with no wait, pc=0x{thread.Core.State->R[15]:X8}");
        string calls = thread.DescribeLoopCalls();
        if (calls.Length > 0)
        {
            text += ", calling " + calls;
        }

        uint arg0 = thread.LoopLastArg0;
        if (arg0 != 0 && Memory.GuestMemory.IsPageMapped(arg0))
        {
            text += $", word at 0x{arg0:X8}: 0x{Memory.GuestMemory.R32(arg0):X8}";
        }

        return text + LoopReadText(thread);
    }

    /// <summary>", reads most: 0x..=0x.. xN, ...": the words the busy loop read most in its sample
    /// (<see cref="Cpu.LoopReads"/>) with their values now; empty before a sample ended.</summary>
    internal static string LoopReadText(GuestThread thread)
    {
        if (thread.LoopReadSample is not { Length: > 0 } words)
        {
            return "";
        }

        Func<uint, uint?> read = address => Memory.GuestMemory.IsPageMapped(address) ? Memory.GuestMemory.R32(address) : null;
        string text = ", reads most: " + Cpu.LoopReads.Describe(words, read) + Cpu.LoopReads.DescribeAround(words, read);
        if (thread.LoopOwnReadPercent >= 0)
        {
            text += string.Create(CultureInfo.InvariantCulture, $"; {thread.LoopOwnReadPercent}% of its reads in its own stack");
        }

        if (thread.LoopReadOutside is { Length: > 0 } outside)
        {
            // a frame pacing spin on the stack hides what the code around it polls: the words outside the stack
            text += "; outside its stack: " + Cpu.LoopReads.Describe(outside, read) + Cpu.LoopReads.DescribeAround(outside, read);
        }

        return text;
    }

    /// <summary>The gap since the thread's last HLE call when it runs guest code (not inside a call, not blocked in the
    /// host) for more than <see cref="LoopWithoutCallMs"/>; otherwise null.</summary>
    private static GuestThread.HleGap? LoopGap(GuestThread thread, long nowMs)
    {
        if (thread.BlockedInHost || thread.OpenHleGap(nowMs) is not { } gap || gap.Milliseconds <= LoopWithoutCallMs)
        {
            return null;
        }

        return gap;
    }

    /// <summary>The threads that wait with no timeout for an object without an owner that no thread ever signalled,
    /// while others run: "'loader' 0x.. waits with no timeout for eventflag f ..., never signalled by a thread [last op:
    /// ...]" (a wait nothing in the process is going to end).</summary>
    private static List<string> NeverSignalled(List<GuestThread> live, IReadOnlyList<GuestThread> threads)
    {
        var lines = new List<string>();
        foreach (GuestThread thread in live)
        {
            if (!WaitsForever(thread) || thread.CurrentWaitSync is not KernelObject kernelObject || kernelObject.Signaller != null)
            {
                continue;
            }

            (string what, GuestThread? holder) = WaitGraph.Hop(kernelObject, threads);
            if (holder == null)
            {
                lines.Add($"{WaitGraph.Named(thread)} waits with no timeout for {what}{LastOp(kernelObject)}");
            }
        }

        return lines;
    }

    /// <summary>"'name' 0x.. (Running in sceX)", "(Ready in guest code pc=0x...)", "(... blocked in the host)", "(Running
    /// in guest code pc=0x..., no HLE call for 5000 ms (...))".</summary>
    private static string Running(GuestThread thread, long nowMs)
    {
        string where = thread.ShortState();
        if (!where.Contains(" in ", StringComparison.Ordinal))
        {
            where += string.Create(CultureInfo.InvariantCulture, $" in guest code pc=0x{thread.Core.State->R[15]:X8}");
            if (LoopGap(thread, nowMs) is { } gap)
            {
                where += $", no HLE call for {gap}";
            }
        }

        if (IsBusyLoop(thread))
        {
            where += BusyLoop(thread);
        }
        else if (thread.LoopReadSample != null)
        {
            // a hot loop that waits every frame (FramesWithoutProgress): what it polls
            where += ", hot loop calling " + thread.DescribeLoopCalls() + LoopReadText(thread);
        }

        if (thread.BlockedInHost)
        {
            where += ", blocked in the host";
        }

        return $"{WaitGraph.Named(thread)} ({where})";
    }
}
