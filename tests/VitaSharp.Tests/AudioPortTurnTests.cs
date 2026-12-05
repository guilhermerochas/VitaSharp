using VitaSharp.Core.Cpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Two threads on one audio port. An output sleeps until the device takes its grain and then needs an emulated core again;
/// a thread on that core that waits for the port must not keep it, or neither goes on. The driver of the console (SceAudio,
/// FW 3.74) lets go of its own lock for that sleep, so the port answers meanwhile. The device is the test's:
/// it takes the first grain when the test says so, never by the host's clock.
/// </summary>
[Collection("guest")]
public sealed class AudioPortTurnTests : IDisposable
{
    private const int Grain = 256;
    private const int FirstCore = 0x10000;

    /// <summary>How long a thread may take to end before the test calls that a hang (no result depends on it).</summary>
    private const int HangMs = 30_000;

    private readonly HleHarness _harness;
    private readonly GatedAudio _device = new();
    private readonly bool _affinity = Scheduler.CoreAffinity;
    private readonly bool _turbo = GuestClock.Turbo;
    private readonly long _rate = CpuCore.InstructionsPerSecond;
    private readonly ManualResetEventSlim _holders = new();

    public AudioPortTurnTests(GuestMemoryFixture fixture)
    {
        GuestClock.Turbo = false;
        CpuCore.InstructionsPerSecond = 0;
        Scheduler.CoreAffinity = true;
        _harness = new HleHarness(fixture, "audioturn");
        _harness.Emu.Host.Audio = _device;
    }

    public void Dispose()
    {
        TimeGoesOn();
        _device.Take.Set();
        _holders.Set();
        _harness.Dispose();
        Scheduler.CoreAffinity = _affinity;
        GuestClock.Turbo = _turbo;
        CpuCore.InstructionsPerSecond = _rate;
    }

    /// <summary>A device that takes a grain once <see cref="Take"/> is set.</summary>
    private sealed class GatedAudio : IAudioBackend, IAudioStream
    {
        public ManualResetEventSlim Take { get; } = new();

        public List<short> Grains { get; } = [];

        public volatile bool Waiting;

        public float Volume { get; set; } = 1;

        public int PendingSamples => 3 * Grain;

        public IAudioStream OpenStream(int sampleRate, int channels, int grainSamples)
        {
            return this;
        }

        public void Submit(ReadOnlySpan<short> interleaved)
        {
            Waiting = true;
            Take.Wait();
            Grains.Add(interleaved[0]);
        }

        public void Dispose()
        {
        }
    }

    private static void TimeGoesOn()
    {
        GuestClock.HostTimestampForTest = null;
        GuestClock.HostPauseForTest = null;
        GuestClock.RunFreely();
    }

    private Audio Module => _harness.Module<Audio>();

    private int OpenPort()
    {
        int port = 0;
        _harness.OnGuest(_ => port = Call(Module, "sceAudioOutOpenPort", 0, Grain, 48000, 1));
        Assert.True(port > 0);
        return port;
    }

    private uint Samples(short value)
    {
        uint buffer = _harness.Alloc(Grain * 4);
        GuestMemory.Span<short>(buffer, Grain * 2).Fill(value);
        return buffer;
    }

    /// <summary>A thread whose output waits for the device, off its core.</summary>
    private GuestRun StartOutput(int port, short value)
    {
        uint buffer = Samples(value);
        GuestRun run = _harness.Start(_ => Assert.Equal(Grain, Call(Module, "sceAudioOutOutput", port, buffer)), "output", affinity: FirstCore);
        Until(() => _device.Waiting, "the output to wait for the device");
        return run;
    }

    /// <summary>A thread that has the output's core when it makes <paramref name="call"/>.</summary>
    private GuestRun StartOnItsCore(Action call)
    {
        bool running = false;
        GuestRun run = _harness.Start(_ =>
        {
            Volatile.Write(ref running, true);
            call();
        }, "other", affinity: FirstCore);
        Until(() => Volatile.Read(ref running), "the other thread to take the core");
        return run;
    }

    private void Ends(GuestRun run)
    {
        Assert.True(run.Thread.WaitForExit(HangMs), $"'{run.Thread.Name}' hangs: {run.Thread.Describe()}");
        _harness.Join(run);
    }

    private void CallOnPort(string function, int port, uint buffer)
    {
        switch (function)
        {
            case "sceAudioOutGetRestSample":
                Assert.Equal(2 * Grain, Call(Module, function, port));
                break;
            case "sceAudioOutOutput":
                Assert.Equal(Grain, Call(Module, function, port, buffer));
                break;
            case "sceAudioOutSetConfig":
                Assert.Equal(0, Call(Module, function, port, Grain, 48000, 1));
                break;
            default:
                Assert.Equal(0, Call(Module, function, port));
                break;
        }
    }

