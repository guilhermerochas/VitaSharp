using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// HLE functions that used an exception as normal flow (a DateTime constructor throwing on a date that does not
/// exist, Convert/Parse throwing on a tag that is no number) now check first. The answers the guest sees are the
/// same as with the exception: each case is compared with what the throwing code returned.
/// </summary>
[Collection("guest")]
public sealed class HleExceptionFlowTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "hleflow");

    public void Dispose() => _harness.Dispose();

    /// <summary>What DateTime's constructor and AddTicks answer, with the exception (the old code).</summary>
    private static DateTime? Throwing(int year, int month, int day, int hour, int minute, int second, long ticks)
    {
        try
        {
            return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).AddTicks(ticks);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static TheoryData<int, int, int, int, int, int, long> Dates => new()
    {
        { 2024, 2, 29, 0, 0, 0, 0 },                   // leap day
        { 2023, 2, 29, 0, 0, 0, 0 },                   // no leap day
        { 2023, 4, 31, 12, 0, 0, 0 },                  // April has 30 days
        { 1, 1, 1, 0, 0, 0, 0 },
        { 0, 1, 1, 0, 0, 0, 0 },
        { 9999, 12, 31, 23, 59, 59, 9_999_999 },       // the last tick
        { 9999, 12, 31, 23, 59, 59, 10_000_000 },      // one past
        { 9999, 12, 31, 23, 59, 59, uint.MaxValue * 10L },
        { 10000, 1, 1, 0, 0, 0, 0 },
        { 65535, 13, 32, 24, 60, 60, 0 },              // every field past its range (u16 fields of SceDateTime)
        { 2020, 0, 1, 0, 0, 0, 0 },
        { 2020, 1, 0, 0, 0, 0, 0 },
        { 2020, 6, 15, 23, 59, 59, 0 },
        { 2020, 6, 15, 0, 0, 0, uint.MaxValue * 10L }, // the largest microsecond field
    };

    [Theory]
    [MemberData(nameof(Dates))]
    public void TryCreateDate_AnswersAsTheThrowingConstructor(int year, int month, int day, int hour, int minute, int second, long ticks)
    {
        DateTime? expected = Throwing(year, month, day, hour, minute, second, ticks);
        bool ok = Rtc.TryCreateDate(year, month, day, hour, minute, second, ticks, DateTimeKind.Utc, out DateTime date);
        Assert.Equal(expected.HasValue, ok);
        if (ok)
        {
            Assert.Equal(expected!.Value, date);
            Assert.Equal(DateTimeKind.Utc, date.Kind);
        }
    }

    private uint SceDateTime(int year, int month, int day, int hour, int minute, int second, uint microsecond)
    {
        uint p = _harness.Alloc(16);
        GuestMemory.Write(p, (ushort)year);
        GuestMemory.Write(p + 2, (ushort)month);
        GuestMemory.Write(p + 4, (ushort)day);
        GuestMemory.Write(p + 6, (ushort)hour);
        GuestMemory.Write(p + 8, (ushort)minute);
        GuestMemory.Write(p + 10, (ushort)second);
        GuestMemory.W32(p + 12, microsecond);
        return p;
    }

    [Fact]
    public void RtcReadDateTime_ClampsAndGivesTheEpochForNoDate()
    {
        // month and day clamped, time fields wrapped, as before
        Assert.Equal(new DateTime(2020, 12, 31, 1, 2, 3, DateTimeKind.Utc).AddTicks(40), Rtc.ReadDateTime(SceDateTime(2020, 13, 40, 25, 62, 63, 4)));
        Assert.Equal(new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc), Rtc.ReadDateTime(SceDateTime(0, 0, 0, 0, 0, 0, 0)));
        // no such date: the epoch
        Assert.Equal(DateTime.UnixEpoch, Rtc.ReadDateTime(SceDateTime(2023, 2, 30, 0, 0, 0, 0)));
        Assert.Equal(DateTime.UnixEpoch, Rtc.ReadDateTime(SceDateTime(10000, 1, 1, 0, 0, 0, 0)));
        Assert.Equal(DateTime.UnixEpoch, Rtc.ReadDateTime(SceDateTime(9999, 12, 31, 23, 59, 59, uint.MaxValue)));
    }

    [Fact]
    public void FiosDateFromSceDateTime_IsZeroForNoDate()
    {
        Fios2 fios = _harness.Module<Fios2>();
        long Date(uint p) => Convert.ToInt64(Invoke(fios, "sceFiosDateFromSceDateTime", p));
        long expected = (new DateTime(2024, 2, 29, 10, 20, 30, DateTimeKind.Utc).Ticks + 1230 - DateTime.UnixEpoch.Ticks) * 100;
        Assert.Equal(expected, Date(SceDateTime(2024, 2, 29, 10, 20, 30, 123)));
        Assert.Equal(0, Date(SceDateTime(2023, 2, 29, 0, 0, 0, 0)));
        Assert.Equal(0, Date(SceDateTime(2020, 13, 1, 0, 0, 0, 0)));
        Assert.Equal(0, Date(SceDateTime(2020, 1, 1, 24, 0, 0, 0)));
        Assert.Equal(0, Date(SceDateTime(9999, 12, 31, 23, 59, 59, uint.MaxValue)));
        Assert.Equal(0, Date(0));
    }

    [Theory]
    [InlineData("\"dXNlcjFAYTEuZXU=\"", 0, "user1")]   // "user1@a1.eu", quoted as in the JSON
    [InlineData("dXNlcjI=", 0, "user2")]                // no suffix
    [InlineData(" dXNl cjM= ", 0, "user3")]             // whitespace, as Convert.FromBase64String accepts
    [InlineData("not base64!", unchecked((int)0x80550003), "")]
    [InlineData("dXNlcj", unchecked((int)0x80550003), "")] // bad length
    public void NpWebApiParseNpId_DecodesBase64OrRefuses(string json, int result, string onlineId)
    {
        NpWebApi webApi = _harness.Module<NpWebApi>();
        uint npId = _harness.Alloc(0x24);
        GuestMemory.Fill(npId, 0xAA, 0x24);
        Assert.Equal(result, Call(webApi, "sceNpWebApiUtilityParseNpId", json, npId));
        if (result == 0)
        {
            Assert.Equal(onlineId, System.Text.Encoding.UTF8.GetString(GuestMemory.ReadSpan(npId, 16)).TrimEnd('\0'));
            Assert.Equal(1, GuestMemory.Read<byte>(npId + 0x1C));
        }
    }

    [Theory]
    [InlineData(new byte[] { 0x41, 0x42, 0 }, 0)]
    [InlineData(new byte[] { 0xC3, 0xA9, 0xE2, 0x82, 0xAC, 0xF0, 0x9F, 0x98, 0x80, 0 }, 0)] // 2, 3 and 4 bytes
    [InlineData(new byte[] { 0x41, 0xC3, 0 }, unchecked((int)0x801006FF))]             // cut sequence
    [InlineData(new byte[] { 0xC0, 0x80, 0 }, unchecked((int)0x801006FF))]             // overlong
    [InlineData(new byte[] { 0xED, 0xA0, 0x80, 0 }, unchecked((int)0x801006FF))]       // encoded surrogate
    [InlineData(new byte[] { 0xF4, 0x90, 0x80, 0x80, 0 }, unchecked((int)0x801006FF))] // past U+10FFFF
    [InlineData(new byte[] { 0x41, 0, 0xFF }, 0)]                                        // after the terminator
    public void AppUtilCheckUtf8_AcceptsWellFormedUtf8Only(byte[] text, int result)
    {
        AppUtil appUtil = _harness.Module<AppUtil>();
        uint p = _harness.Alloc((uint)text.Length);
        text.CopyTo(GuestMemory.Span(p, text.Length));
        Assert.Equal(result, Call(appUtil, "AppUtilCheckUtf8", p, (uint)text.Length));
    }

    [Fact]
    public void Nan_WithAnEmptyHexTagIsTheDefaultNaN()
    {
        // nan("0x") threw ArgumentOutOfRangeException out of Convert.ToUInt64, and the call failed with ERROR
        double nan = Convert.ToDouble(Invoke(_harness.Module<Libm>(), "nan", "0x"));
        Assert.Equal(0x7FF8000000000000UL, BitConverter.DoubleToUInt64Bits(nan));
        float nanf = Convert.ToSingle(Invoke(_harness.Module<Libm>(), "nanf", "0x"));
        Assert.Equal(0x7FC00000u, BitConverter.SingleToUInt32Bits(nanf));
    }

    [Theory]
    [InlineData("", 0UL)]
    [InlineData("5", 5UL)]
    [InlineData("18446744073709551615", ulong.MaxValue)]
    [InlineData("18446744073709551616", 0UL)]     // overflow: the default NaN
    [InlineData("12a", 0UL)]
    [InlineData("-1", 0UL)]
    [InlineData(" 1", 0UL)]
    [InlineData("0x1F", 0x1FUL)]
    [InlineData("0XfF", 0xFFUL)]
    [InlineData("0x", 0UL)]                       // threw ArgumentOutOfRangeException (the call failed with ERROR)
    [InlineData("0x1G", 0UL)]
    [InlineData("0x10000000000000000", 0UL)]
    public void NanPayload_IsTheTagsNumberOrZero(string tag, ulong payload)
    {
        Assert.Equal(payload, Libm.NanPayload(tag));
    }

    private sealed class ThrowingAudio(string reason) : IAudioBackend
    {
        public int Opens;

        public IAudioStream OpenStream(int sampleRate, int channels, int grainSamples)
        {
            Opens++;
            throw new InvalidOperationException(reason);
        }

        public void Dispose()
        {
        }
    }

    private sealed class ListSink : ILogSink
    {
        public readonly List<string> Lines = [];

        public void Write(LogLevel level, string thread, string message)
        {
            lock (Lines)
            {
                if (level == LogLevel.Warn)
                {
                    Lines.Add(message);
                }
            }
        }
    }

    [Fact]
    public void OpenHostStream_LogsTheHostFailure()
    {
        string reason = "direct host audio refused " + Guid.NewGuid().ToString("N");
        var backend = new ThrowingAudio(reason);
        ILogSink? previous = Log.Sink;
        var sink = new ListSink();
        Log.Sink = sink;
        IAudioStream? stream;
        bool sinkKept;
        try
        {
            stream = Audio.OpenHostStream(backend, 48000, 2, 256, "direct");
            sinkKept = ReferenceEquals(Log.Sink, sink);
        }
        finally
        {
            Log.Sink = previous;
        }

        Assert.Null(stream);
        Assert.Equal(1, backend.Opens);
        string seen;
        lock (sink.Lines)
        {
            seen = string.Join(" | ", sink.Lines);
        }

        Assert.True(seen.Contains(reason, StringComparison.Ordinal), $"sink kept {sinkKept}, level {Log.Level}, seen: {seen}");
    }

    [Fact]
    public void AudioPort_HostStreamFailureIsLoggedAndThePortStillOpens()
    {
        // the host failure used to be swallowed by a bare catch: the port opened silent with nothing in the log/F8
        string reason = "host audio refused " + Guid.NewGuid().ToString("N");
        var backend = new ThrowingAudio(reason);
        IAudioBackend? previousAudio = _harness.Emu.Host.Audio;
        _harness.Emu.Host.Audio = backend;
        Audio audio = _harness.Module<Audio>();
        ILogSink? previous = Log.Sink;
        var sink = new ListSink();
        bool logged = false;
        try
        {
            // Log.Sink is process-wide and another test class may swap it meanwhile: a few attempts
            for (int attempt = 0; attempt < 3 && !logged; attempt++)
            {
                Log.Sink = sink;
                int port = Call(audio, "sceAudioOutOpenPort", 0, 256, 48000, 1);
                Assert.True(port > 0, $"port 0x{port:X8}");
                Assert.Equal(0, Call(audio, "sceAudioOutReleasePort", port));
                lock (sink.Lines)
                {
                    logged = sink.Lines.Any(line => line.Contains(reason, StringComparison.Ordinal) && line.Contains("sceAudioOutOpenPort", StringComparison.Ordinal));
                }
            }
        }
        finally
        {
            Log.Sink = previous;
            _harness.Emu.Host.Audio = previousAudio;
        }

        Assert.True(backend.Opens > 0);
        string seen;
        lock (sink.Lines)
        {
            seen = string.Join(" | ", sink.Lines);
        }

        Assert.True(logged, $"the host stream failure was not logged (level {Log.Level}, warnings seen: {seen})");
    }
}
