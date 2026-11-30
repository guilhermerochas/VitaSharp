using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// The x64 instruction sets the native backend may put in the code it generates (<see cref="X64Emitter"/>).
/// <para><c>Avx2.IsSupported</c> and the other <c>IsSupported</c> checks answer for the code the .NET compiler produced,
/// not for the CPU: under the JIT (dev builds, tests) they follow the CPU, but in the Native AOT packages the
/// ahead-of-time compiler fixes them to its target instruction set, which by default is x86-64-v2 (up to SSE4.2).
/// Measured on the reference PC (i5-11300H, 29/11/2026): a Native AOT build answers Avx/Avx2/Fma/Bmi2/Lzcnt/Avx512F
/// = false while CPUID reports all of them, so the AOT package's emitter left out AVX2 variable shifts, FMA, F16C and
/// LZCNT. Our generated code does not depend on that target, so in ahead-of-time compiled code the features come from
/// CPUID and XGETBV (the OS saves the AVX/AVX-512 register state), the check the .NET runtime itself makes at start
/// (and Dynarmic's <c>HostFeature</c> detection through Xbyak's CPUID wrapper).</para>
/// <para>Under the JIT the runtime's answer is kept, so <c>DOTNET_EnableAVX2=0</c> and similar knobs still turn a
/// feature off for an A/B; <c>VITASHARP_HOST_ISA=runtime</c> uses the runtime's answer in Native AOT too (the
/// behaviour before this detection).</para>
/// </summary>
public static unsafe class HostCpuFeatures
{
    /// <summary>One set of x64 features (bit per instruction set).</summary>
    [Flags]
    public enum Isa
    {
        None = 0,
        Sse41 = 1 << 0,
        Ssse3 = 1 << 1,
        Sse42 = 1 << 2,
        Avx = 1 << 3,
        Avx2 = 1 << 4,
        Fma = 1 << 5,
        F16c = 1 << 6,
        Lzcnt = 1 << 7,
        Bmi1 = 1 << 8,
        Bmi2 = 1 << 9,
        Avx512F = 1 << 10,
        Avx512Bw = 1 << 11,
        Avx512Dq = 1 << 12,
        Avx512Vl = 1 << 13,
    }

    /// <summary>The features the generated code may use on this host.</summary>
    public static readonly Isa Features;

    /// <summary>Where <see cref="Features"/> came from: "runtime" (the .NET runtime's IsSupported), "runtime
    /// (VITASHARP_HOST_ISA=runtime)" when the variable turned the detection off in ahead-of-time code, or "cpuid".</summary>
    public static readonly string Source;

    public static bool Has(Isa isa) => (Features & isa) == isa;

    static HostCpuFeatures()
    {
        Isa runtime = RuntimeSupported();
        bool forcedRuntime = Environment.GetEnvironmentVariable(Util.EnvVars.HostIsa) is "runtime";
        bool useRuntime = RuntimeFeature.IsDynamicCodeCompiled || forcedRuntime;
        Isa cpuid = useRuntime ? Isa.None : Detect();
        Features = Resolve(RuntimeFeature.IsDynamicCodeCompiled, runtime, cpuid, useRuntime);
        Source = SourceName(RuntimeFeature.IsDynamicCodeCompiled, forcedRuntime, cpuid);
    }

    /// <summary>The <see cref="Source"/> text: under the JIT the runtime always answers; in ahead-of-time code
    /// VITASHARP_HOST_ISA=runtime (an A/B of the behaviour before the detection) is named, so a log or an F8 capture
    /// tells that run apart from a CPU without CPUID answers.</summary>
    public static string SourceName(bool dynamicCode, bool forcedRuntime, Isa cpuid)
    {
        if (dynamicCode)
        {
            return "runtime";
        }

        if (forcedRuntime)
        {
            return $"runtime ({Util.EnvVars.HostIsa}=runtime)";
        }

        return cpuid == Isa.None ? "runtime" : "cpuid";
    }

