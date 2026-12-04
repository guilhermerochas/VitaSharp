using System.Runtime.InteropServices;
using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The title's sound: the mixer's channels and the one with its own rate, at the pace of the output. The answers are
/// the ones pspautotests' audio tests recorded on a PSP.</summary>
public sealed partial class CompatKernelTests
{
    private const string Sound = "sceAudio";
    private const uint FullVolume = 0x8000;
    private const uint Busy = 0x80260002;
    private const uint NoSuchChannel = 0x80260003;
    private const uint NotReserved = 0x80260008;
    private const uint TooLoud = 0x8026000B;

    private static CompatPrxBuilder SoundProgram()
    {
        return new CompatPrxBuilder("sound").Address(S1, "results");
    }

    private static CompatPrxBuilder SoundCall(CompatPrxBuilder program, string function, params object[] arguments)
    {
        return Keep(CallLibrary(program, Sound, "sceAudio" + function, arguments));
    }

    private static CompatPrxBuilder KeepTime(CompatPrxBuilder program)
    {
        return Keep(program.Call(Threads, "sceKernelGetSystemTimeLow"));
    }

    private static byte[] Frames(int count, params short[] frame)
    {
        return [.. Enumerable.Repeat(frame, count).SelectMany(samples => MemoryMarshal.AsBytes<short>(samples).ToArray())];
    }

    private static short[] Block(short left, short right)
    {
        return MemoryMarshal.Cast<byte, short>(Frames(64, left, right)).ToArray();
    }

    /// <summary>sceaudio/reserve and blocking/errors: the channels, lengths and formats.</summary>
    [Fact]
    public void TheChannelsAreReservedAsOnAPsp()
    {
        CompatPrxBuilder program = SoundProgram();
        foreach ((int channel, int frames, uint format) in new[] { (7, 1024, 0u), (7, 1024, 0u), (8, 1024, 0u), (-9, 64, 0x10u), (0, 96, 0u), (0, 0, 0u), (0, 65536, 0u), (0, 65472, 1u), (0, 65472, 0x10u) })
        {
            SoundCall(program, "ChReserve", (uint)channel, (uint)frames, format);
        }

        for (int i = 0; i < 6; i++)
        {
            SoundCall(program, "ChReserve", uint.MaxValue, 64, 0);
        }

        SoundCall(program, "ChRelease", 3);
        SoundCall(program, "ChRelease", 3);
        SoundCall(program, "ChRelease", 8);

        Assert.Equal(
            [7u, NoSuchChannel, NoSuchChannel, 6u, 0x80260006, 0x80260006, 0x80260006, 0x80260007, 0u, 5u, 4u, 3u, 2u, 1u, 0x80260005, 0u, NotReserved, NoSuchChannel],
            RunSync(ExitGame(program), 18));
    }

