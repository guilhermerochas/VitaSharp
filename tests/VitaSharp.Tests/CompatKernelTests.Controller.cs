using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The controller: ScePspemu's pad in the shared SRAM, sampled at the vertical blank or the title's cycle. The answers
/// are the ones pspautotests' ctrl and display recorded on a PSP.</summary>
public sealed partial class CompatKernelTests
{
    private const string Controller = "sceCtrl";
    private const uint Cross = 0x4000;
    private const uint Right = 0x20;

    private static CompatPrxBuilder KeepWord(CompatPrxBuilder program, string label, int offset)
    {
        return Keep(program.Address(T0, label).Code(Lw(V0, T0, offset)));
    }

    private static CompatPrxBuilder PadProgram()
    {
        return new CompatPrxBuilder("pad").Address(S1, "results");
    }

    private uint[] RunPad(CompatPrxBuilder program, int results)
    {
        return RunTitle(ExitGame(program).Data("pad", new byte[64 * 16]), results);
    }

    /// <summary>ctrl/sampling and ctrl/sampling2: each set answers the value before, a wrong one changes nothing.</summary>
    [Theory]
    [InlineData("sceCtrlSetSamplingMode", "sceCtrlGetSamplingMode", new uint[] { 0, 1, 2, 0xFFFFFFFF, 0 }, new uint[] { 0, 0, 0x80000107, 0x80000107, 1 }, 0u)]
    [InlineData("sceCtrlSetSamplingCycle", "sceCtrlGetSamplingCycle", new uint[] { 1, 5554, 5555, 5556, 20000, 20001, 0xFFFFFFFF }, new uint[] { 0x800001FE, 0x800001FE, 0, 5555, 5556, 0x800001FE, 0x800001FE }, 20000u)]
    public void TheSamplingSettingsAnswerAsAPsp(string set, string get, uint[] values, uint[] answers, uint last)
    {
        CompatPrxBuilder program = PadProgram();
        foreach (uint value in values)
        {
            Keep(CallLibrary(program, Controller, set, value));
        }

        CallLibrary(program, Controller, get, "pad");
        KeepWord(program, "pad", 0);

        Assert.Equal([.. answers, last], RunPad(program, answers.Length + 1));
    }

    /// <summary>ctrl/sampling "Buffers": one sample is there at the start, then a read waits for the next one whatever room it
    /// has; a peek gives as many as asked for; more than 64 is an error, and so is the kernel's memory.</summary>
    [Fact]
    public void ReadsWaitForANewSampleAndPeeksDoNot()
    {
        CompatPrxBuilder program = PadProgram();
        Keep(CallLibrary(program, Controller, "sceCtrlReadBufferPositive", "pad", 1));
        Keep(CallLibrary(program, Controller, "sceCtrlReadBufferPositive", "pad", 64));
        Keep(program.Call(Display, "sceDisplayGetVcount"));
        Keep(CallLibrary(program, Controller, "sceCtrlPeekBufferPositive", "pad", 64));
        Keep(CallLibrary(program, Controller, "sceCtrlReadBufferPositive", "pad", 96));
        Keep(CallLibrary(program, Controller, "sceCtrlReadBufferPositive", 0x88000000, 1));
        Keep(program.Call(Display, "sceDisplayGetVcount"));

        Assert.Equal([1u, 1u, 1u, 64u, 0x80000104u, 0x80000023u, 1u], RunPad(program, 7));
    }

    /// <summary>The title gets the pad's buttons, or their complement, and the sticks when it asked for them.</summary>
    [Theory]
    [InlineData("sceCtrlReadBufferPositive", 1u, Cross | Right, 0x40302010u)]
    [InlineData("sceCtrlReadBufferPositive", 0u, Cross | Right, 0x80808080u)]
    [InlineData("sceCtrlReadBufferNegative", 1u, ~(Cross | Right), 0x40302010u)]
    public void ATitleReadsThePad(string function, uint mode, uint buttons, uint sticks)
    {
        _host.Pads.Enqueue((Cross | Right | 0x80000000, 0x40302010));
        CompatPrxBuilder program = PadProgram();
        CallLibrary(program, Controller, "sceCtrlSetSamplingMode", mode);
        CallLibrary(program, Controller, "sceCtrlReadBufferPositive", "pad", 1);
        Keep(CallLibrary(program, Controller, function, "pad", 1));
        KeepWord(KeepWord(KeepWord(program, "pad", 4), "pad", 8), "pad", 12);
        program.Call(Threads, "sceKernelGetSystemTimeLow").Address(T0, "pad").Code(Lw(T1, T0, 0), RType(0x23, V0, V0, T1));
        Keep(program);

        uint[] results = RunPad(program, 5);

        Assert.Equal([1u, buttons, sticks, 0u], results[..4]);

        // sampled as the read ended, in the title's own time
        Assert.InRange(results[4], 0u, 50u);
    }

