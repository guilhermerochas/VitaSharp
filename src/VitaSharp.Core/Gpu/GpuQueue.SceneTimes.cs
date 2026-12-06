using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// How long each process keeps its scenes open and who waits for whom on the shared GPU (the PERF scenes per process
/// line of the periodic report, the session summary and a capture's context.txt). On the Vita every process has its own
/// GXM context and the GPU interleaves their scenes; the system overlay (the shell's on-screen keyboard, notifications)
/// renders in its own process over the application's plane. A process whose frame rate falls while another one shares
/// the GPU shows here whether its scenes stay open long (the guest itself), wait on the worker (held draws released by
/// the gate timeout instead of the scene's end), or whether its threads wait for the GPU.
/// </summary>
public sealed partial class GpuQueue
{
    /// <summary>One process's scene counters. Written by its own submitting threads (guest side) and the worker.</summary>
    internal sealed class ProcessSceneTimes
    {
        public long Scenes;
        public long GuestOpenTicks;
        public long GuestOpenMaxTicks;
        public long GuestOpenSince;
        public long WorkerScenes;
        public long WorkerOpenTicks;
        public long WorkerOpenMaxTicks;
        public long WorkerOpenSince;
        public long HeldTicks;
        public long HeldLanes;
        public long GateTimeouts;
        public long GateWaitedReleases;
        public long DisplayHeldTicks;
        public long DisplayHolds;
        public long DisplayEntries;
        public long DisplayEntryWaitTicks;
        public long DisplayPendingMax;
        public long DisplayPendingLimit;
        public long DisplayCallbackWaits;
        public long DisplayCallbackWaitTicks;
        public long GpuWaitTicks;
        public long GpuWaits;
    }

    /// <summary>Per process id (0: host work and a scene begun before a second process shared the GPU).</summary>
    private static readonly ConcurrentDictionary<int, ProcessSceneTimes> s_sceneTimes = new();

    internal static ProcessSceneTimes SceneTimesOf(int pid) => s_sceneTimes.GetOrAdd(pid, static _ => new ProcessSceneTimes());

    private static void AddMax(ref long max, long value)
    {
        for (long current = Volatile.Read(ref max); value > current; current = Volatile.Read(ref max))
        {
            if (Interlocked.CompareExchange(ref max, value, current) == current)
            {
                break;
            }
        }
    }

    /// <summary>Submitting thread: a scene of the current process opened or closed (guest side).</summary>
    private static void CountSubmittedScene(GpuCommand cmd, int pid)
    {
        if (pid == 0 || cmd is not (BeginSceneCommand or EndSceneCommand))
        {
            return;
        }

        ProcessSceneTimes times = SceneTimesOf(pid);
        long now = Stopwatch.GetTimestamp();
        if (cmd is BeginSceneCommand)
        {
            Volatile.Write(ref times.GuestOpenSince, now);
            return;
        }

        long since = Interlocked.Exchange(ref times.GuestOpenSince, 0);
        if (since == 0)
        {
            return;
        }

        Interlocked.Increment(ref times.Scenes);
        Interlocked.Add(ref times.GuestOpenTicks, now - since);
        AddMax(ref times.GuestOpenMaxTicks, now - since);
    }

    /// <summary>GPU worker: a scene's BeginScene or EndScene executed.</summary>
    private static void CountExecutedScene(GpuCommand cmd)
    {
        if (cmd.Pid == 0 || cmd is not (BeginSceneCommand or EndSceneCommand))
        {
            return;
        }

        ProcessSceneTimes times = SceneTimesOf(cmd.Pid);
        long now = Stopwatch.GetTimestamp();
        if (cmd is BeginSceneCommand)
        {
            Volatile.Write(ref times.WorkerOpenSince, now);
            return;
        }

        long since = Interlocked.Exchange(ref times.WorkerOpenSince, 0);
        if (since == 0)
        {
            return;
        }

        Interlocked.Increment(ref times.WorkerScenes);
        Interlocked.Add(ref times.WorkerOpenTicks, now - since);
        AddMax(ref times.WorkerOpenMaxTicks, now - since);
    }

