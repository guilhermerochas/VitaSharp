namespace VitaSharp.Core.Cpu.Native;

public sealed unsafe partial class Arm64Emitter
{
    /// <summary>
    /// Guest flags in the host flags (<see cref="Util.EnvVars.JitNativeFlags"/>=1, off by default), for runtimes built with
    /// it (<see cref="Runtime.NativeFlags"/>, pinned counters only); tests may change it before building a runtime.
    /// </summary>
    public static bool NativeFlags = Environment.GetEnvironmentVariable(Util.EnvVars.JitNativeFlags) == "1";

    /// <summary>Whether an ARM64 instruction of this emitter sets NZCV: ADDS, SUBS, ANDS, BICS, ADCS, SBCS, CCMP, FCMP. The
    /// MSR of a whole guest NZCV is not counted: only the moves of this file emit it.</summary>
    public static bool WritesHostFlags(uint word) =>
        (word & 0x3F000000) is 0x31000000 or 0x2B000000
        || (word & 0x7F000000) == 0x6A000000
        || (word & 0x7F800000) == 0x72000000
        || (word & 0x3FE00000) is 0x3A000000 or 0x3A400000
        || (word & 0xFF20FC07) == 0x1E202000;

    /// <summary>Whether an ARM64 instruction is a CSET (what a flag costs when it has to be a value).</summary>
    public static bool IsCset(uint word) => (word & 0x7FFF0FE0) == 0x1A9F07E0;
}
