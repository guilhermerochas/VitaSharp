using VitaSharp.Core;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;
using Mutex = VitaSharp.Core.Kernel.Mutex;
using Semaphore = VitaSharp.Core.Kernel.Semaphore;

namespace VitaSharp.Tests;

/// <summary>
/// A save state and the host locks of the kernel's objects. A thread that blocks ahead of real time first sleeps until the
/// clock is where it blocks; it did so holding the lock of the object it blocks on, and with the emulation paused the clock
/// never got there: two threads contending for a mutex kept the save (and a libretro frontend inside retro_serialize)
/// waiting for ever. Guest time stands still in these tests, as between two frames of a frontend, so the thread is always in
/// that sleep.
/// </summary>
[Collection("guest")]
public sealed class SaveStateLockedObjectTests : IDisposable
{
    private readonly HleHarness _harness;
    private readonly Emulator _emu;
    private readonly long _rate = CpuCore.InstructionsPerSecond;
    private readonly bool _turbo = GuestClock.Turbo;
    private readonly bool _lagClock = GuestClock.LagClockEnabled;
    private readonly int _lockWaitMs = KernelSnapshot.LockWaitMs;

    public SaveStateLockedObjectTests(GuestMemoryFixture fixture)
    {
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        GuestClock.Turbo = false;
        GuestClock.LagClockEnabled = false; // a late thread would leave the clock short of where the test stops it
        _harness = new HleHarness(fixture, "sslocked");
        _emu = _harness.Emu;
        _emu.LoadTitle(SyntheticTitle.Install(_harness.Root));
        _emu.Start();
    }

    public void Dispose()
    {
        TimeGoesOn();
        CpuCore.InstructionsPerSecond = _rate;
        GuestClock.Turbo = _turbo;
        GuestClock.LagClockEnabled = _lagClock;
        KernelSnapshot.LockWaitMs = _lockWaitMs;
        _emu.Stop();
        _harness.Dispose();
    }

    private ThreadMgr ThreadMgr => _harness.Module<ThreadMgr>();

    private string StatePath => Path.Combine(_harness.Root, "state.vss");

    private static void TimeStandsStill()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long pauses = (long)(GC.GetTotalPauseDuration().TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        GuestClock.HostTimestampForTest = () => now;
        GuestClock.HostPauseForTest = () => pauses; // a collection's pause taken off a time that stands moves it back
        GuestClock.RunUntil(GuestClock.Ticks);
    }

    /// <summary>
    /// The clock that stands still goes one vblank period on and stands still again, and the main thread is left in a
    /// vblank wait it entered after that: one it never leaves. Seeing it in a vblank wait is not enough: a wait entered
    /// before the clock stopped may be for a vblank the clock already passed, and end a moment later (a slow runner, macOS
    /// on the CI); with the instructions charged again the thread then paces its guest code against a clock that never
    /// moves, which is no safe point. The period on ends every such wait (each is for the vblank after the one it began
    /// in); a call the main thread returns from with the clock there (<see cref="GuestThread.HleReturned"/>) puts the next
    /// wait past it.
    /// </summary>
    private void MainWaitsForAVblankPastTheClock()
    {
        GuestThread main = _emu.Kernel.MainThread!;
        long period = GuestClock.FromSeconds(VBlank.PeriodSeconds);
        long movedTo = GuestClock.Ticks + period;
        long host = GuestClock.HostTimestampForTest!() + (long)(2 * period / GuestClock.Speed);
        bool returnedPast = false;
        GuestThread.HleReturned = (thread, _) =>
        {
            if (thread == main && GuestClock.Ticks >= movedTo)
            {
                Volatile.Write(ref returnedPast, true);
            }
        };
        try
        {
            GuestClock.RunUntil(movedTo);
            GuestClock.HostTimestampForTest = () => host; // past the limit: the clock stands at it again
            Assert.True(GuestClock.Ticks >= movedTo, "the clock went one period on");
            Until(() => Volatile.Read(ref returnedPast) && main.SafePointProblem(out GuestThread.SafeKind kind) == null && kind == GuestThread.SafeKind.Reissue, "the main thread to wait for a vblank past the clock");
        }
        finally
        {
            GuestThread.HleReturned = null;
        }
    }

    private static void TimeGoesOn()
    {
        GuestClock.HostTimestampForTest = null;
        GuestClock.HostPauseForTest = null;
        GuestClock.RunFreely();
    }

    private T Object<T>(int uid) where T : KernelObject => _emu.Kernel.Objects.Get<T>(uid)!;

