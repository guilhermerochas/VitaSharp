using VitaSharp.Core.Cpu;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using VitaSharp.Desktop;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The desktop's phone profile (<see cref="PhoneProfile"/>, --phone-profile / VITASHARP_PHONE_PROFILE=1,
/// build/phone-profile): it turns on what the Android build does (waits without spinning, the Mali GPU profile, the
/// 333 MHz guest clock, the 4 MB GC gen0 budget, two host cores), keeps what the environment already says, starts the
/// process again when the GC setting is missing (the runtime reads it only at start), reports the runtime and the data
/// folder's case sensitivity, and an F8 capture records that it was on.
/// </summary>
[Collection("guest")]
public sealed class PhoneProfileTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "phoneprofile");

    public void Dispose()
    {
        PhoneProfile.ResetForTests();
        _harness.Dispose();
    }

    [Fact]
    public void TheProfileIsAskedForByOnValues()
    {
        Assert.True(PhoneProfile.IsRequested("1"));
        Assert.True(PhoneProfile.IsRequested(" On "));
        Assert.True(PhoneProfile.IsRequested("TRUE"));
        Assert.True(PhoneProfile.IsRequested("yes"));
        Assert.False(PhoneProfile.IsRequested(null));
        Assert.False(PhoneProfile.IsRequested(""));
        Assert.False(PhoneProfile.IsRequested("0"));
        Assert.False(PhoneProfile.IsRequested("off"));
    }

    /// <summary>Every option of the profile is on afterwards; a value already set in the environment wins.</summary>
    [Fact]
    public void ApplyTurnsEveryOptionOnAndKeepsExplicitValues()
    {
        PhoneProfile.ResetForTests();
        var env = new Dictionary<string, string> { [EnvVars.GpuProfile] = "adreno" };

        PhoneProfile.Apply(name => env.GetValueOrDefault(name), (name, value) => env[name] = value);

        Assert.True(PhoneProfile.Active);
        Assert.True(HostTuning.AvoidBusyWaits);
        Assert.Equal("adreno", env[EnvVars.GpuProfile]);
        Assert.Equal("333", env[EnvVars.CpuMhz]);
        Assert.Equal("0x400000", env[PhoneProfile.Gen0Variable]);

        env.Remove(EnvVars.GpuProfile);
        env[EnvVars.CpuMhz] = "444";
        PhoneProfile.Apply(name => env.GetValueOrDefault(name), (name, value) => env[name] = value);
        Assert.Equal("mali", env[EnvVars.GpuProfile]);
        Assert.Equal("444", env[EnvVars.CpuMhz]);
    }

    /// <summary>The gen0 budget can only come from the environment the runtime started with.</summary>
    [Fact]
    public void AMissingGcBudgetNeedsAFreshProcess()
    {
        Assert.True(PhoneProfile.NeedsRestartForGc(_ => null));
        Assert.True(PhoneProfile.NeedsRestartForGc(_ => ""));
        Assert.False(PhoneProfile.NeedsRestartForGc(name => name == PhoneProfile.Gen0Variable ? "0x400000" : null));
    }

    /// <summary>Two cores by default (upper half, CPUs n-4 and n-2), or the mask asked for, kept to existing CPUs.</summary>
    [Fact]
    public void TheCoresAreTwoByDefaultOrTheMaskAskedFor()
    {
        Assert.Equal(0x50UL, PhoneProfile.DefaultAffinity(8));
        Assert.Equal(0x5000UL, PhoneProfile.DefaultAffinity(16));
        Assert.Equal(0x5UL, PhoneProfile.DefaultAffinity(4));
        Assert.Equal(0x3UL, PhoneProfile.DefaultAffinity(2));
        Assert.Equal(0x1UL, PhoneProfile.DefaultAffinity(1));
        if (Environment.ProcessorCount >= 2)
        {
            Assert.Equal(2UL, ulong.PopCount(PhoneProfile.DefaultAffinity(Environment.ProcessorCount)));
        }

        Assert.Equal(0x50UL, PhoneProfile.ParseAffinity(null, 8));
        Assert.Equal(0x30UL, PhoneProfile.ParseAffinity("0x30", 8));
        Assert.Equal(0xF0UL, PhoneProfile.ParseAffinity("240", 8));
        Assert.Equal(0x0UL, PhoneProfile.ParseAffinity("0", 8));
        Assert.Equal(0xFFUL, PhoneProfile.ParseAffinity("0xFFFF", 8));
        Assert.Equal(0x50UL, PhoneProfile.ParseAffinity("soon", 8));
    }

    /// <summary>The probe tells a folder that tells names apart by case from one that does not (the usual temporary
    /// folder: case-insensitive on Windows and macOS, case-sensitive on Linux).</summary>
    [Fact]
    public void TheDataFolderCaseSensitivityIsChecked()
    {
        string folder = Path.Combine(_harness.Root, "casecheck");
        bool? sensitive = PhoneProfile.CheckCaseSensitive(folder);
        Assert.Equal(OperatingSystem.IsLinux(), sensitive);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    /// <summary>The profile's waits end on time like the phone's nanosleep (tens of microseconds late) although nothing
    /// else spins: on a host timer that fires half a millisecond late (Windows' high-resolution timer), a 1 ms guest
    /// delay ends after 1 ms, not 1.5 ms; VITASHARP_PHONE_PRECISE_WAITS=0 gives the plain sleep; the phone itself
    /// (AvoidBusyWaits alone, as GamePerformance sets) never spins.</summary>
    [Fact]
    public void TheProfilesWaitsEndOnTimeLikeThePhonesNanosleep()
    {
        PhoneProfile.ResetForTests();
        var env = new Dictionary<string, string>();
        PhoneProfile.Apply(name => env.GetValueOrDefault(name), (name, value) => env[name] = value);
        Assert.True(HostTuning.AvoidBusyWaits);
        Assert.True(PreciseSleep.SpinAllowed(allowSpin: true));
        Assert.False(PreciseSleep.SpinAllowed(allowSpin: false));
        Assert.InRange(DelayMicroseconds(), 1000, 1000 + 21); // 500 us estimated at start, 520 us real
        Assert.Contains("on time like the phone's nanosleep", PhoneProfile.Describe(name => env.GetValueOrDefault(name)));

        PhoneProfile.ResetForTests();
        env[EnvVars.PhonePreciseWaits] = "0";
        PhoneProfile.Apply(name => env.GetValueOrDefault(name), (name, value) => env[name] = value);
        Assert.False(PreciseSleep.SpinAllowed(allowSpin: true));
        Assert.Equal(1520, DelayMicroseconds(), 0.5);
        Assert.Contains("VITASHARP_PHONE_PRECISE_WAITS=0", PhoneProfile.Describe(name => env.GetValueOrDefault(name)));

        PhoneProfile.ResetForTests();
        HostTuning.AvoidBusyWaits = true;
        Assert.False(HostTimeoutTimer.SpinAllowed());
        Assert.Equal(1520, DelayMicroseconds(), 0.5);
    }

    /// <summary>A precise 1 ms deadline on the timer thread with the process's spin rule, on a simulated timer that
    /// fires 520 us late; how long after its start it was pulsed (microseconds of the simulated clock).</summary>
    private static double DelayMicroseconds()
    {
        var host = new HostTimerDeadlineTests.SimulatedHost { LateUs = [520] };
        var queue = new HostTimeoutTimer.DeadlineQueue(host, HostTimerDeadlineTests.Us(500), HostTimeoutTimer.SpinAllowed);
        return HostTimerDeadlineTests.OneWait(queue, host, 1000, precise: true);
    }

    /// <summary>The slow cores (VITASHARP_PHONE_CORE_SLOWDOWN=k): the thread spins (k-1) times the host time of each
    /// stretch of guest code, measured on a simulated host clock; the host work of its HLE calls (here a blocking wait
    /// of a simulated second each) is not stretched; k = 1 spins nothing.</summary>
    [Fact]
    public unsafe void SlowCoresSpinTheirGuestCodeButNotTheirHleWork()
    {
        const int Calls = 100;
        const long ReadTicks = 100;
        const long HleTicks = 1_000_000;
        uint code = fixture.Memory.Alloc(0x20, "slow core loop");
        GuestMemory.W32(code + 0, 0xEF000001); // loop: svc #1
        GuestMemory.W32(code + 4, 0xE3500000); //       cmp r0, #0
        GuestMemory.W32(code + 8, 0x0AFFFFFC); //       beq loop
        GuestMemory.W32(code + 12, 0xEF000002); //      svc #2
        string oldMode = Jit.Mode;
        Assert.True(Jit.Select("interp"));
        try
        {
            (long spun, int spins) = RunSlowLoop(code, Calls, 3.0, ReadTicks, HleTicks);
            // each stretch of guest code is one clock step (100 ticks) between its start and its end: 200 spun each;
            // with the HLE time stretched too it would be millions
            Assert.True(spun >= 2 * ReadTicks * Calls, $"spun {spun} ticks over {Calls} stretches of guest code");
            Assert.True(spun < HleTicks, $"spun {spun} ticks: the HLE work ({HleTicks} ticks a call) was stretched");
            Assert.Equal(0, spun % (2 * ReadTicks));
            Assert.True(spins >= Calls);

            (long offSpun, int offSpins) = RunSlowLoop(code, Calls, 1.0, ReadTicks, HleTicks);
            Assert.Equal(0, offSpun);
            Assert.Equal(0, offSpins);
        }
        finally
        {
            Jit.Select(oldMode);
        }
    }

    /// <summary>Runs the loop on a core with the given slowdown and a simulated host clock that steps
    /// <paramref name="readTicks"/> a reading; the SVC handler takes <paramref name="hleTicks"/> of it, the spins their
    /// own ticks. Returns what the core spun and how many spins.</summary>
    private static unsafe (long Spun, int Spins) RunSlowLoop(uint code, int calls, double slowdown, long readTicks, long hleTicks)
    {
        long clock = 1;
        int spins = 0;
        using var core = new CpuCore(new BlockCache());
        core.Slowdown = slowdown;
        core.SlowdownClock = () =>
        {
            clock += readTicks;
            return clock;
        };
        core.SlowdownSpin = ticks =>
        {
            clock += ticks;
            spins++;
        };
        core.SvcHandler = new BlockingHandler(calls, () => clock += hleTicks);
        CpuState* s = core.State;
        s->R[0] = 0;
        s->R[15] = code;
        s->Thumb = 0;
        Assert.Equal(ExitReason.Svc, core.Run());
        Assert.Equal(2u, s->SvcImm);
        return (core.SlowdownSpunTicks, spins);
    }

    /// <summary>SVC #1 is an HLE call that blocks (r0 = 1 after <paramref name="calls"/> calls); SVC #2 leaves.</summary>
    private sealed unsafe class BlockingHandler(int calls, Action block) : CpuCore.ISvcHandler
    {
        private int _count;

        public bool TryHandleSvc(CpuState* s)
        {
            if (s->SvcImm != 1)
            {
                return false;
            }

            block();
            _count++;
            s->R[0] = _count >= calls ? 1u : 0u;
            return true;
        }

        public bool TryHandleSvcNative(CpuState* s) => TryHandleSvc(s);
    }

    /// <summary>VITASHARP_PHONE_CORE_SLOWDOWN: a factor above 1 is taken (at most 20), anything else is off; the
    /// profile sets it for the cores created after it and the log line / F8 note says it.</summary>
    [Fact]
    public void TheSlowCoresFactorIsReadAndReported()
    {
        Assert.Equal(1.0, PhoneProfile.ParseSlowdown(null));
        Assert.Equal(1.0, PhoneProfile.ParseSlowdown("0.5"));
        Assert.Equal(1.0, PhoneProfile.ParseSlowdown("abc"));
        Assert.Equal(7.0, PhoneProfile.ParseSlowdown(" 7 "));
        Assert.Equal(2.5, PhoneProfile.ParseSlowdown("2.5"));
        Assert.Equal(PhoneProfile.MaxSlowdown, PhoneProfile.ParseSlowdown("70"));

        PhoneProfile.ResetForTests();
        var env = new Dictionary<string, string> { [EnvVars.PhoneCoreSlowdown] = "7" };
        PhoneProfile.Apply(name => env.GetValueOrDefault(name), (name, value) => env[name] = value);
        try
        {
            Assert.Equal(7.0, CpuCore.DefaultSlowdown);
            Assert.Contains("cores 7x slower (each stretch of guest code spun 6x more", PhoneProfile.Describe(name => env.GetValueOrDefault(name)));
        }
        finally
        {
            PhoneProfile.ResetForTests();
        }

        Assert.Equal(1.0, CpuCore.DefaultSlowdown);
        env.Remove(EnvVars.PhoneCoreSlowdown);
        PhoneProfile.Apply(name => env.GetValueOrDefault(name), (name, value) => env[name] = value);
        Assert.Contains("cores at host speed", PhoneProfile.Describe(name => env.GetValueOrDefault(name)));
    }

    /// <summary>The log line and the F8 capture's notes say the profile was on and with what; off without it.</summary>
    [Fact]
    public void TheCaptureRecordsThatTheProfileWasOn()
    {
        PhoneProfile.ResetForTests();
        var env = new Dictionary<string, string>();
        Assert.Equal("off", PhoneProfile.Describe(name => env.GetValueOrDefault(name)));
        using (var off = new SessionCaptureControl(_harness.Emu, new VulkanRendererOptions(), () => null, [], null, null, Options()))
        {
            Assert.Contains("phone-profile: off", off.Capture.Options.Info!());
        }

        PhoneProfile.Apply(name => env.GetValueOrDefault(name), (name, value) => env[name] = value);
        PhoneProfile.ApplyAffinity(0);
        PhoneProfile.CheckDataFolder(Path.Combine(_harness.Root, "data"));
        string line = PhoneProfile.Describe(name => env.GetValueOrDefault(name));
        Assert.StartsWith("on: waits without spinning", line);
        Assert.Contains("GPU profile mali", line);
        Assert.Contains("guest clock 333 MHz", line);
        Assert.Contains("not pinned (VITASHARP_PHONE_AFFINITY=0)", line);
        Assert.Contains("GC gen0 budget 0x400000", line);
        Assert.Contains("runtime", line);
        Assert.Contains("data folder", line);

        using var on = new SessionCaptureControl(_harness.Emu, new VulkanRendererOptions(), () => null, [], null, null, Options());
        Assert.Contains("phone-profile: on: waits without spinning", on.Capture.Options.Info!());
    }

    private Core.Capture.SessionCaptureOptions Options() => new()
    {
        Root = Path.Combine(_harness.Root, "captures"),
        SetPresentTap = _ => { },
        StartState = false,
        GpuDump = false,
        Zip = false,
    };
}