    /// <summary>sceaudio/output, datalen and blocking/errors: what a channel answers, reserved (7) or not (3).</summary>
    [Fact]
    public void TheChannelsCallsAnswerAsOnAPsp()
    {
        CompatPrxBuilder program = SoundProgram();
        SoundCall(program, "SetChannelDataLen", 3, 1024);
        SoundCall(program, "SetChannelDataLen", 3, 1000);
        SoundCall(program, "ChangeChannelConfig", 3, 0);
        SoundCall(program, "ChangeChannelVolume", 3, 0x4000, 0x4000);
        SoundCall(program, "OutputBlocking", 3, FullVolume, "tone");
        SoundCall(program, "GetChannelRestLen", 3);
        SoundCall(program, "ChReserve", 7, 256, 0);
        SoundCall(program, "ChangeChannelConfig", 7, 1);
        SoundCall(program, "ChangeChannelConfig", 7, 0x10);
        SoundCall(program, "ChangeChannelVolume", 7, 0x10000, 0);
        SoundCall(program, "ChangeChannelVolume", 8, 0, 0);
        SoundCall(program, "Output", 7, 0x10000, "tone");
        SoundCall(program, "Output", 7, FullVolume, 0x88000000);
        SoundCall(program, "OutputPanned", 8, FullVolume, FullVolume, "tone");
        SoundCall(program, "OutputPannedBlocking", 7, uint.MaxValue, 0, "tone");
        SoundCall(program, "OutputPanned", 7, uint.MaxValue, 0, "tone");
        SoundCall(program, "Output", 7, FullVolume, "tone");
        SoundCall(program, "ChangeChannelConfig", 7, 0);
        SoundCall(program, "OutputBlocking", 7, uint.MaxValue, 0);
        SoundCall(program, "Output", 7, 0, 0);

        // nothing plays, but only one of the two says so
        SoundCall(program, "GetChannelRestLen", 7);
        SoundCall(program, "GetChannelRestLength", 7);
        SoundCall(program, "GetChannelRestLength", 8);
        ExitGame(program).Data("tone", Frames(256, 1, 1));

        Assert.Equal(
            [
                0x80260001, 0x80260006, NotReserved, 0u, 0x80260001, 0u, 7u, 0x80260007, 0u, TooLoud, NoSuchChannel, TooLoud, 0x80260004, NoSuchChannel, TooLoud,
                256u, Busy, Busy, 256u, 256u, 256u, 0u, NoSuchChannel,
            ],
            RunSync(program, 23));
    }

    /// <summary>output2/reserve, release and frequency: the channel with its own rate, by both of its names.</summary>
    [Fact]
    public void TheChannelWithItsOwnRateAnswersAsOnAPsp()
    {
        (uint Frames, uint Rate, uint Sides, uint Answer)[] reserved =
        [
            (16, 44100, 2, 0x80000104), (4112, 44100, 2, 0x80000104), (64, 44100, 1, 0x80000104), (64, 44100, 4, 0x80000003), (64, 64000, 2, 0x8026000A),
            (64, uint.MaxValue, 2, 0x8026000A), (0x40000000 | 4111, 0, 2, 0x80000104), (64, 0, 2, 0), (64, 48000, 2, 0x80268002),
        ];
        CompatPrxBuilder program = SoundProgram();
        SoundCall(program, "Output2GetRestSample");
        SoundCall(program, "Output2ChangeLength", 64);
        SoundCall(program, "SRCOutputBlocking", FullVolume, "tone");
        foreach ((uint frames, uint rate, uint sides, uint _) in reserved)
        {
            SoundCall(program, "SRCChReserve", frames, rate, sides);
        }

        SoundCall(program, "Output2Reserve", 64);
        SoundCall(program, "Output2OutputBlocking", 0x100000, "tone");
        SoundCall(program, "Output2OutputBlocking", FullVolume, 0);
        SoundCall(program, "Output2OutputBlocking", 0xFFFFF, "tone");
        SoundCall(program, "Output2Release");
        SoundCall(program, "Output2ChangeLength", 4112);
        SoundCall(program, "Output2ChangeLength", 17);
        SoundCall(program, "Output2GetRestSample");
        SoundCall(program, "SRCOutputBlocking", FullVolume, 0);
        SoundCall(program, "SRCChRelease");
        SoundCall(program, "SRCChRelease");
        ExitGame(program).Data("tone", Frames(64, 1, 1));

        Assert.Equal(
            [NotReserved, NotReserved, NotReserved, .. reserved.Select(call => call.Answer), 0x80268002, TooLoud, 0u, 64u, 0x80268002, 0x80260006, 0u, 17u, 0u, 0u, NotReserved],
            RunSync(program, 23));
    }

