using System.Globalization;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Core.Util;

/// <summary>
/// The "PERF measure keys" line (periodic summary, end of run): the state of the measurement keys and of the ones
/// that turn off what Android has on by default, read from what the running program uses (not from the environment), so a log says which side of the comparison it is.
/// </summary>
public static class MeasureKeys
{
    private static volatile string? s_surfaceSize;

    /// <summary>The size the Android activity gave the game surface's buffers; null: the window's own.</summary>
    public static string? SurfaceSize
    {
        get => s_surfaceSize;
        set => s_surfaceSize = value;
    }

    /// <summary>The line for the running program.</summary>
    /// <param name="backend">The graphics backend, which knows where its presents went (null: none).</param>
    public static string Line(IGpuBackend? backend)
    {
        return Format(GcPacer.ThresholdInEffectKb)
            + MeasurementKeys(backend)
            + WorkerKeys()
            + CodeKeys()
            + BatchKeys()
            + $", {EnvVars.SchedMinHold} {State(Kernel.Scheduler.MinHold)}"
            + HostThreadKeys(backend?.PresentPath, GpuSubmitterThread.Changed != null, Kernel.Scheduler.StarvedPick, Kernel.Scheduler.CoreAffinity);
    }

    /// <summary>The keys of the host's threads, after <see cref="Format"/>: what is in effect (a present queue asked for on
    /// a device with none to spare is the worker), then the value asked for when there is one.</summary>
    private static string HostThreadKeys(string? presentPath, bool recorderOnFastCores, bool starvedPick, bool affinityMasks)
    {
        // Scheduler.StarvedRuleApplies: with the masks on the rule never acts
        string starved = !starvedPick ? "off" : affinityMasks ? "off: the affinity masks are on" : "on";
        return $", {EnvVars.PresentThread} {presentPath ?? "no present yet"}{Asked(EnvVars.PresentThread)}"
            + $", {EnvVars.AndroidGxmThread} {(recorderOnFastCores ? "big" : "off")}{Asked(EnvVars.AndroidGxmThread)}"
            + $", {EnvVars.SchedStarvedPick} {starved}{Asked(EnvVars.SchedStarvedPick)}";
    }

    /// <summary>The keys of a measurement run, as <see cref="HostThreadKeys"/>: the internal resolution is the renderer's
    /// own, so one chosen in the menu later shows next to the one asked for.</summary>
    private static string MeasurementKeys(IGpuBackend? backend)
    {
        string scale = backend == null ? "no renderer" : string.Create(CultureInfo.InvariantCulture, $"{backend.InternalScale:0.##}x");
        return $", {EnvVars.PresentPrerotate} {backend?.PresentTurn ?? "no window"}{Asked(EnvVars.PresentPrerotate)}"
            + $", {EnvVars.AndroidSurfaceSize} {SurfaceSize ?? "the window's own"}{Asked(EnvVars.AndroidSurfaceSize)}"
            + $", {EnvVars.MeasureResScale} {scale}{Asked(EnvVars.MeasureResScale)}";
    }

    /// <summary>The keys of the GPU worker's work for each draw.</summary>
    private static string WorkerKeys() =>
        $", {EnvVars.PrefetchSettled} {State(GpuQueue.s_skipSettledKey)}"
            + $", {EnvVars.IndexRangeCarry} {State(GeometrySnapshot.CarryIndexRanges)}"
            + $", {EnvVars.IndexRangeMemo} {State(GeometrySnapshot.RememberIndexRanges)}"
            + $", {EnvVars.TexhashStats} {State(TextureCheckStats.Enabled)}";

    /// <summary>The keys of the ARM64 code, known once its runtime exists.</summary>
    private static string CodeKeys()
    {
        bool running = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 && NativeRuntime.IsCreated;
        return $", {EnvVars.JitHotCode} {(running ? State(NativeRuntime.HotCode) : "no ARM64 code")}"
            + $", {EnvVars.JitCodeStore} {(running ? State(Cpu.CodeStore.Enabled) : "no ARM64 code")}"
            + $", {EnvVars.JitFaultMarks} {(running ? State(Arm64Emitter.GroupFaultMarks) : "no ARM64 code")}";
    }

    /// <summary>The keys of the CPU work that act on every system: the old behaviour next to the new one in a
    /// build.</summary>
    private static string BatchKeys() =>
        $", {EnvVars.IdleSavings} {State(IdleSavings.Enabled)}"
            + $", {EnvVars.JitGameFirst} {State(Cpu.CodeCache.GameFirst)}"
            + $", {EnvVars.PrecompileListedOnly} {State(Cpu.CodePrecompiler.ListedOnly)}"
            + $", {EnvVars.StateWarmup} {State(Cpu.StateWarmup.Enabled)}"
            + $", {EnvVars.ThreadSpaces} {State(Memory.ThreadSpaces.Enabled)}";

    private static string State(bool on) => on ? "on" : "off";

    private static string Asked(string key)
    {
        string? value = Environment.GetEnvironmentVariable(key)?.Trim();
        return string.IsNullOrEmpty(value) ? "" : $" (asked {value})";
    }

    /// <summary>The start of <see cref="Line"/>: the collections at the frame boundary.</summary>
    internal static string Format(long gcPaceKb) =>
        $"PERF measure keys: {EnvVars.GcPace} {(gcPaceKb > 0 ? $"{gcPaceKb} KB" : "off")}";
}
