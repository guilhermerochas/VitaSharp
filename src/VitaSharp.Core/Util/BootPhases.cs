using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Util;

/// <summary>
/// Where the time from the launch to the first frame went, by kind of work (the "PERF boot phases" log line and the F8
/// capture's log): the guest threads' generated code and HLE calls, the ARM code compiled on the guest threads and in
/// the background, the file reads (bytes, host ms and the storage model's wait, and the largest files), the files the
/// title wrote (a first boot that fills the title's own caches costs guest cycles the next ones do not), the shaders and
/// pipelines, the guest's waits on the GPU and the garbage collections. The boot steps themselves (firmware, game,
/// shader cache, code precompilation, the game's own start) are the "Startup split" line of <see cref="StartupMeter"/>;
/// this line splits the same span by what the host did. Counters run all the time; only the per-file table is kept
/// while the boot lasts (one dictionary update per guest read until the first frame).
/// </summary>
public static class BootPhases
{
    /// <summary>The files listed in the line: the largest ones read during the boot.</summary>
    public const int FilesListed = 5;

    /// <summary>The HLE functions listed in the line: those that charged the most guest cycles.</summary>
    public const int FunctionsListed = 6;

    private sealed class FileTally
    {
        public long Bytes;
        public long Ticks;
        public long Reads;
    }

    private static readonly ConcurrentDictionary<string, FileTally> s_files = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> s_written = new(StringComparer.Ordinal);
    private static readonly long[] s_ledgerAtBegin = new long[(int)FrameLedger.Cat.Count];
    private static long s_deviceTicksAtBegin;
    private static long s_beginTicks;
    private static TimeSpan s_processCpuAtBegin;
    private static volatile bool s_recording;
    private static int s_described;

    private static volatile string? s_lastLine;

    /// <summary>The session's line once its first frame was presented, null before: the F8 capture writes it in
    /// context.txt (Capture/CaptureContext.cs).</summary>
    public static string? LastLine => s_lastLine;

    /// <summary>True from <see cref="Begin"/> to the first frame: the file reads are tallied per file.</summary>
    public static bool Recording => s_recording;

    /// <summary>A session starts: the counters are taken as the zero of its boot.</summary>
    public static void Begin()
    {
        for (int i = 0; i < s_ledgerAtBegin.Length; i++)
        {
            s_ledgerAtBegin[i] = FrameLedger.Total((FrameLedger.Cat)i);
        }

        s_deviceTicksAtBegin = Interlocked.Read(ref IoTiming.DeviceTicks);
        s_beginTicks = Stopwatch.GetTimestamp();
        s_processCpuAtBegin = ProcessCpu();
        s_files.Clear();
        s_written.Clear();
        s_lastLine = null;
        Volatile.Write(ref s_described, 0);
        s_recording = true;
    }

    /// <summary>A guest file read of <paramref name="bytes"/> that took <paramref name="ticks"/> of host time (the
    /// read itself, not the storage model's wait).</summary>
    public static void FileRead(string path, long bytes, long ticks)
    {
        if (!s_recording || bytes <= 0)
        {
            return;
        }

        FileTally tally = s_files.GetOrAdd(path, static _ => new FileTally());
        Interlocked.Add(ref tally.Bytes, bytes);
        Interlocked.Add(ref tally.Ticks, ticks);
        Interlocked.Increment(ref tally.Reads);
    }

    /// <summary>A guest write of <paramref name="bytes"/> to a file.</summary>
    public static void FileWritten(string path, long bytes)
    {
        if (!s_recording || bytes <= 0)
        {
            return;
        }

        s_written.AddOrUpdate(path, static (_, added) => added, static (_, total, added) => total + added, bytes);
    }

    /// <summary>What the guest threads of the process that presented did up to its first frame.</summary>
    public readonly record struct GuestThreadTime(string Name, long GeneratedCodeTicks, long HleTicks, long CompileTicks,
        long GuestCycles = 0, long ChargedCycles = 0);

