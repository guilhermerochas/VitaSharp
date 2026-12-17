using System.Reflection;
using VitaSharp.Core.Hle.Audio.Atrac9;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// "Voice maybe stuck on its ring" through SceNgs itself: an ATRAC9 voice plays a ring in guest memory with
/// sceNgsSystemUpdate, and the test reads what a player's log and capture would show (the warning, the PERF counter,
/// the voice's line of the F8 graph). <see cref="NgsRingLapsTests"/> covers the counting class alone.
/// One superframe holds as many samples as one update takes, so update n plays superframe n, and a lap is found to have
/// ended by the first update after its last superframe.
/// </summary>
[Collection("guest")]
public sealed class NgsStuckRingTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Granularity = 256;
    private const int SuperframeBytes = 64;
    private const int SuperframesPerRing = 4;
    private const int RingBytes = SuperframeBytes * SuperframesPerRing;
    private const int ValidPerMixedRing = 2;
    private const uint Atrac9ParamsSize = 96;
    private const short Endless = -1;
    private const short NoBuffer = -1;

    /// <summary>48 kHz (index 7), mono, 64-byte frames, one frame (256 samples) per superframe.</summary>
    private const uint Atrac9Config = 0xE00770FE;

    /// <summary>The counter of the PERF line. Null in a build without it: the count then stays 0.</summary>
    private static readonly FieldInfo? s_stuckRings = typeof(Ngs).GetField("s_stuckRings", BindingFlags.Static | BindingFlags.NonPublic);

    private readonly HleHarness _harness = new(fixture, "ngsstuck");
    private readonly long _savedStuckRings = StuckRings();

    private Ngs Module => _harness.Module<Ngs>();

    public void Dispose()
    {
        s_stuckRings?.SetValue(null, _savedStuckRings);
        _harness.Dispose();
    }

    /// <summary>The bytes the other tests build on: these decode whatever the marker is, and zeros do not.</summary>
    [Fact]
    public void TheSuperframesUsedHereDecodeAndZerosDoNot()
    {
        Assert.True(Decodes(ValidSuperframe(0)), "the valid superframe does not decode");
        Assert.True(Decodes(ValidSuperframe(1)), "the valid superframe with marker 1 does not decode");
        Assert.True(Decodes(ValidSuperframe(255)), "the valid superframe with marker 255 does not decode");
        Assert.False(Decodes(new byte[SuperframeBytes]), "a superframe of zeros decodes");
    }

    /// <summary>Case 1 (FIFA 13's commentary): the game stopped refilling a ring that ends in padding.</summary>
    [Fact]
    public void AnEndlessRingWithInvalidSuperframesAndTheSameBytesIsReportedOnce()
    {
        uint voice = 0;
        uint ring = 0;
        long beforeSecondLapEnds = 0;
        long whenSecondLapEnds = 0;
        long afterFiveLaps = 0;
        string graphBefore = "";
        string graphAtSecondLap = "";
        string graphAfterFiveLaps = "";
        string graphOfTheEndedVoice = "";
        string perf = "";
        long perfCount = 0;

        List<string> warnings = LogCapture.Warnings(() =>
        {
            long start = StuckRings();
            uint system = CreateSystem();
            ring = MixedRing();
            voice = PlayVoice(system, new RingBuffer(ring, Endless, NoBuffer), default);

            Update(system, 2 * SuperframesPerRing);
            beforeSecondLapEnds = StuckRings() - start;
            graphBefore = GraphLine(system, voice);

            Update(system, 1);
            whenSecondLapEnds = StuckRings() - start;
            graphAtSecondLap = GraphLine(system, voice);

            Update(system, 3 * SuperframesPerRing);
            afterFiveLaps = StuckRings() - start;
            graphAfterFiveLaps = GraphLine(system, voice);
            perfCount = StuckRings();
            perf = string.Join("\n", Ngs.PerfLines());
            AssertConsumed(voice, 5 * SuperframesPerRing + 1);
            Assert.Equal(0, Call(Module, "sceNgsVoiceKill", voice));
            graphOfTheEndedVoice = GraphLine(system, voice);
            Release(system);
        });

        Assert.Equal(0, beforeSecondLapEnds);
        Assert.DoesNotContain("STUCK", graphBefore);
        Assert.Equal(1, whenSecondLapEnds);
        Assert.Contains("maybe STUCK on its ring for 1 laps (2 invalid superframes in the last)", graphAtSecondLap);
        Assert.Equal(1, afterFiveLaps);
        Assert.Contains("maybe STUCK on its ring for 4 laps (2 invalid superframes in the last)", graphAfterFiveLaps);
        Assert.DoesNotContain("STUCK", graphOfTheEndedVoice);
        Assert.Contains($"voices maybe stuck on a ring {perfCount};", perf);
        string warning = Assert.Single(StuckWarnings(warnings, voice));
        Assert.Contains($"its ring 0x{ring:X8}: a second lap over the same {RingBytes} bytes, 2 of 4 superframes invalid, {2 * RingBytes} bytes in all", warning);
        Assert.Matches(@" bytes in all, the first invalid at \d\d:\d\d:\d\d\.\d{3}\. PERF core losses: ", warning);
        Assert.Matches(@"in the last\), the first invalid at \d\d:\d\d:\d\d\.\d{3}", graphAfterFiveLaps);
    }

    /// <summary>Case 2: the same ring, but the game writes a new superframe in each place once it played.</summary>
    [Fact]
    public void ARingTheGameRefillsIsNotReported()
    {
        uint voice = 0;
        long reported = 0;
        string graph = "";

        List<string> warnings = LogCapture.Warnings(() =>
        {
            long start = StuckRings();
            uint system = CreateSystem();
            uint ring = MixedRing();
            voice = PlayVoice(system, new RingBuffer(ring, Endless, NoBuffer), default);
            int updates = 5 * SuperframesPerRing + 1;
            for (int update = 0; update < updates; update++)
            {
                Update(system, 1);
                int place = update % SuperframesPerRing;
                int lap = update / SuperframesPerRing;
                if (place < ValidPerMixedRing)
                {
                    WriteSuperframe(ring, place, ValidSuperframe((byte)(lap + 1)));
                }
            }

            reported = StuckRings() - start;
            graph = GraphLine(system, voice);
            AssertConsumed(voice, updates);
            Release(system);
        });

        AssertNotReported(reported, graph, warnings, voice);
    }

    /// <summary>Case 3: a sound looped on purpose repeats its bytes, and all of them decode.</summary>
    [Fact]
    public void ASoundLoopedOnPurposeIsNotReported()
    {
        AssertAnEndlessRingIsNotReported(SuperframesPerRing);
    }

    /// <summary>Case 5: a ring of zeros (before a stream's first clip): nothing in it decodes.</summary>
    [Fact]
    public void ARingOfZerosIsNotReported()
    {
        AssertAnEndlessRingIsNotReported(0);
    }

    /// <summary>Case 4: a buffer that plays three times over the same bytes and then gives way to the next one. The
    /// second buffer, with the same bytes, starts its own count: its first lap is not a repeat.</summary>
    [Fact]
    public void AFiniteLoopThatMovesToTheNextBufferIsNotReported()
    {
        const int Plays = 3;
        uint voice = 0;
        uint second = 0;
        int bufferBefore = -1;
        int bufferAfter = -1;
        long afterSecondsFirstLap = 0;
        long afterSecondsSecondLap = 0;
        string graph = "";

        List<string> warnings = LogCapture.Warnings(() =>
        {
            long start = StuckRings();
            uint system = CreateSystem();
            uint first = MixedRing();
            second = MixedRing();
            voice = PlayVoice(system, new RingBuffer(first, Plays - 1, 1), new RingBuffer(second, Endless, NoBuffer));

            Update(system, Plays * SuperframesPerRing);
            bufferBefore = VoiceState(voice, 4);
            Update(system, 1);
            bufferAfter = VoiceState(voice, 4);

            Update(system, SuperframesPerRing);
            afterSecondsFirstLap = StuckRings() - start;
            graph = GraphLine(system, voice);

            // the control: the second buffer is endless, so its second lap over the same bytes is a stuck ring
            Update(system, SuperframesPerRing);
            afterSecondsSecondLap = StuckRings() - start;
            Release(system);
        });

        Assert.Equal(0, bufferBefore);
        Assert.Equal(1, bufferAfter);
        Assert.Equal(0, afterSecondsFirstLap);
        Assert.DoesNotContain("STUCK", graph);
        Assert.Equal(1, afterSecondsSecondLap);
        string warning = Assert.Single(StuckWarnings(warnings, voice));
        Assert.Contains($"its ring 0x{second:X8}", warning);
    }

    /// <summary>Case 4, the count itself: the game ends an endless ring (loop count 0) and the voice moves to another
    /// buffer with the same bytes. The laps of the first ring must not count for the second, whether the first was
    /// not yet reported (one lap) or already was (two laps).</summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    public void MovingToAnotherBufferForgetsTheLapsOfTheFirst(int lapsOfFirst, int reportsOfFirst)
    {
        uint voice = 0;
        int bufferAfter = -1;
        long beforeTheMove = 0;
        long afterSecondsFirstLap = 0;
        string graphBefore = "";
        string graphAtTheMove = "";
        string graphAfterSecondsFirstLap = "";

        List<string> warnings = LogCapture.Warnings(() =>
        {
            long start = StuckRings();
            uint system = CreateSystem();
            uint first = MixedRing();
            var second = new RingBuffer(MixedRing(), Endless, NoBuffer);
            voice = PlayVoice(system, new RingBuffer(first, Endless, 1), second);

            Update(system, lapsOfFirst * SuperframesPerRing + 1);
            beforeTheMove = StuckRings() - start;
            graphBefore = GraphLine(system, voice);

            SetBuffers(voice, new RingBuffer(first, 0, 1), second);
            Update(system, SuperframesPerRing);
            bufferAfter = VoiceState(voice, 4);
            graphAtTheMove = GraphLine(system, voice);

            Update(system, SuperframesPerRing);
            afterSecondsFirstLap = StuckRings() - start;
            graphAfterSecondsFirstLap = GraphLine(system, voice);
            Release(system);
        });

        Assert.Equal(reportsOfFirst, beforeTheMove);
        Assert.Equal(reportsOfFirst == 1, graphBefore.Contains("STUCK", StringComparison.Ordinal));
        Assert.Equal(1, bufferAfter);
        Assert.DoesNotContain("STUCK", graphAtTheMove);
        Assert.Equal(reportsOfFirst, afterSecondsFirstLap);
        Assert.DoesNotContain("STUCK", graphAfterSecondsFirstLap);
        Assert.Equal(reportsOfFirst, StuckWarnings(warnings, voice).Count);
    }

    /// <summary>Plays five laps of an endless ring nobody writes to, its first <paramref name="valid"/> superframes
    /// valid and the rest zeros, and checks that nothing is reported.</summary>
    private void AssertAnEndlessRingIsNotReported(int valid)
    {
        uint voice = 0;
        long reported = 0;
        string graph = "";

        List<string> warnings = LogCapture.Warnings(() =>
        {
            long start = StuckRings();
            uint system = CreateSystem();
            voice = PlayVoice(system, new RingBuffer(Ring(valid), Endless, NoBuffer), default);
            int updates = 5 * SuperframesPerRing + 1;
            Update(system, updates);
            reported = StuckRings() - start;
            graph = GraphLine(system, voice);
            AssertConsumed(voice, updates);
            Release(system);
        });

        AssertNotReported(reported, graph, warnings, voice);
    }

    private static void AssertNotReported(long reported, string graph, List<string> warnings, uint voice)
    {
        Assert.Empty(StuckWarnings(warnings, voice));
        Assert.Equal(0, reported);
        Assert.DoesNotContain("STUCK", graph);
    }

    /// <summary>The voice really went through its laps: one superframe per update, the invalid ones included.</summary>
    private void AssertConsumed(uint voice, int superframes)
    {
        Assert.Equal(superframes * SuperframeBytes, VoiceState(voice, 20));
    }

    private static long StuckRings()
    {
        return s_stuckRings == null ? 0 : (long)s_stuckRings.GetValue(null)!;
    }

    private static List<string> StuckWarnings(List<string> warnings, uint voice)
    {
        return warnings.FindAll(line => line.Contains($"voice 0x{voice:X8} may be stuck", StringComparison.Ordinal));
    }

    /// <summary>The voice's line in the F8 capture's context.</summary>
    private static string GraphLine(uint system, uint voice)
    {
        List<string> lines = AudioDiagnostics.StreamLines();
        int header = lines.FindIndex(line => line.StartsWith($"NGS system 0x{system:X8}", StringComparison.Ordinal));
        Assert.True(header >= 0, string.Join("\n", lines));
        IEnumerable<string> graph = lines.Skip(header + 1).TakeWhile(line => line.StartsWith(' '));
        return Assert.Single(graph, line => line.Contains($"voice 0x{voice:X8}", StringComparison.Ordinal));
    }

    private static bool Decodes(byte[] superframe)
    {
        var decoder = new Atrac9Decoder();
        decoder.Initialize(BitConverter.GetBytes(Atrac9Config));
        Assert.Equal(SuperframeBytes, decoder.Config.SuperframeBytes);
        Assert.Equal(Granularity, decoder.Config.SuperframeSamples);
        try
        {
            decoder.Decode(superframe, [new short[Granularity]]);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// The smallest mono superframe: every field 0 except the gradient's start unit (6 bits from bit 9: 1, as 0 is
    /// refused) and the scale factor coding mode (2 bits from bit 36: 1, plain values). The spectrum ends long before
    /// the last byte, which no field reads: a marker there changes the bytes and not whether they decode.
    /// </summary>
    private static byte[] ValidSuperframe(byte marker)
    {
        byte[] superframe = new byte[SuperframeBytes];
        superframe[1] = 0x02;
        superframe[4] = 0x04;
        superframe[SuperframeBytes - 1] = marker;
        return superframe;
    }

    private static void WriteSuperframe(uint ring, int place, byte[] superframe)
    {
        superframe.CopyTo(GuestMemory.Span(ring + (uint)(place * SuperframeBytes), SuperframeBytes));
    }

    /// <summary>A ring of <paramref name="valid"/> superframes that decode, then zeros: the padding FIFA 13 writes
    /// after a clip's end.</summary>
    private uint Ring(int valid)
    {
        uint ring = _harness.Alloc(RingBytes);
        for (int place = 0; place < valid; place++)
        {
            WriteSuperframe(ring, place, ValidSuperframe(0));
        }

        return ring;
    }

    private uint MixedRing()
    {
        return Ring(ValidPerMixedRing);
    }

    /// <summary>SceNgsSystemInitParams: +4 max voices, +8 granularity, +12 sample rate.</summary>
    private uint CreateSystem()
    {
        uint parameters = _harness.Alloc(32);
        GuestMemory.W32(parameters + 4, 16);
        GuestMemory.W32(parameters + 8, Granularity);
        GuestMemory.W32(parameters + 12, 48000);
        uint memory = _harness.Alloc(256);
        uint handle = _harness.Word(0);
        Assert.Equal(0, Call(Module, "sceNgsSystemInit", memory, 256u, parameters, new Ptr<uint>(handle)));
        return GuestMemory.R32(handle);
    }

    private void Release(uint system)
    {
        Assert.Equal(0, Call(Module, "sceNgsSystemRelease", system));
    }

    private void Update(uint system, int times)
    {
        for (int update = 0; update < times; update++)
        {
            Assert.Equal(0, Call(Module, "sceNgsSystemUpdate", system));
        }
    }

    /// <summary>A playing voice of a one-voice rack of the simple ATRAC9 definition (its module 0 is the ATRAC9
    /// player). It needs no routing: an update renders a voice whether or not a buss takes its sound.</summary>
    private uint PlayVoice(uint system, RingBuffer first, RingBuffer second)
    {
        uint description = _harness.Alloc(32);
        GuestMemory.W32(description, (uint)Invoke(Module, "sceNgsVoiceDefGetSimpleAtrac9Voice")!);
        GuestMemory.W32(description + 4, 1);  // voices
        GuestMemory.W32(description + 8, 1);  // channels per voice
        GuestMemory.W32(description + 12, 1); // patches per input
        GuestMemory.W32(description + 16, 1); // patches per output
        uint size = _harness.Word(0);
        Assert.Equal(0, Call(Module, "sceNgsRackGetRequiredMemorySize", system, description, new Ptr<uint>(size)));
        uint bytes = GuestMemory.R32(size);
        uint info = _harness.Alloc(8);
        GuestMemory.W32(info, _harness.Alloc(bytes));
        GuestMemory.W32(info + 4, bytes);
        uint rack = _harness.Word(0);
        Assert.Equal(0, Call(Module, "sceNgsRackInit", system, info, description, new Ptr<uint>(rack)));
        uint handle = _harness.Word(0);
        Assert.Equal(0, Call(Module, "sceNgsRackGetVoiceHandle", GuestMemory.R32(rack), 0u, new Ptr<uint>(handle)));
        uint voice = GuestMemory.R32(handle);
        SetBuffers(voice, first, second);
        Assert.Equal(0, Call(Module, "sceNgsVoicePlay", voice));
        return voice;
    }

    /// <summary>The 96-byte ATRAC9 player parameters as a params block: from +8 four 16-byte buffer entries (address,
    /// bytes, loop count, next buffer, samples discarded at the start and the end), +72 frequency, +76 its scalar,
    /// +88 channels, +92 the stream's configuration.</summary>
    private void SetBuffers(uint voice, RingBuffer first, RingBuffer second)
    {
        uint block = _harness.Alloc(8 + Atrac9ParamsSize); // +0: module 0
        uint parameters = block + 8;
        GuestMemory.W32(parameters, 0x01015CAA);
        GuestMemory.W32(parameters + 4, Atrac9ParamsSize);
        WriteBuffer(parameters + 8, first);
        WriteBuffer(parameters + 24, second);
        GuestMemory.Write(parameters + 72, 48000f);
        GuestMemory.Write(parameters + 76, 1f);
        GuestMemory.Write(parameters + 88, (byte)1);
        GuestMemory.W32(parameters + 92, Atrac9Config);
        uint errors = _harness.Word(0xFF);
        Assert.Equal(0, Call(Module, "sceNgsVoiceSetParamsBlock", voice, block, 8u + Atrac9ParamsSize, new Ptr<int>(errors)));
        Assert.Equal(0u, GuestMemory.R32(errors));
    }

    private static void WriteBuffer(uint entry, RingBuffer buffer)
    {
        GuestMemory.W32(entry, buffer.Address);
        GuestMemory.W32(entry + 4, buffer.Address == 0 ? 0u : RingBytes);
        GuestMemory.Write(entry + 8, buffer.Loops);
        GuestMemory.Write(entry + 10, buffer.Next);
    }

    /// <summary>A word of the ATRAC9 player's state: +0 bytes into the buffer, +4 current buffer, +20 bytes in all.</summary>
    private int VoiceState(uint voice, uint offset)
    {
        uint state = _harness.Alloc(24);
        Assert.Equal(0, Call(Module, "sceNgsVoiceGetStateData", voice, 0u, state, 24u));
        return (int)GuestMemory.R32(state + offset);
    }

    /// <summary>One entry of the player's buffer table (all zero: no buffer).</summary>
    private readonly record struct RingBuffer(uint Address, short Loops, short Next);
}