    /// <summary>Samples nobody read: a read gives the newest that fit, the oldest of them first, and the rest is gone.</summary>
    [Fact]
    public void SamplesWaitToBeRead()
    {
        for (uint i = 1; i <= 5; i++)
        {
            _host.Pads.Enqueue((i, 0x80808080));
        }

        CompatPrxBuilder program = PadProgram();
        CallLibrary(program, Display, "sceDisplayWaitVblankStartMulti", 4);
        Keep(CallLibrary(program, Controller, "sceCtrlReadBufferPositive", "pad", 3));
        KeepWord(KeepWord(KeepWord(program, "pad", 4), "pad", 20), "pad", 36);
        Keep(CallLibrary(program, Controller, "sceCtrlReadBufferPositive", "pad", 3));
        KeepWord(program, "pad", 4);

        Assert.Equal([3u, 2u, 3u, 4u, 1u, 5u], RunPad(program, 6));
    }

    /// <summary>The latch: what went down, went up, was down and was up over the samples since it was read.</summary>
    [Fact]
    public void TheLatchAddsTheSamplesUp()
    {
        foreach (uint buttons in new[] { 0u, Cross, Cross | Right, Right })
        {
            _host.Pads.Enqueue((buttons, 0x80808080));
        }

        CompatPrxBuilder program = PadProgram();
        CallLibrary(program, Display, "sceDisplayWaitVblankStartMulti", 1);
        Keep(CallLibrary(program, Controller, "sceCtrlReadLatch", "pad"));
        KeepWord(program, "pad", 12);
        CallLibrary(program, Display, "sceDisplayWaitVblankStartMulti", 3);
        Keep(CallLibrary(program, Controller, "sceCtrlPeekLatch", "pad"));
        KeepWord(KeepWord(KeepWord(KeepWord(program, "pad", 0), "pad", 4), "pad", 8), "pad", 12);
        Keep(CallLibrary(program, Controller, "sceCtrlReadLatch", "pad"));
        Keep(CallLibrary(program, Controller, "sceCtrlPeekLatch", "pad"));
        KeepWord(program, "pad", 12);

        Assert.Equal([1u, 0xFFFFFFFFu, 3u, Cross | Right, Cross, Cross | Right, 0xFFFFFFFFu, 3u, 0u, 0u], RunPad(program, 10));
    }

    /// <summary>ctrl/sampling2: the samples of ten frames of a thread that sleeps.</summary>
    [Theory]
    [InlineData(0u, 10u)]
    [InlineData(5555u, 30u)]
    [InlineData(9999u, 16u)]
    [InlineData(20000u, 8u)]
    public void TheCycleSaysHowManySamples(uint cycle, uint samples)
    {
        CompatPrxBuilder program = PadProgram();
        program.Call(Display, "sceDisplayWaitVblankStart");
        CallLibrary(program, Controller, "sceCtrlReadLatch", "pad");
        CallLibrary(program, Controller, "sceCtrlSetSamplingCycle", cycle);
        CallLibrary(program, Threads, "sceKernelDelayThread", 167_000);
        Keep(CallLibrary(program, Controller, "sceCtrlReadLatch", "pad"));

        Assert.Equal([samples], RunPad(program, 1));
    }

    /// <summary>ctrl/vblank: a vertical blank's handler still sees the sample of the one before and may not wait for the next.</summary>
    [Fact]
    public void ThePadIsSampledAfterTheVblanksHandlers()
    {
        foreach (uint buttons in new[] { 1u, 2u, 3u })
        {
            _host.Pads.Enqueue((buttons, 0x80808080));
        }

        CompatPrxBuilder program = PadProgram();
        program.Call(Display, "sceDisplayWaitVblankStart");
        WithVblankHandler(program).Call(Display, "sceDisplayWaitVblankStart");
        CallLibrary(program, Controller, "sceCtrlPeekBufferPositive", "pad", 1);
        KeepWord(KeepWord(KeepWord(program, "pad", 4), "seen", 0), "seen", 4);
        ExitGame(program).Data("seen", new byte[8]);
        Handler(program, 1, body => CallLibrary(CallLibrary(body, Controller, "sceCtrlPeekBufferPositive", "pad", 1)
            .Address(T0, "pad").Code(Lw(T1, T0, 4)).Address(T0, "seen").Code(Sw(T1, T0, 0)), Controller, "sceCtrlReadBufferPositive", "pad", 1)
            .Address(T0, "seen").Code(Sw(V0, T0, 4)));

        Assert.Equal([0u, 0u, 2u, 1u, CompatKernelError.IllegalContext], RunPad(program, 5));
    }