    /// <summary>
    /// The features to use: the runtime's answer under the JIT (it follows the CPU and the DOTNET_Enable* knobs) or when
    /// <paramref name="forceRuntime"/>; in ahead-of-time compiled code the runtime's answer plus what CPUID/XGETBV
    /// report (the AOT answer only knows the compile-time target).
    /// </summary>
    public static Isa Resolve(bool dynamicCode, Isa runtime, Isa cpuid, bool forceRuntime = false) =>
        dynamicCode || forceRuntime ? runtime : runtime | cpuid;

    /// <summary>What <c>IsSupported</c> says for each feature (the compile-time target in Native AOT).</summary>
    public static Isa RuntimeSupported()
    {
        Isa isa = Isa.None;
        isa |= Sse41.IsSupported ? Isa.Sse41 : Isa.None;
        isa |= Ssse3.IsSupported ? Isa.Ssse3 : Isa.None;
        isa |= Sse42.IsSupported ? Isa.Sse42 : Isa.None;
        isa |= Avx.IsSupported ? Isa.Avx : Isa.None;
        isa |= Avx2.IsSupported ? Isa.Avx2 : Isa.None;
        isa |= Fma.IsSupported ? Isa.Fma : Isa.None;
        // F16C has no .NET class: CPUID on top of AVX (it uses the VEX encoding)
        isa |= Avx.IsSupported && X86Base.IsSupported && (X86Base.CpuId(1, 0).Ecx & (1 << 29)) != 0 ? Isa.F16c : Isa.None;
        isa |= Lzcnt.IsSupported ? Isa.Lzcnt : Isa.None;
        isa |= Bmi1.IsSupported ? Isa.Bmi1 : Isa.None;
        isa |= Bmi2.IsSupported ? Isa.Bmi2 : Isa.None;
        isa |= Avx512F.IsSupported ? Isa.Avx512F : Isa.None;
        isa |= Avx512BW.IsSupported ? Isa.Avx512Bw : Isa.None;
        isa |= Avx512DQ.IsSupported ? Isa.Avx512Dq : Isa.None;
        isa |= Avx512F.VL.IsSupported ? Isa.Avx512Vl : Isa.None;
        return isa;
    }

    /// <summary>The features from CPUID and XGETBV (none when not on x64). The AVX family needs the OS to save the
    /// YMM state (XCR0 bits 1-2), AVX-512 also the opmask and ZMM state (bits 5-7), as Intel's SDM 14.3/15.2 describe.</summary>
    public static Isa Detect()
    {
        if (!X86Base.IsSupported)
        {
            return Isa.None;
        }

        int maxLeaf = X86Base.CpuId(0, 0).Eax;
        int ecx1 = X86Base.CpuId(1, 0).Ecx;
        int ebx7 = maxLeaf >= 7 ? X86Base.CpuId(7, 0).Ebx : 0;
        int maxExtended = X86Base.CpuId(unchecked((int)0x80000000), 0).Eax;
        int ecx81 = (uint)maxExtended >= 0x80000001 ? X86Base.CpuId(unchecked((int)0x80000001), 0).Ecx : 0;
        bool osxsave = (ecx1 & (1 << 27)) != 0;
        ulong xcr0 = osxsave ? ReadXcr0() : 0;
        return FromCpuid(ecx1, ebx7, ecx81, xcr0);
    }