    /// <summary>A guest thread that locks <paramref name="mutex"/> once and exits with the result.</summary>
    private GuestThread StartLocker(int mutex)
    {
        const string LockMutex = "sceKernelLockMutex";
        using ProcessScope.Scope scope = ProcessScope.Enter(_emu);
        uint code = _emu.Memory.Alloc(0x100, "test:locker");
        (uint nid, string library) = VitaSharp.Core.Hle.NidDatabase.LookupName(LockMutex).Select(n => (n.Nid, n.Library)).First();
        Linker.WriteHleStub(code + 0x80, _emu.Hle.GetHleFunctionIndex(nid, 0, library), nid);
        uint[] words =
        [
            0xE92D4010,            // push {r4, lr}
            0xE59F0010,            // ldr r0, [pc, #16]   the mutex
            0xE3A01001,            // mov r1, #1
            0xE3A02000,            // mov r2, #0
            0xEB00001A,            // bl the stub
            0xE8BD8010,            // pop {r4, pc}
            0,
            (uint)mutex,
        ];
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(code + (uint)i * 4, words[i]);
        }

        GuestThread thread = _emu.Kernel.CreateThread("locker", code, 0x40, 0x4000, 0, 0x70000);
        Assert.Equal(0, thread.Start(0, 0));
        return thread;
    }

    /// <summary>The save ends, and the state has the thread in the mutex's queue: after a load the unlock hands it over.</summary>
    [Fact]
    public void AThreadAheadOfTimeThatBlocksOnAMutexIsSavedInItsQueue()
    {
        int uid = 0;
        _harness.OnGuest(_ => uid = Call(ThreadMgr, "sceKernelCreateMutex", "held", 0u, 0, 0u));
        Object<Mutex>(uid).InitOwner(_emu.Kernel.MainThread, 1);
        CpuCore.InstructionsPerSecond = 0; // the main thread is not left in a sleep of its own when time stops
        long frame = Display.FramesPresented;
        Until(() => Display.FramesPresented >= frame + 2, "two frames without pacing");
        TimeStandsStill();
        MainWaitsForAVblankPastTheClock();
        CpuCore.InstructionsPerSecond = 100_000; // a call into the kernel is milliseconds of the thread's time
        GuestThread locker = StartLocker(uid);
        Until(() => locker.Core.InThrottle && locker.CurrentWaitSync is Mutex, "the thread to sleep before it blocks");
        GC.Collect();
        Assert.True(GuestClock.AtLimit);

        KernelSnapshot.LockWaitMs = Timeout.Infinite; // the save's own way out would hide a lock that is kept
        Exception? failure = null;
        var save = new Thread(() => failure = Record.Exception(() => SaveStates.Save(_emu, StatePath, timeoutMs: 20_000))) { IsBackground = true };
        save.Start();
        Assert.True(save.Join(TimeSpan.FromMinutes(2)), "the save waits for the mutex's lock");
        Assert.Null(failure);

        CpuCore.InstructionsPerSecond = _rate;
        TimeGoesOn();
        SaveStates.Load(_emu, StatePath);
        GuestThread restored = Assert.Single(_emu.Kernel.Threads, t => t.Name == "locker" && t.IsLive);
        Mutex mutex = Object<Mutex>(uid);
        Assert.Same(_emu.Kernel.MainThread, mutex.Owner);
        Until(() => mutex.Info().Waiters == 1, "the thread to wait again");
        Assert.Equal(0, mutex.Unlock(_emu.Kernel.MainThread!, 1));
        Until(() => !restored.IsLive, "the unlock to hand the mutex over");
        Assert.Equal(0, restored.ExitStatus);
    }

    /// <summary>Whatever the thread blocks on, its object stays free for the others while it sleeps, and what they do to it
    /// meanwhile reaches the thread.</summary>
    [Theory]
    [InlineData("mutex", false)]
    [InlineData("semaphore", false)]
    [InlineData("event flag", false)]
    [InlineData("mutex", true)]
    [InlineData("semaphore", true)]
    [InlineData("event flag", true)]
    public void AThreadAheadOfTimeDoesNotKeepTheObjectItBlocksOn(string kind, bool timeout)
    {
        int uid = 0, result = -1;
        _harness.OnGuest(_ => uid = kind switch
        {
            "mutex" => Call(ThreadMgr, "sceKernelCreateMutex", "o", 0u, 0, 0u),
            "semaphore" => Call(ThreadMgr, "sceKernelCreateSema", "o", 0u, 0, 1, 0u),
            _ => Call(ThreadMgr, "sceKernelCreateEventFlag", "o", 0u, 0u, 0u),
        });
        KernelObject target = Object<KernelObject>(uid);
        GuestThread owner = _emu.Kernel.MainThread!;
        (target as Mutex)?.InitOwner(owner, 1);
        var limit = new Ptr<uint>(timeout ? _harness.Word(60_000_000) : 0);
        CpuCore.InstructionsPerSecond = CpuCore.DefaultClockHz;
        TimeStandsStill();
        GuestRun waiter = _harness.Start(thread =>
        {
            thread.Core.ResetThrottle();
            thread.Core.ChargeInstructions(CpuCore.DefaultClockHz / 20); // 50 ms of work
            result = kind switch
            {
                "mutex" => Call(ThreadMgr, "sceKernelLockMutex", uid, 1, limit),
                "semaphore" => Call(ThreadMgr, "sceKernelWaitSema", uid, 1, limit),
                _ => Call(ThreadMgr, "sceKernelWaitEventFlag", uid, 1u, 0u, new Ptr<uint>(0), limit),
            };
        });
        Until(() => waiter.Thread.Core.InThrottle && waiter.Thread.CurrentWaitSync == target, "the thread to sleep before it blocks");

        Assert.True(Monitor.TryEnter(target, TimeSpan.FromSeconds(20)), "the sleeping thread keeps the object's lock");
        Monitor.Exit(target);
        Assert.Equal(0, target switch
        {
            Mutex mutex => mutex.Unlock(owner, 1),
            Semaphore semaphore => semaphore.Signal(1),
            _ => Call(ThreadMgr, "sceKernelSetEventFlag", uid, 1u),
        });
        Assert.True(waiter.Thread.Core.InThrottle);
        TimeGoesOn();
        _harness.Join(waiter);
        Assert.Equal(0, result);
    }

    /// <summary>How long a test gives a thread that needs a lock before it calls that a hang (no result depends on it).</summary>
    private static readonly TimeSpan s_hang = TimeSpan.FromSeconds(30);

    /// <summary>Runs <paramref name="body"/> on a host thread; it ends although a guest thread sleeps off its lead.</summary>
    private static void Ends(Action body, string what)
    {
        Exception? failure = null;
        var thread = new Thread(() => failure = Record.Exception(body)) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(s_hang), what);
        Assert.Null(failure);
    }

    /// <summary>A guest thread that runs <paramref name="body"/> 50 ms ahead of a clock that stands still, asleep where it
    /// blocks.</summary>
    private GuestRun StartAhead(Action body)
    {
        CpuCore.InstructionsPerSecond = CpuCore.DefaultClockHz;
        TimeStandsStill();
        GuestRun run = _harness.Start(thread =>
        {
            thread.Core.ResetThrottle();
            thread.Core.ChargeInstructions(CpuCore.DefaultClockHz / 20);
            body();
        });
        Until(() => run.Thread.Core.InThrottle && run.Thread.BlockedInHost, "the thread to sleep before it blocks");
        return run;
    }

    /// <summary>The GPU signals its finished work under the lock sceGpuSignalWait waits on: it must finish while the
    /// emulation is paused, where a capture or the end of the game waits for it.</summary>
    [Fact]
    public void AThreadAheadOfTimeInAGpuSignalWaitDoesNotKeepTheGpuFromFinishing()
    {
        uint seen = _harness.Word(GpuQueue.SignalCount);
        uint notification = _harness.Word(0);
        GpuEs4 driver = _harness.Module<GpuEs4>();
        int result = -1;
        GuestRun waiter = StartAhead(() => result = Call(driver, "sceGpuSignalWait", seen, 0u));

        _emu.Gpu.Notify(notification, 7);
        EmulationPause.Pause("test");
        try
        {
            Ends(_emu.Gpu.WaitIdle, "the GPU waits for the signal lock");
            Assert.Equal(7u, GuestMemory.R32(notification));
        }
        finally
        {
            EmulationPause.Resume("test");
        }

        TimeGoesOn();
        _harness.Join(waiter); // the signal came while it was on its way to wait
        Assert.Equal(0, result);
        Assert.Equal(GpuQueue.SignalCount, GuestMemory.R32(seen));
    }

    /// <summary>Without interleaved scenes a process waits for the other's scene: the other one can still end it, and the
    /// waiting command goes after it.</summary>
    [Fact]
    public void AThreadAheadOfTimeThatWaitsForAnotherProcessesSceneDoesNotKeepItOpen()
    {
        using var queue = new GpuQueue();
        queue.SubmitInTurn(new BeginSceneCommand { Width = 960, Height = 544 }, 1);
        long end = 0, begin = 0;
        GuestRun waiter = StartAhead(() => begin = queue.SubmitInTurn(new BeginSceneCommand { Width = 960, Height = 544 }, 2));

        Ends(() => end = queue.SubmitInTurn(new EndSceneCommand(), 1), "the scene cannot end");
        TimeGoesOn();
        _harness.Join(waiter);
        Assert.Equal(end + 1, begin);
        Ends(() => queue.SubmitInTurn(new EndSceneCommand(), 2), "the second scene cannot end");
    }

    /// <summary>The F8 thread list reads a movie's progress while the game is paused; a cancel that comes while the
    /// streaming thread is on its way to wait still ends it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AThreadAheadOfTimeThatWaitsForAMovieDoesNotKeepItsProgress(bool demuxer)
    {
        var movie = new Mp4.MovieStream("", "app0:movie.mp4");
        if (!demuxer)
        {
            movie.SetTotal(Mp4.CallbackReadBlock);
            movie.Delivered(0, Mp4.CallbackReadBlock);
        }

        bool more = true;
        GuestRun waiter = StartAhead(() => more = demuxer ? movie.Total() > 0 : movie.NextBlock(out _));

        Ends(() => movie.Progress(), "the movie's progress waits for the thread");
        Ends(demuxer ? movie.End : movie.Cancel, "the movie cannot be stopped");
        TimeGoesOn();
        _harness.Join(waiter);
        Assert.False(more);
    }

    /// <summary>A source without a position (the callback thread goes straight to its wait) that costs the thread that
    /// looks at it 50 ms of its time.</summary>
    private sealed class SlowSource : VitaSharp.Core.Host.ILocationSource
    {
        public VitaSharp.Core.Host.LocationFix? Current
        {
            get
            {
                GuestThread.Current?.Core.ChargeInstructions(CpuCore.DefaultClockHz / 20);
                return null;
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>A state load lets the location callback thread go with the emulation paused.</summary>
    [Fact]
    public void ALocationThreadAheadOfTimeCanBeLetGo()
    {
        _emu.Host.Location = new SlowSource();
        Location location = _harness.Module<Location>();
        uint handle = _harness.Alloc(0x80);
        Assert.Equal(0, Call(location, "sceLocationOpen", new Ptr<uint>(handle), 2u, 1u));
        uint callback = _harness.Alloc(16);
        Linker.WriteHleStub(callback, _emu.Hle.RegisterHostFunction("location callback", context => context.Return(0)), 0);
        _emu.Code.Invalidate(callback, 16);
        CpuCore.InstructionsPerSecond = CpuCore.DefaultClockHz;
        TimeStandsStill();
        Assert.Equal(0, Call(location, "sceLocationStartLocationCallback", GuestMemory.R32(handle), 10u, callback, 0u));
        GuestThread thread = Assert.Single(_emu.Kernel.Threads, t => t.Name == Location.CallbackThreadName);
        Until(() => thread.Core.InThrottle && thread.BlockedInHost, "the thread to sleep before it blocks");

        Ends(() => Assert.True(((IServiceThreadOwner)location).ReleaseServiceThread(thread)), "the load waits for the location thread");
        TimeGoesOn();
        Until(() => !thread.IsLive, "the thread let go to end");
    }

    /// <summary>An object another thread keeps locked does not hang a save: it tries again, says which object it is, and
    /// is taken once the lock is free.</summary>
    [Fact]
    public void ALockedObjectIsNamedAndTheSaveTriesAgain()
    {
        int uid = 0;
        _harness.OnGuest(_ => uid = Call(ThreadMgr, "sceKernelCreateMutex", "kept", 0u, 0, 0u));
        Mutex mutex = Object<Mutex>(uid);
        KernelSnapshot.LockWaitMs = 1;
        using var release = new ManualResetEventSlim();
        using var locked = new ManualResetEventSlim();
        var keeper = new Thread(() =>
        {
            lock (mutex)
            {
                locked.Set();
                release.Wait();
            }
        });
        keeper.Start();
        locked.Wait();
        var sink = new ReleaseOnLine("mutex 'kept'", release, Log.Sink);
        Log.Sink = sink;
        try
        {
            SaveStates.Save(_emu, StatePath, timeoutMs: 120_000);
        }
        finally
        {
            Log.Sink = sink.Next;
            release.Set();
            keeper.Join();
        }

        Assert.True(sink.Seen);
        Assert.True(File.Exists(StatePath));
    }

    /// <summary>Sets the event when a line with the text is logged.</summary>
    private sealed class ReleaseOnLine(string text, ManualResetEventSlim release, ILogSink? next) : ILogSink
    {
        public ILogSink? Next => next;

        public bool Seen { get; private set; }

        public void Write(LogLevel level, string thread, string message)
        {
            next?.Write(level, thread, message);
            if (message.Contains(text, StringComparison.Ordinal))
            {
                Seen = true;
                release.Set();
            }
        }
    }
}