    /// <summary>sceaudio/output "blocking" and output2/frequency: the first buffer starts and returns, the next one waits for
    /// its end, a third call without a buffer too.</summary>
    [Theory]
    [InlineData(0u, 4160, 92_879, 1_000_000)]
    [InlineData(0u, 4160, 92_879, 777)]
    [InlineData(44100u, 4096, 92_879, 1_000_000)]
    [InlineData(48000u, 4096, 85_333, 777)]
    [InlineData(22050u, 2048, 92_879, 1_000_000)]
    public void OutputWaitsAtThePaceOfTheConsole(uint rate, int frames, int microseconds, int slice)
    {
        CompatPrxBuilder program = SoundProgram();
        _ = rate == 0 ? SoundCall(program, "ChReserve", 0, frames, 0x10) : SoundCall(program, "SRCChReserve", frames, rate, 2);
        foreach (string buffer in new[] { "tone", "tone", "" })
        {
            object address = buffer.Length == 0 ? 0 : buffer;
            _ = rate == 0 ? SoundCall(program, "OutputBlocking", 0, FullVolume, address) : SoundCall(program, "SRCOutputBlocking", FullVolume, address);
            KeepTime(program);
            _ = rate == 0 ? SoundCall(program, "GetChannelRestLength", 0) : SoundCall(program, "Output2GetRestSample");
        }

        ExitGame(program).Data("tone", new byte[frames * 4]);
        uint[] results = RunSync(program, 10, slice);

        // the mixer took a block of the first buffer at once
        uint whole = (uint)frames;
        Assert.Equal([0u, whole, rate == 0 ? whole - 64 : whole, whole, whole, rate == 0 ? whole : 0u, 0u], [results[0], results[1], results[3], results[4], results[6], results[7], results[9]]);
        Assert.InRange(results[5] - results[2], (uint)microseconds - 50, (uint)microseconds + 100);

        // the mixer took the second one's first block with the first one's next block
        uint second = results[8] - results[5];
        Assert.InRange(second, (uint)microseconds - 50, (uint)microseconds + 1600);
    }

    /// <summary>blocking/restlen and contend: a thread that waits counts as a buffer and keeps the channel; another that would
    /// wait is sent away.</summary>
    [Theory]
    [InlineData(1_000_000)]
    [InlineData(777)]
    public void OneThreadWaitsForAChannel(int slice)
    {
        CompatPrxBuilder program = SoundProgram();
        CallLibrary(program, Sound, "sceAudioChReserve", 2, 1024, 0);
        CallLibrary(program, Sound, "sceAudioOutput", 2, FullVolume, "tone");
        StartThread(program, "waiter", 0x10);
        SoundCall(program, "GetChannelRestLen", 2);
        SoundCall(program, "OutputBlocking", 2, FullVolume, "tone");
        SoundCall(program, "ChRelease", 2);
        SoundCall(program, "SetChannelDataLen", 2, 64);
        SoundCall(program, "ChangeChannelConfig", 2, 0);
        Keep(program.Code(Addu(A0, S0, Zero), Addiu(A1, Zero, 0)).Call(Threads, "sceKernelWaitThreadEnd"));
        SoundCall(program, "ChRelease", 2);

        // it still plays: only who asks for it by its number gets it
        SoundCall(program, "ChReserve", 2, 64, 0);
        SoundCall(program, "Output", 2, FullVolume, "tone");
        ExitGame(program).Label("waiter");
        CallLibrary(program, Sound, "sceAudioOutputBlocking", 2, FullVolume, "tone").Code(Addu(A0, V0, Zero)).Call(Threads, "sceKernelExitThread");
        program.Data("tone", new byte[4096]);

        Assert.Equal([960u + 1024, Busy, Busy, Busy, Busy, 1024u, 0u, 2u, Busy], RunSync(program, 9, slice));
    }

    /// <summary>Runs a sound program as ScePspemu's title.</summary>
    private void StartSound(CompatPrxBuilder program)
    {
        StartTitle(program.Data("results", new byte[64]).Build());
    }

    /// <summary>ScePspemu took what it had.</summary>
    private void RingSound(int line)
    {
        _host.RingVirtual(line);
        _kernel.Run(1_000_000);
        Assert.True(_host.VirtualTaken(line));
    }

