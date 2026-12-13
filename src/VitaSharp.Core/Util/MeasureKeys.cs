using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Core.Util;

/// <summary>
/// The "PERF measure keys" line (periodic summary, end of run): the state of every A/B key of this measurement build,
/// read from what the running program uses (not from the environment), so a log says which side of the comparison it is.
/// </summary>
internal static class MeasureKeys
{
    /// <summary>The line for the running program. The ARM64 code's keys are known once its runtime exists.</summary>
    public static string Line()
    {
        Arm64Emitter.Runtime? stubs = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 && NativeRuntime.IsCreated
            ? NativeRuntime.Instance.Arm64Stubs
            : null;
        return Format(stubs?.StaticRegs, stubs?.NativeFlags, GeometrySnapshot.VectorIndexScan, Hle.Modules.Gxm.UbReuse,
            GpuQueue.s_prefetchOnWorkerKey, Hle.HleGuestCode.ContextBindings,
            GeometrySnapshot.PageCopies, stubs == null ? null : NativeArm64Compiler.WideVfp);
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
