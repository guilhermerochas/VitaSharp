using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Host;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The desktop performance options that have an A/B switch (the timer opt-out, the audio Submit by buffer events, the
/// x64 ISA by CPUID in Native AOT) say in the log and in the F8 capture when the switch turned them off, so a capture
/// of an A/B run (or of a player who set the variable) is not read as "the system refused" or "the OpenAL has no
/// events". Pure text checks: no host clock, no audio device, no environment variable set by the test.
/// </summary>
public sealed class PerfOptionStateTests
{
    [Fact]
    public void TheTimerLineNamesTheVariableThatLeftTheOptOutOut()
    {
        Assert.Equal(", ignore-timer-resolution opt-out off (VITASHARP_TIMER_OPTOUT=0)", HostTimerResolution.OptOutText(false, null, offByEnvironment: true));
        Assert.Equal(", ignore-timer-resolution opt-out off", HostTimerResolution.OptOutText(false, 0, offByEnvironment: false));
        Assert.Equal(", ignore-timer-resolution opt-out on", HostTimerResolution.OptOutText(true, 0, offByEnvironment: false));
        Assert.Equal(", ignore-timer-resolution opt-out not taken (error 87)", HostTimerResolution.OptOutText(false, 87, offByEnvironment: false));
        Assert.Equal(", opt-out state not readable (VITASHARP_TIMER_OPTOUT=0)", HostTimerResolution.OptOutText(null, null, offByEnvironment: true));
    }

    [Fact]
    public void TheAudioLineSaysWhyAFullQueuePolls()
    {
        Assert.Equal("for buffer events", OpenAlAudio.QueueWaitText(null));
        Assert.Equal("by polling 1 ms (VITASHARP_AUDIO_BUFFER_EVENTS=0)", OpenAlAudio.QueueWaitText("VITASHARP_AUDIO_BUFFER_EVENTS=0"));
        Assert.Equal("by polling 1 ms (no AL_SOFT_events)", OpenAlAudio.QueueWaitText("no AL_SOFT_events"));
    }

    [Fact]
    public void TheIsaLineNamesTheVariableThatTurnedTheCpuidDetectionOff()
    {
        const HostCpuFeatures.Isa Cpuid = HostCpuFeatures.Isa.Sse42 | HostCpuFeatures.Isa.Avx2;
        Assert.Equal("runtime (VITASHARP_HOST_ISA=runtime)", HostCpuFeatures.SourceName(dynamicCode: false, forcedRuntime: true, HostCpuFeatures.Isa.None));
        Assert.Equal("cpuid", HostCpuFeatures.SourceName(dynamicCode: false, forcedRuntime: false, Cpuid));
        Assert.Equal("runtime", HostCpuFeatures.SourceName(dynamicCode: false, forcedRuntime: false, HostCpuFeatures.Isa.None));
        // under the JIT the runtime always answers (the variable has nothing to turn off there)
        Assert.Equal("runtime", HostCpuFeatures.SourceName(dynamicCode: true, forcedRuntime: true, Cpuid));
    }
}