    /// <summary>An HLE function's calls and the guest cycles they charged to the emulated CPU (its pacing).</summary>
    public readonly record struct HleCharge(string Name, long Calls, long ChargedCycles);

    /// <summary>
    /// The line at the first frame (null after the first call of the session): <paramref name="threads"/> are the
    /// guest threads of the process that presented.
    /// </summary>
    public static string? TakeLine(IEnumerable<GuestThreadTime> threads, IEnumerable<HleCharge> charges)
    {
        if (Interlocked.Exchange(ref s_described, 1) != 0)
        {
            return null;
        }

        s_recording = false;
        long[] ledger = new long[s_ledgerAtBegin.Length];
        for (int i = 0; i < ledger.Length; i++)
        {
            ledger[i] = FrameLedger.Total((FrameLedger.Cat)i) - s_ledgerAtBegin[i];
        }

        var files = s_files.Select(kv => (kv.Key, kv.Value.Bytes, kv.Value.Ticks, kv.Value.Reads)).ToList();
        long deviceTicks = Interlocked.Read(ref IoTiming.DeviceTicks) - s_deviceTicksAtBegin;
        double processCpuSeconds = (ProcessCpu() - s_processCpuAtBegin).TotalSeconds;
        string line = Format(Stopwatch.GetTimestamp() - s_beginTicks, ledger, files, deviceTicks, threads.ToList(), charges.ToList(),
            processCpuSeconds, Cpu.CpuCore.InstructionsPerSecond, Stopwatch.Frequency, s_written.ToArray());
        s_lastLine = line;
        return line;
    }

    /// <summary>The line from its numbers (pure: the unit tests format known counters).</summary>
    public static string Format(long elapsedTicks, long[] ledger, IReadOnlyList<(string Path, long Bytes, long Ticks, long Reads)> files,
        long deviceTicks, IReadOnlyList<GuestThreadTime> threads, IReadOnlyList<HleCharge> charges, double processCpuSeconds,
        long clockHz, long frequency, IReadOnlyList<KeyValuePair<string, long>>? written = null)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        double s = 1.0 / frequency;
        var sb = new StringBuilder();
        sb.Append(inv, $"PERF boot phases (launch to the first frame {elapsedTicks * s:F2} s, process CPU {processCpuSeconds:F1} s): ");

        long generated = 0;
        long hle = 0;
        long compile = 0;
        foreach (GuestThreadTime t in threads)
        {
            generated += t.GeneratedCodeTicks;
            hle += t.HleTicks;
            compile += t.CompileTicks;
        }

        long guestCycles = 0;
        long chargedCycles = 0;
        foreach (GuestThreadTime t in threads)
        {
            guestCycles += t.GuestCycles;
            chargedCycles += t.ChargedCycles;
        }

        // the emulated CPU: the guest is paced to its clock, so its cycles are a floor on the time whatever the host
        string clock = clockHz > 0 ? $"{clockHz / 1e6:F0} MHz" : "unpaced";
        double hz = clockHz > 0 ? clockHz : double.PositiveInfinity;
        sb.Append(inv, $"emulated CPU ({clock}) {guestCycles / 1e9:F2} G cycles of guest code ({guestCycles / hz:F2} s) + {chargedCycles / 1e9:F2} G charged by HLE calls ({chargedCycles / hz:F2} s)");
        AppendCharges(sb, charges, hz, inv);
        sb.Append(inv, $"; host: guest generated code {generated * s:F2} s, HLE calls from it {hle * s:F2} s (waits included), ");
        sb.Append(inv, $"ARM code compiled on the guest threads {compile * s:F2} s, in the background {ledger[(int)FrameLedger.Cat.JitCompile] * s:F2} s");
        sb.Append("; busiest threads ");
        string sep = "";
        foreach (GuestThreadTime t in threads.OrderByDescending(x => x.GeneratedCodeTicks + x.HleTicks + x.CompileTicks).Take(3))
        {
            sb.Append(inv, $"{sep}{t.Name} {t.GeneratedCodeTicks * s:F2}/{t.HleTicks * s:F2}/{t.CompileTicks * s:F2} s");
            sep = ", ";
        }