    /// <summary>Decodes CPUID leaf 1 ECX, leaf 7 EBX, leaf 0x80000001 ECX and XCR0 into features.</summary>
    public static Isa FromCpuid(int ecx1, int ebx7, int ecx81, ulong xcr0)
    {
        static bool Bit(int value, int bit) => (value & (1 << bit)) != 0;
        bool osxsave = Bit(ecx1, 27);
        bool ymm = osxsave && (xcr0 & 0x6) == 0x6;
        bool zmm = ymm && (xcr0 & 0xE0) == 0xE0;
        Isa isa = Isa.None;
        isa |= Bit(ecx1, 19) ? Isa.Sse41 : Isa.None;
        isa |= Bit(ecx1, 9) ? Isa.Ssse3 : Isa.None;
        isa |= Bit(ecx1, 20) ? Isa.Sse42 : Isa.None;
        isa |= Bit(ecx81, 5) ? Isa.Lzcnt : Isa.None;
        isa |= Bit(ebx7, 3) ? Isa.Bmi1 : Isa.None;
        isa |= Bit(ebx7, 8) ? Isa.Bmi2 : Isa.None;
        if (ymm && Bit(ecx1, 28))
        {
            isa |= Isa.Avx;
            isa |= Bit(ebx7, 5) ? Isa.Avx2 : Isa.None;
            isa |= Bit(ecx1, 12) ? Isa.Fma : Isa.None;
            isa |= Bit(ecx1, 29) ? Isa.F16c : Isa.None;
            if (zmm && Bit(ebx7, 16))
            {
                isa |= Isa.Avx512F;
                isa |= Bit(ebx7, 30) ? Isa.Avx512Bw : Isa.None;
                isa |= Bit(ebx7, 17) ? Isa.Avx512Dq : Isa.None;
                isa |= Bit(ebx7, 31) ? Isa.Avx512Vl : Isa.None;
            }
        }

        return isa;
    }

    /// <summary>XGETBV(0) through a 13-byte stub in generated-code memory (.NET has no intrinsic for it):
    /// <c>xor ecx,ecx; xgetbv; shl rdx,32; or rax,rdx; ret</c> (the same on the Windows and System V ABIs).</summary>
    private static ulong ReadXcr0()
    {
        if (ExecutableMemory.UnsupportedReason != null)
        {
            return 0;
        }

        try
        {
            ReadOnlySpan<byte> code = [0x31, 0xC9, 0x0F, 0x01, 0xD0, 0x48, 0xC1, 0xE2, 0x20, 0x48, 0x09, 0xD0, 0xC3];
            using ExecutableMemory memory = new();
            byte* stub = memory.Place(code);
            return ((delegate* unmanaged<ulong>)stub)();
        }
        catch (Exception e)
        {
            Util.Log.Warn($"x64 ISA: XGETBV not readable ({e.Message}); AVX left off");
            return 0;
        }
    }

    /// <summary>"x64 ISA: SSE4.2 AVX AVX2 FMA F16C LZCNT BMI2 AVX-512F (cpuid; .NET target ...)" for the CPU backend line.</summary>
    public static string Describe()
    {
        if (!X86Base.IsSupported)
        {
            return "x64 ISA: not x64";
        }

        var names = new List<string>();
        foreach (Isa isa in Enum.GetValues<Isa>())
        {
            if (isa != Isa.None && Has(isa))
            {
                names.Add(Name(isa));
            }
        }

        Isa runtime = RuntimeSupported();
        string target = RuntimeFeature.IsDynamicCodeCompiled
            ? "JIT"
            : $"ahead-of-time target {(runtime.HasFlag(Isa.Avx2) ? "with" : "without")} AVX2";
        return $"x64 ISA: {string.Join(' ', names)} ({Source}; .NET code {target})";
    }

    private static string Name(Isa isa) => isa switch
    {
        Isa.Sse41 => "SSE4.1",
        Isa.Ssse3 => "SSSE3",
        Isa.Sse42 => "SSE4.2",
        Isa.Avx => "AVX",
        Isa.Avx2 => "AVX2",
        Isa.Fma => "FMA",
        Isa.F16c => "F16C",
        Isa.Lzcnt => "LZCNT",
        Isa.Bmi1 => "BMI1",
        Isa.Bmi2 => "BMI2",
        Isa.Avx512F => "AVX-512F",
        Isa.Avx512Bw => "AVX-512BW",
        Isa.Avx512Dq => "AVX-512DQ",
        Isa.Avx512Vl => "AVX-512VL",
        _ => isa.ToString(),
    };
}