    /// <summary>GPU worker: a process's held lane drained after <paramref name="ticks"/>.</summary>
    private static void CountHeldLane(int pid, long ticks)
    {
        ProcessSceneTimes times = SceneTimesOf(pid);
        Interlocked.Increment(ref times.HeldLanes);
        Interlocked.Add(ref times.HeldTicks, ticks);
    }

    /// <summary>GPU worker: a process's next scene waited <paramref name="ticks"/> for the display to release its buffer,
    /// with the other processes' commands running.</summary>
    private static void CountDisplayHeld(int pid, long ticks)
    {
        ProcessSceneTimes times = SceneTimesOf(pid);
        Interlocked.Increment(ref times.DisplayHolds);
        Interlocked.Add(ref times.DisplayHeldTicks, ticks);
    }

    /// <summary>The display queue of process <paramref name="pid"/> took an entry and waited <paramref name="ticks"/> for
    /// its frame to finish rendering: the process's frame pace, and whether the GPU delays its flips.</summary>
    public static void CountDisplayEntry(int pid, long ticks)
    {
        if (pid == 0)
        {
            return;
        }

        ProcessSceneTimes times = SceneTimesOf(pid);
        Interlocked.Increment(ref times.DisplayEntries);
        Interlocked.Add(ref times.DisplayEntryWaitTicks, ticks);
    }

    /// <summary>A display callback of process <paramref name="pid"/> returned: <paramref name="pending"/> entries were
    /// queued or flipping until then, of the <paramref name="limit"/> the process asked for.</summary>
    public static void CountDisplayPending(int pid, int pending, int limit)
    {
        if (pid == 0)
        {
            return;
        }

        ProcessSceneTimes times = SceneTimesOf(pid);
        AddMax(ref times.DisplayPendingMax, pending);
        Volatile.Write(ref times.DisplayPendingLimit, limit);
    }

    /// <summary>An entry of process <paramref name="pid"/> waited <paramref name="ticks"/> in sceGxmDisplayQueueAddEntry for
    /// the callback of the entry before it to return (a displayQueueMaxPendingCount of 1, as libgxm does).</summary>
    public static void CountDisplayCallbackWait(int pid, long ticks)
    {
        if (pid == 0)
        {
            return;
        }

        ProcessSceneTimes times = SceneTimesOf(pid);
        Interlocked.Increment(ref times.DisplayCallbackWaits);
        Interlocked.Add(ref times.DisplayCallbackWaitTicks, ticks);
    }

    /// <summary>GPU worker: a held draw ran before its scene ended (<paramref name="timedOut"/>: the gate timeout,
    /// else a guest of its process waited for it).</summary>
    private static void CountEarlyGate(int pid, bool timedOut)
    {
        ProcessSceneTimes times = SceneTimesOf(pid);
        if (timedOut)
        {
            Interlocked.Increment(ref times.GateTimeouts);
        }
        else
        {
            Interlocked.Increment(ref times.GateWaitedReleases);
        }
    }

    /// <summary>A guest thread of <paramref name="pid"/> waited <paramref name="ticks"/> for the GPU.</summary>
    private static void CountProcessGpuWait(int pid, long ticks)
    {
        if (pid == 0)
        {
            return;
        }

        ProcessSceneTimes times = SceneTimesOf(pid);
        Interlocked.Increment(ref times.GpuWaits);
        Interlocked.Add(ref times.GpuWaitTicks, ticks);
    }

    /// <summary>Prefix of the PERF scenes per process line.</summary>
    public const string SceneTimesPrefix = "PERF scenes per process";

