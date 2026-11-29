using System.Runtime.Intrinsics.X86;
using VitaSharp.Core.Cpu.Native;
using Xunit;
using Isa = VitaSharp.Core.Cpu.Native.HostCpuFeatures.Isa;

namespace VitaSharp.Tests;

/// <summary>
/// The instruction sets the x64 native backend generates code for (<see cref="HostCpuFeatures"/>). A Native AOT
/// package's IsSupported only knows the compile-time target (x86-64-v2 by default: measured on the reference PC, Avx2,
/// Fma, Lzcnt and Avx512F answered false on a CPU with all of them), so the AOT emitter must take the CPU's features
/// from CPUID/XGETBV; under the JIT the runtime's answer (and its DOTNET_Enable* knobs) stays.
/// </summary>
public sealed class HostCpuFeaturesTests
{
    /// <summary>What a Native AOT build with the default target answers on an AVX-512 PC (the reference i5-11300H).</summary>
    private const Isa AotDefaultTarget = Isa.Sse41 | Isa.Ssse3 | Isa.Sse42;

    private const Isa TigerLake = AotDefaultTarget | Isa.Avx | Isa.Avx2 | Isa.Fma | Isa.F16c | Isa.Lzcnt | Isa.Bmi1 | Isa.Bmi2
        | Isa.Avx512F | Isa.Avx512Bw | Isa.Avx512Dq | Isa.Avx512Vl;

    [Fact]
    public void AheadOfTimeCodeTakesTheFeaturesOfTheCpuNotOfItsCompileTarget()
    {
        Isa features = HostCpuFeatures.Resolve(dynamicCode: false, runtime: AotDefaultTarget, cpuid: TigerLake);
        Assert.Equal(TigerLake, features);
    }

    [Fact]
    public void TheJitKeepsTheRuntimesAnswerAndItsKnobs()
    {
        // DOTNET_EnableAVX2=0 under the JIT: the runtime says no AVX2 and the emitter follows it
        Isa knobbed = TigerLake & ~Isa.Avx2;
        Assert.Equal(knobbed, HostCpuFeatures.Resolve(dynamicCode: true, runtime: knobbed, cpuid: TigerLake));
        // VITASHARP_HOST_ISA=runtime in Native AOT: the old behaviour, for an A/B
        Assert.Equal(AotDefaultTarget, HostCpuFeatures.Resolve(dynamicCode: false, runtime: AotDefaultTarget, cpuid: TigerLake, forceRuntime: true));
    }

    [Fact]
    public void AvxNeedsTheOsToSaveTheRegisterState()
    {
        const int Ecx1 = (1 << 9) | (1 << 12) | (1 << 19) | (1 << 20) | (1 << 27) | (1 << 28) | (1 << 29);
        const int Ebx7 = (1 << 3) | (1 << 5) | (1 << 8) | (1 << 16) | (1 << 17) | (1 << 30) | unchecked((int)(1u << 31));
        const int Ecx81 = 1 << 5;
        Assert.Equal(TigerLake, HostCpuFeatures.FromCpuid(Ecx1, Ebx7, Ecx81, xcr0: 0xE7));
        // YMM saved, ZMM not (an OS or hypervisor without AVX-512 state): AVX2 yes, AVX-512 no
        Assert.Equal(TigerLake & ~(Isa.Avx512F | Isa.Avx512Bw | Isa.Avx512Dq | Isa.Avx512Vl), HostCpuFeatures.FromCpuid(Ecx1, Ebx7, Ecx81, xcr0: 0x7));
        // no OSXSAVE: no AVX family at all, whatever the CPU bits say
        Assert.Equal(AotDefaultTarget | Isa.Lzcnt | Isa.Bmi1 | Isa.Bmi2, HostCpuFeatures.FromCpuid(Ecx1 & ~(1 << 27), Ebx7, Ecx81, xcr0: 0xE7));
    }

    [Fact]
    public void CpuidDetectionMatchesTheJitOnThisHost()
    {
        if (!X86Base.IsSupported)
        {
            Assert.Equal(Isa.None, HostCpuFeatures.Detect());
            return;
        }

        // under the JIT (tests) IsSupported follows the CPU; DOTNET_Enable* knobs set in the environment would differ
        if (Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(key => key.StartsWith("DOTNET_Enable", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // the sets the emitter uses (the runtime ties AVX-512 and BMI to more conditions than their CPUID bits)
        const Isa Emitted = Isa.Sse41 | Isa.Ssse3 | Isa.Sse42 | Isa.Avx | Isa.Avx2 | Isa.Fma | Isa.F16c | Isa.Lzcnt;
        Assert.Equal(HostCpuFeatures.RuntimeSupported() & Emitted, HostCpuFeatures.Detect() & Emitted);
        Assert.Equal(HostCpuFeatures.RuntimeSupported(), HostCpuFeatures.Features);
        Assert.Matches(@"^x64 ISA: SSE4\.1 SSSE3 SSE4\.2.* \(runtime; \.NET code JIT\)$", HostCpuFeatures.Describe());
    }
}
