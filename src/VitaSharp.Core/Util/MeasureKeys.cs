using System.Globalization;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Core.Util;

/// <summary>
/// The "PERF measure keys" line (periodic summary, end of run): the state of every A/B key of this measurement build,
/// read from what the running program uses (not from the environment), so a log says which side of the comparison it is.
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

    /// <summary>The line for the running program. The ARM64 code's keys are known once its runtime exists.</summary>
    /// <param name="backend">The graphics backend, which knows where its presents went (null: none).</param>
    public static string Line(IGpuBackend? backend)
    {
        Arm64Emitter.Runtime? stubs = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 && NativeRuntime.IsCreated
            ? NativeRuntime.Instance.Arm64Stubs
            : null;
        return Format(stubs?.StaticRegs, stubs?.NativeFlags, GeometrySnapshot.VectorIndexScan, Hle.Modules.Gxm.UbReuse,
            GpuQueue.s_prefetchOnWorkerKey, Hle.HleGuestCode.ContextBindings,
            GeometrySnapshot.PageCopies, stubs == null ? null : NativeArm64Compiler.WideVfp)
            + MeasurementKeys(backend)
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
            + $", {EnvVars.MeasureGeometryOnce} {State(backend?.GeometryOnce ?? false)}{Asked(EnvVars.MeasureGeometryOnce)}"
            + $", {EnvVars.AndroidSurfaceSize} {SurfaceSize ?? "the window's own"}{Asked(EnvVars.AndroidSurfaceSize)}"
            + $", {EnvVars.MeasureResScale} {scale}{Asked(EnvVars.MeasureResScale)}";
    }

    private static string Asked(string key)
    {
        string? value = Environment.GetEnvironmentVariable(key)?.Trim();
        return string.IsNullOrEmpty(value) ? "" : $" (asked {value})";
    }

    /// <summary>The text of <see cref="Line"/>; null: the ARM64 code is not running (another host, or not yet).</summary>
    internal static string Format(bool? staticRegisters, bool? nativeFlags, bool vectorIndexScan, bool uniformReuse,
        bool prefetchOnWorker, bool guestBindings, bool heldPages, bool? wideVfp) =>
        $"PERF measure keys: {EnvVars.JitSra} {State(staticRegisters)}, {EnvVars.JitNativeFlags} {State(nativeFlags)}, "
        + $"{EnvVars.GxmIndexScan} {State(vectorIndexScan)}, {EnvVars.UbReuse} {State(uniformReuse)}, "
        + $"{EnvVars.GpuPrefetch} {State(prefetchOnWorker)}, {EnvVars.GxmGuestBindings} {State(guestBindings)}, "
        + $"{EnvVars.GxmHeldPages} {State(heldPages)}, {EnvVars.JitVfp64} {State(wideVfp)}";

    private static string State(bool? on) => on switch
    {
        true => "on",
        false => "off",
        null => "no ARM64 code",
    };
}