    /// <summary>Every call on the port from the output's core, made while the output waits for the device.</summary>
    [Theory]
    [InlineData("sceAudioOutGetRestSample")]
    [InlineData("sceAudioOutOutput")]
    [InlineData("sceAudioOutSetConfig")]
    [InlineData("sceAudioOutReleasePort")]
    public void ACallOnThePortDoesNotKeepTheCoreItsOutputNeeds(string function)
    {
        int port = OpenPort();
        uint buffer = Samples(2);
        GuestRun output = StartOutput(port, 1);
        GuestRun other = StartOnItsCore(() => CallOnPort(function, port, buffer));

        _device.Take.Set();
        Ends(output);
        Ends(other);
    }

    /// <summary>The same without affinity masks (the default): the other cores are busy with threads that do not block.</summary>
    [Fact]
    public void WithTheOtherCoresBusyAnyThreadMayTakeTheOutputsCore()
    {
        Scheduler.CoreAffinity = false;
        int port = OpenPort();
        int running = 0;
        List<GuestRun> holders = [];
        for (int i = 1; i < Scheduler.Cores; i++)
        {
            holders.Add(_harness.Start(_ =>
            {
                Interlocked.Increment(ref running);
                _holders.Wait();
            }, $"holder{i}"));
        }

        Until(() => Volatile.Read(ref running) == holders.Count, "the other cores to be busy");
        GuestRun output = StartOutput(port, 1);
        GuestRun other = StartOnItsCore(() => CallOnPort("sceAudioOutGetRestSample", port, 0));

        _device.Take.Set();
        Ends(output);
        Ends(other);
        _holders.Set();
        holders.ForEach(Ends);
    }

    /// <summary>The console's driver answers sceAudioOutGetRestSample while an output sleeps.</summary>
    [Fact]
    public void TheRestOfThePortIsReadWhileItsOutputWaits()
    {
        int port = OpenPort();
        GuestRun output = StartOutput(port, 1);
        GuestRun other = StartOnItsCore(() => CallOnPort("sceAudioOutGetRestSample", port, 0));

        Ends(other);
        Assert.Empty(_device.Grains); // the output still waits
        _device.Take.Set();
        Ends(output);
    }

    /// <summary>A second output waits for the first one, off its core and named in the F8 thread list, and comes after it.</summary>
    [Fact]
    public void ASecondOutputWaitsItsTurnWithoutACore()
    {
        int port = OpenPort();
        uint buffer = Samples(2);
        GuestRun first = StartOutput(port, 1);
        GuestRun second = StartOnItsCore(() => CallOnPort("sceAudioOutOutput", port, buffer));

        Until(() => second.Thread.BlockedInHost && !second.Thread.HasCore, "the second output to wait without a core");
        Assert.Contains("waiting for another thread's call on the audio port", second.Thread.Describe(), StringComparison.Ordinal);
        _device.Take.Set();
        Ends(first);
        Ends(second);
        Assert.Equal([1, 2], _device.Grains);
        Assert.DoesNotContain("activity=", second.Thread.Describe(), StringComparison.Ordinal);
    }

    /// <summary>Two threads that read the microphone port: the first one waits for its grain on a clock that stands.</summary>
    [Fact]
    public void ASecondReaderOfTheMicrophoneDoesNotKeepTheCoreTheFirstNeeds()
    {
        int port = 0;
        _harness.OnGuest(_ => port = Call(Module, "sceAudioInOpenPort", 0, Grain, 16000, 0));
        uint grain = _harness.Alloc(Grain * 2);
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long pauses = (long)(GC.GetTotalPauseDuration().TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        GuestClock.HostTimestampForTest = () => now;
        GuestClock.HostPauseForTest = () => pauses;
        GuestClock.RunUntil(GuestClock.Ticks);
        GuestRun first = _harness.Start(_ => Assert.Equal(0, Call(Module, "sceAudioInInput", port, grain)), "reader", affinity: FirstCore);
        Until(() => first.Thread.BlockedInHost && !first.Thread.HasCore, "the first reader to wait for its grain");
        GuestRun second = StartOnItsCore(() => Assert.Equal(0, Call(Module, "sceAudioInInput", port, grain)));

        TimeGoesOn();
        Ends(first);
        Ends(second);
    }
}