    /// <summary>
    /// The PERF scenes per process line: for every process that opened a scene, its scenes (per presented frame), how
    /// long they stayed open by the guest (BeginScene to EndScene submitted) and on the GPU worker (executed), the time
    /// its draws were held for their scene's end (ms per frame) with the gate timeouts and guest waits that released
    /// them early, its display queue's entries (the process's own frame pace) and how long each waited for its frame to
    /// render, the time its scenes waited for the display to release their buffer, and its threads' waits for the GPU. Null when no process opened a scene.
    /// <paramref name="processName"/> names a process id (null: the id alone).
    /// </summary>
    public static string? SceneTimesReport(long frames, Func<int, string?>? processName = null)
    {
        if (s_sceneTimes.IsEmpty)
        {
            return null;
        }

        frames = Math.Max(1, frames);
        double tickMs = 1000.0 / Stopwatch.Frequency;
        var line = new StringBuilder(SceneTimesPrefix);
        line.Append(" (ms per scene; ms/frame):");
        int[] pids = s_sceneTimes.Keys.ToArray();
        Array.Sort(pids);
        bool any = false;
        foreach (int pid in pids)
        {
            ProcessSceneTimes times = s_sceneTimes[pid];
            long scenes = Interlocked.Read(ref times.Scenes);
            long workerScenes = Interlocked.Read(ref times.WorkerScenes);
            long gpuWaits = Interlocked.Read(ref times.GpuWaits);
            if (scenes + workerScenes + gpuWaits == 0)
            {
                continue;
            }

            any = true;
            string name = processName?.Invoke(pid) is { Length: > 0 } n ? $" {n}" : "";
            line.Append(CultureInfo.InvariantCulture, $" pid 0x{pid:X}{name}: {scenes} scenes ({scenes / (double)frames:F2}/frame)");
            line.Append(CultureInfo.InvariantCulture, $", open by the guest avg {Interlocked.Read(ref times.GuestOpenTicks) * tickMs / Math.Max(1, scenes):F2} max {Interlocked.Read(ref times.GuestOpenMaxTicks) * tickMs:F1}");
            line.Append(CultureInfo.InvariantCulture, $", on the worker avg {Interlocked.Read(ref times.WorkerOpenTicks) * tickMs / Math.Max(1, workerScenes):F2} max {Interlocked.Read(ref times.WorkerOpenMaxTicks) * tickMs:F1}");
            line.Append(CultureInfo.InvariantCulture, $"; draws held {Interlocked.Read(ref times.HeldTicks) * tickMs / frames:F2} ms/frame ({Interlocked.Read(ref times.HeldLanes)} times, {Interlocked.Read(ref times.GateTimeouts)} released by the gate timeout, {Interlocked.Read(ref times.GateWaitedReleases)} by a guest wait)");
            long displayEntries = Interlocked.Read(ref times.DisplayEntries);
            line.Append(CultureInfo.InvariantCulture, $"; display queue {displayEntries} entries ({displayEntries / (double)frames:F2}/frame), {Interlocked.Read(ref times.DisplayEntryWaitTicks) * tickMs / Math.Max(1, displayEntries):F2} ms each for the frame to render, at most {Interlocked.Read(ref times.DisplayPendingMax)} pending of {Interlocked.Read(ref times.DisplayPendingLimit)}; {Interlocked.Read(ref times.DisplayCallbackWaits)} waited for an earlier callback ({Interlocked.Read(ref times.DisplayCallbackWaitTicks) * tickMs / Math.Max(1, Interlocked.Read(ref times.DisplayCallbackWaits)):F2} ms each); scenes waited for the display {Interlocked.Read(ref times.DisplayHeldTicks) * tickMs / frames:F2} ms/frame ({Interlocked.Read(ref times.DisplayHolds)})");
            line.Append(CultureInfo.InvariantCulture, $"; GPU waits {Interlocked.Read(ref times.GpuWaitTicks) * tickMs / frames:F2} ms/frame ({gpuWaits});");
        }

        return any ? line.ToString() : null;
    }

    /// <summary>The same line for a running emulator: processes named by their title.</summary>
    public static string? SceneTimesReport(Emulator emu, long frames) => SceneTimesReport(frames, pid =>
    {
        foreach (Emulator process in emu.Vita.Processes)
        {
            if (process.Pid == pid)
            {
                return process.TitleId.Length > 0 ? process.TitleId : null;
            }
        }

        return null;
    });

    /// <summary>Tests: forget the counters of <paramref name="pid"/>.</summary>
    internal static void ResetSceneTimes(int pid) => s_sceneTimes.TryRemove(pid, out _);
}