    /// <summary>ctrl/idle: -1..128 is kept, anything else refused; the kernel's memory is refused.</summary>
    [Fact]
    public void TheIdleThresholdsAnswerAsAPsp()
    {
        CompatPrxBuilder program = PadProgram();
        Keep(CallLibrary(program, Controller, "sceCtrlSetIdleCancelThreshold", 128, 0xFFFFFFFF));
        Keep(CallLibrary(program, Controller, "sceCtrlSetIdleCancelThreshold", 1, 129));
        Keep(CallLibrary(program, Controller, "sceCtrlSetIdleCancelThreshold", 0xFFFFFFFE, 0));
        Keep(CallLibrary(program, Controller, "sceCtrlGetIdleCancelThreshold", "pad", 0));
        KeepWord(program, "pad", 0);
        Keep(CallLibrary(program, Controller, "sceCtrlGetIdleCancelThreshold", 0, "pad"));
        KeepWord(program, "pad", 0);
        Keep(CallLibrary(program, Controller, "sceCtrlGetIdleCancelThreshold", 0xDEADBEEF, 0));

        Assert.Equal([0u, 0x800001FEu, 0x800001FEu, 0u, 128u, 0u, 0xFFFFFFFFu, 0x80000023u], RunPad(program, 8));
    }

    /// <summary>A pad that is being written (the time is not yet its mark) is not taken: the one before counts.</summary>
    [Fact]
    public void AHalfWrittenPadIsNotTaken()
    {
        _host.Pads.Enqueue((Cross, 0x80808080));
        _host.Pads.Enqueue((Right, 0x80808080));
        _host.HalfWrittenPad = 2;
        CompatPrxBuilder program = PadProgram();
        for (int i = 0; i < 3; i++)
        {
            CallLibrary(program, Controller, "sceCtrlReadBufferPositive", "pad", 1);
            KeepWord(program, "pad", 4);
        }

        Assert.Equal([0u, Cross, Cross], RunPad(program, 3));
    }

    /// <summary>display/setframebuf: which picture counts as shown before the vertical blank.</summary>
    [Fact]
    public void TheShownPictureAnswersAsAPsp()
    {
        CompatPrxBuilder program = PadProgram();
        void Set(uint address, uint stride, uint format, uint when)
        {
            Keep(CallLibrary(program, Display, "sceDisplaySetFrameBuf", address, stride, format, when));
        }

        void Get(uint which)
        {
            CallLibrary(program, Display, "sceDisplayGetFrameBuf", "pad", "stride", "format", which);
            KeepWord(KeepWord(KeepWord(program, "pad", 0), "stride", 0), "format", 0);
        }

        Set(0x04000000, 512, 3, 1);
        Set(0x04000000, 512, 3, 0);
        Set(0x04088000, 256, 1, 1); // a new stride and format count at once, the address from the vertical blank on
        Get(0);
        Get(1);
        program.Call(Display, "sceDisplayWaitVblankStart");
        Get(0);
        Set(0x04088010, 256, 1, 0);
        Set(0x08800000, 256, 1, 0);
        Set(0x00100000, 256, 1, 0);
        Set(0x06800000, 256, 1, 0);
        Set(0x04000000, unchecked((uint)-64), 1, 1);
        Set(0x04000000, 96, 1, 1);
        Set(0, 0, 0, 1);

        Assert.Equal(
            [
                0u, 0u, 0u, 0x04000000u, 256u, 1u, 0x04088000u, 256u, 1u, 0x04088000u, 256u, 1u,
                0u, 0u, 0x80000103u, 0x80000103u, 0u, 0x80000104u, 0u,
            ],
            RunTitle(ExitGame(program).Data("pad", new byte[4]).Data("stride", new byte[4]).Data("format", new byte[4]), 19));
    }

    /// <summary>The lines count from the vertical blank's start on.</summary>
    [Fact]
    public void TheLineCountStartsAtTheVblank()
    {
        CompatPrxBuilder program = PadProgram();
        program.Call(Display, "sceDisplayWaitVblankStart");
        Keep(program.Call(Display, "sceDisplayGetCurrentHcount"));
        Keep(program.Call(Display, "sceDisplayGetAccumulatedHcount"));
        Keep(program.Call(Display, "sceDisplayIsForeground"));

        Assert.Equal([0u, 286u, 0u], RunPad(program, 3));
    }

    /// <summary>The F8 names the picture on the screen and the last pad the title read.</summary>
    [Fact]
    public void TheF8HasThePictureAndThePad()
    {
        Assert.Contains("compat kernel: controller: never read", _kernel.DiagnosticLines());
        _host.Pads.Enqueue((Cross, 0x40302010));
        CompatPrxBuilder program = PadProgram();
        CallLibrary(program, Display, "sceDisplaySetFrameBuf", 0x04088000, 512, 3, 1);
        CallLibrary(program, Controller, "sceCtrlSetSamplingMode", 1);
        CallLibrary(program, Controller, "sceCtrlReadBufferPositive", "pad", 1);
        CallLibrary(program, Controller, "sceCtrlReadBufferPositive", "pad", 1);
        CallLibrary(program, Display, "sceDisplaySetFrameBuf", 0x04000000, 512, 0, 1);

        RunPad(program, 0);

        Assert.Contains("compat kernel: framebuffer 0x04088000, format 3, stride 512, next 0x04000000, format 0, stride 512", _kernel.DiagnosticLines());
        Assert.Contains(_kernel.DiagnosticLines(), line => line.StartsWith("compat kernel: controller: buttons 0x4000, sticks 16,32 48,64, sampled at 15", StringComparison.Ordinal));
    }
}