        long bytes = 0;
        long ioTicks = 0;
        long reads = 0;
        foreach ((string _, long b, long ticks, long n) in files)
        {
            bytes += b;
            ioTicks += ticks;
            reads += n;
        }

        sb.Append(inv, $" (code/HLE/compile); file reads {bytes / 1048576.0:F1} MB in {reads} reads, {files.Count} files, host {ioTicks * 1000.0 * s:F0} ms, storage model wait {deviceTicks * s:F2} s");
        sep = "; largest ";
        foreach ((string path, long b, long ticks, long n) in files.OrderByDescending(x => x.Bytes).Take(FilesListed))
        {
            sb.Append(inv, $"{sep}{path} {b / 1048576.0:F2} MB {n} reads {ticks * 1000.0 * s:F0} ms");
            sep = ", ";
        }

        AppendWritten(sb, written ?? [], inv);
        long shaders = ledger[(int)FrameLedger.Cat.ShaderTranslate] + ledger[(int)FrameLedger.Cat.ShaderCompile] + ledger[(int)FrameLedger.Cat.ShaderPackLoad];
        long translate = ledger[(int)FrameLedger.Cat.BgShaderTranslate];
        long shaderc = ledger[(int)FrameLedger.Cat.BgShaderCompile];
        sb.Append(inv, $"; shaders on the GPU thread {shaders * s:F2} s, pipelines {ledger[(int)FrameLedger.Cat.PipelineCreate] * s:F2} s, GPU thread waiting for a shader {ledger[(int)FrameLedger.Cat.ShaderWait] * s:F2} s, background shaders {(translate + shaderc) * s:F2} s (translation {translate * s:F2} s, shaderc {shaderc * s:F2} s) and pipelines {ledger[(int)FrameLedger.Cat.BgPipeline] * s:F2} s");
        sb.Append(inv, $"; guest waits on the GPU {ledger[(int)FrameLedger.Cat.GuestGpuWait] * s:F2} s; texture uploads {ledger[(int)FrameLedger.Cat.TextureUpload] * s:F2} s");
        return sb.ToString();
    }

    /// <summary>The HLE functions that charged the most guest cycles (calls, cycles, seconds of the emulated clock).</summary>
    private static void AppendCharges(StringBuilder sb, IReadOnlyList<HleCharge> charges, double hz, CultureInfo inv)
    {
        string sep = ", most charged by ";
        foreach (HleCharge c in charges.Where(x => x.ChargedCycles > 0).OrderByDescending(x => x.ChargedCycles).Take(FunctionsListed))
        {
            sb.Append(inv, $"{sep}{c.Name} {c.Calls} calls {c.ChargedCycles / 1e6:F0} M ({c.ChargedCycles / hz:F2} s)");
            sep = ", ";
        }
    }

    /// <summary>The files the title wrote before its first frame: what a first boot leaves for the next ones.</summary>
    private static void AppendWritten(StringBuilder sb, IReadOnlyList<KeyValuePair<string, long>> written, CultureInfo inv)
    {
        sb.Append(inv, $"; files written {written.Count} ({written.Sum(x => x.Value) / 1024.0:F1} KB)");
        string sep = ", largest ";
        foreach (KeyValuePair<string, long> file in written.OrderByDescending(x => x.Value).Take(FilesListed))
        {
            sb.Append(inv, $"{sep}{file.Key} {file.Value / 1024.0:F1} KB");
            sep = ", ";
        }
    }

    private static TimeSpan ProcessCpu()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return self.TotalProcessorTime;
        }
        catch (PlatformNotSupportedException)
        {
            return TimeSpan.Zero;
        }
    }
}