    /// <summary>Two sides at their volumes and one side for both, added up; too much is the loudest there is. ScePspemu's
    /// interrupts pace the blocks and the thread that waits, and the F8 says who does.</summary>
    [Fact]
    public void ScePspemuGetsTheMixedChannels()
    {
        CompatPrxBuilder program = SoundProgram();
        CallLibrary(program, Sound, "sceAudioChReserve", 0, 128, 0);
        CallLibrary(program, Sound, "sceAudioChReserve", 1, 64, 0x10);
        CallLibrary(program, Sound, "sceAudioOutputPanned", 0, FullVolume, 0x4000, "stereo");
        CallLibrary(program, Sound, "sceAudioOutput", 1, FullVolume, "mono");
        SoundCall(program, "OutputPannedBlocking", 0, 0xFFFF, 0xFFFF, "loud");
        program.Call(Threads, "sceKernelSleepThread").Data("stereo", Frames(128, 1000, -2000)).Data("mono", Frames(64, 300)).Data("loud", Frames(128, 30000, -30000));

        StartSound(program);

        Assert.Equal([Block(1000, -1000)], _host.SoundBlocks);
        Assert.Equal(CompatKernelState.Running, _kernel.State);
        Assert.Contains("compat kernel: sound channel 0: reserved, stereo, 128 frames, volume 0x8000 0x4000, left 64, waiting root", _kernel.DiagnosticLines());
        _kernel.Run(50_000_000);
        Assert.Single(_host.SoundBlocks);
        Assert.Equal([0u], Words(program, "results", 1));

        RingSound(1);

        Assert.Equal(Block(1300, -700), _host.SoundBlocks[1]);
        Assert.Equal([128u], Words(program, "results", 1));
        RingSound(1);
        RingSound(1);
        Assert.Equal([Block(short.MaxValue, short.MinValue), Block(short.MaxValue, short.MinValue)], _host.SoundBlocks[2..]);
        Assert.Equal(CompatKernelState.Running, _kernel.State);

        // nothing is left: no block, and the title sleeps for good
        RingSound(1);
        Assert.Equal(4, _host.SoundBlocks.Count);
        Assert.Equal(CompatKernelState.Idle, _kernel.State);
    }

    /// <summary>The buffers of the channel with its own rate go to ScePspemu whole, with their volume and rate.</summary>
    [Fact]
    public void ScePspemuGetsTheChannelWithItsOwnRate()
    {
        CompatPrxBuilder program = SoundProgram();
        CallLibrary(program, Sound, "sceAudioSRCChReserve", 100, 48000, 2);
        SoundCall(program, "SRCOutputBlocking", 0x4000, "first");
        SoundCall(program, "SRCOutputBlocking", FullVolume, "second");
        program.Call(Threads, "sceKernelSleepThread").Data("first", Frames(100, 1, 2)).Data("second", Frames(100, 3, 4));

        StartSound(program);

        (short[] Samples, uint Volume, uint Rate) heard = Assert.Single(_host.SoundBuffers);
        Assert.Equal(MemoryMarshal.Cast<byte, short>(Frames(100, 1, 2)).ToArray(), heard.Samples);
        Assert.Equal((0x4000u, 48000u), (heard.Volume, heard.Rate));
        Assert.Equal([100u, 0u], Words(program, "results", 2));
        Assert.Contains("compat kernel: sound channel SRC: stereo, 100 frames at 48000 Hz, buffers 2, waiting root", _kernel.DiagnosticLines());

        RingSound(2);

        Assert.Equal(MemoryMarshal.Cast<byte, short>(Frames(100, 3, 4)).ToArray(), _host.SoundBuffers[1].Samples);
        Assert.Equal([100u, 100u], Words(program, "results", 2));
        RingSound(2);
        Assert.Equal((2, CompatKernelState.Idle), (_host.SoundBuffers.Count, _kernel.State));
    }
}
