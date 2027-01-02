using VitaSharp.Core.Util;
using System.Diagnostics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>Shared 59.94 Hz vertical blank clock.</summary>
public static class VBlank
{
    public const double PeriodSeconds = 1.0 / 59.94;

    public static long Count => (long)(GuestClock.Seconds * TimeScale.VBlank / PeriodSeconds);

    /// <summary>Display waits (sceDisplayWait*) that lasted more than one vblank period: only a wait for two or more
    /// vblanks does, so a frame with one is paced by the game's own choice of a lower rate (30 fps), not by the host
    /// being slow (the Android performance hints' target).</summary>
    public static long LongWaits;

    /// <summary>A display wait: <see cref="WaitFor"/>, counted in <see cref="LongWaits"/> when it lasts over a period.</summary>
    internal static long DisplayWait(long target)
    {
        long t0 = GuestClock.Ticks, r = WaitFor(target);
        if (GuestClock.Ticks - t0 > GuestClock.FromSeconds(1.05 * PeriodSeconds / TimeScale.VBlank)) Interlocked.Increment(ref LongWaits);
        return r;
    }

    /// <summary>Host time (Stopwatch ticks) left until vblank <paramref name="n"/> starts (outside turbo mode).</summary>
    internal static long HostTicksUntil(long n)
    {
        long at = GuestClock.FromSeconds(n * PeriodSeconds / TimeScale.VBlank) + 1;
        return (long)((at - GuestClock.Ticks) / GuestClock.Speed);
    }

    /// <summary>Blocks until vblank number <paramref name="target"/> (immediately in turbo mode).</summary>
    public static long WaitFor(long target)
    {
        if (Display.FrameSleepMs > 0) Thread.Sleep(Display.FrameSleepMs); // debug: slow every vblank wait (host time)
        if (Count >= target) return Count;
        using var blocked = Scheduler.Block();
        var self = GuestThread.Current;
        while (true)
        {
            // a load state stops the threads while the emulation is paused: the frozen clock never reaches the vblank,
            // so a thread waiting here (Killzone's PadThread in sceCtrlReadBufferPositive) must leave like a delay does
            if (self != null && self.Core.StopRequested) throw new GuestThreadExitException(0, false);
            long cur = Count, at = GuestClock.FromSeconds(target * PeriodSeconds / TimeScale.VBlank) + 1; // +1 tick: no rounding below the boundary
            if (cur >= target) { GuestThread.Current?.Core.WokeAt(at); return cur; } // resumes at the vblank, not at the late host wake-up
            GuestClock.WaitUntil(at);
        }
    }

    public static long WaitNext() => WaitFor(Count + 1);
}

/// <summary>
/// "Taxa de quadros" per game: how many vblanks a frame takes. <see cref="Native"/> (the default) leaves the game's
/// own choice alone; <see cref="Fixed30"/> and <see cref="Fixed60"/> hold every flip to 2 or 1 vblanks (shorter waits
/// for games that ask for more, a wait before the flip for games that flip sooner); <see cref="Unlimited"/> drops the
/// display waits, so the game runs as fast as the host does. Only the vblank intervals the game asks the display for
/// change, never the game's code: games whose logic advances per frame run faster or slower with it.
/// </summary>
public enum FrameRateMode { Native, Fixed30, Fixed60, Unlimited }

public static class FrameRate
{
    /// <summary>The mode of this session (--frame-rate= / VITASHARP_FRAME_RATE, set before the game boots).</summary>
    public static FrameRateMode Mode = Parse(Environment.GetEnvironmentVariable(EnvVars.FrameRate));

    /// <summary>"native" (or empty), "30", "60", "unlimited"; anything else is native.</summary>
    public static FrameRateMode Parse(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "30" => FrameRateMode.Fixed30,
        "60" => FrameRateMode.Fixed60,
        "unlimited" or "off" or "0" => FrameRateMode.Unlimited,
        _ => FrameRateMode.Native,
    };

    /// <summary>The option's value for a mode (<see cref="Parse"/>'s input).</summary>
    public static string Name(FrameRateMode m) => m switch
    {
        FrameRateMode.Fixed30 => "30", FrameRateMode.Fixed60 => "60", FrameRateMode.Unlimited => "unlimited", _ => "native",
    };

    /// <summary>Short label for the FPS line ("" for native).</summary>
    public static string Label => Mode switch
    {
        FrameRateMode.Fixed30 => "fixo 30", FrameRateMode.Fixed60 => "fixo 60", FrameRateMode.Unlimited => "sem limite", _ => "",
    };

    /// <summary>Vblanks per flip of the fixed modes (0: native or unlimited).</summary>
    internal static int Interval => Mode switch { FrameRateMode.Fixed30 => 2, FrameRateMode.Fixed60 => 1, _ => 0 };

    /// <summary>A display wait of <paramref name="count"/> vblanks as the mode wants it: at most the fixed interval.</summary>
    internal static uint Vblanks(uint count)
    {
        count = Math.Max(count, 1);
        int k = Interval;
        return k > 0 && count > k ? (uint)k : count;
    }

    /// <summary>Display waits are skipped (<see cref="FrameRateMode.Unlimited"/>).</summary>
    internal static bool NoWaits => Mode == FrameRateMode.Unlimited;

    /// <summary>Flips held to the fixed interval (they came sooner than the mode allows).</summary>
    public static long FlipsHeld;

    /// <summary>The shortest flip interval (vblanks) the early display signal may give in the native mode
    /// (Gpu/AdaptiveEarlySignal.HoldVblanks, set by Gxm for each display queue entry; 0 = none).</summary>
    public static volatile int EarlyHold;

    /// <summary>The shortest interval between two flips (vblanks, 0 = none): the fixed modes' interval; in the native mode
    /// the early display signal's hold (it must not make a game faster than with the completion signal: the console's
    /// pace); unlimited none.</summary>
    internal static int FlipInterval => FlipIntervalFor(Mode, EarlyHold);

    internal static int FlipIntervalFor(FrameRateMode mode, int earlyHold) => mode switch
    {
        FrameRateMode.Fixed30 => 2,
        FrameRateMode.Fixed60 => 1,
        FrameRateMode.Native => Math.Max(0, earlyHold),
        _ => 0,
    };
}

public sealed partial class Display : HleModule
{
    const int ERR_INVALID_VALUE = unchecked((int)0x80290001), ERR_INVALID_ADDR = unchecked((int)0x80290002);

    uint _base, _pitch, _format, _width, _height;
    long _lastSetVcount;
    bool _shownBase;
    /// <summary>A SCE_DISPLAY_SETBUF_IMMEDIATE flip waits for the next vblank when one was already set in this one. On the
    /// Vita an IMMEDIATE flip only moves the scanout pointer, and the panel shows at most one frame per vblank; what bounds
    /// a game that flips IMMEDIATE without any vblank wait (Unity's "don't sync": The Deer God, Akiba's Beat) is its GPU,
    /// which is never the brake here, so such a game would render 150-600 frames per second nobody sees. A game slower
    /// than the panel never has two flips in one vblank and is not touched. VITASHARP_DISPLAY_IMMEDIATE_PACE=0 turns it
    /// off; the unlimited frame rate mode skips it.</summary>
    static readonly bool ImmediateOnePerVblank = Environment.GetEnvironmentVariable(EnvVars.DisplayImmediatePace) is not ("0" or "off");
    long _lastFlipVcount = -1;
    /// <summary>
    /// A flip from a game thread waits until the GPU queue has run the present of the flip before it. The Vita's display
    /// controller reads the framebuffer while it scans it out, so what is on screen is never behind the guest; here a
    /// present reads guest memory when the GPU worker reaches it, and nothing else bounds how far a guest that draws
    /// with the CPU (no GXM, whose display queue and command throttle pace the others) runs ahead of a slow worker: the
    /// picture fell many frames behind, and showed (or a GPU dump recorded) memory of frames written long after the
    /// flip. One present in flight keeps it at most a frame behind, and a game that flips a buffer and then writes the
    /// other one never has that one read while it writes it. Flips of the GXM display queue are left alone: their
    /// callback runs once the frame's scene completed. VITASHARP_DISPLAY_PRESENT_WAIT=0 turns it off.
    /// </summary>
    static readonly bool PresentWait = Environment.GetEnvironmentVariable(EnvVars.DisplayPresentWait) is not ("0" or "off");
    /// <summary>The GPU queue sequence of the last game-thread present: host state of this session, not saved.</summary>
    [SaveState.SnapshotIgnore]
    long _lastPresentSeq = -1;
    public static long PresentWaits;
    public static long ImmediateFlipsPaced;

    /// <summary>True on the GXM display queue thread (<see cref="Gxm"/>): its callback's flips are submitted with
    /// <see cref="GpuQueue.SubmitFlip"/>.</summary>
    internal static bool OnDisplayQueue { get => t_onDisplayQueue; set => t_onDisplayQueue = value; }
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] static bool t_onDisplayQueue;
    /// <summary>The display queue thread: the game's last input read before it queued the frame being flipped.</summary>
    internal static long QueuedInputReadUs { set => t_queuedInputReadUs = value; }
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] static long t_queuedInputReadUs;

    [Hle("_sceDisplaySetFrameBuf")] // syscall: (pParam, sync, opt {pParam->size})
    [Hle("sceDisplaySetFrameBuf")]
    internal int SetFrameBuf(uint pParam, uint sync)
    {
#if VITASHARP_DEVELOPER
        Util.Developer.DevTrace.GuestFrame();
#endif

        // ksceDisplaySetFrameBufInternal (FW 3.74): sync is SCE_DISPLAY_SETBUF_IMMEDIATE (0) or NEXTFRAME (1)
        if (sync > 1)
        {
            return ErrorInvalidUpdateTiming;
        }

        if (pParam == 0)
        {
            return RemoveFrameBuf(sync);
        }

        uint size = GuestMemory.R32(pParam);
        if (size is not (0x18 or 0x1C))
        {
            return ERR_INVALID_VALUE; // SceDisplayFrameBuf or SceDisplayFrameBufExt
        }

        // the plane 0 record the compat framebuffer shares: a framebuffer set here is shown whole again
        // (ksceDisplaySetFrameBufInternal clears the record's destination rectangle, Display.Compat.cs)
        _compatPlaced = false;
        _base = GuestMemory.R32(pParam + 4);
        _pitch = GuestMemory.R32(pParam + 8);
        _format = GuestMemory.R32(pParam + 12);
        _width = GuestMemory.R32(pParam + 16);
        _height = GuestMemory.R32(pParam + 20);
        if (_base == 0) { if (Emu.IsShell) Emu.Vita.SetShellOverlay(null, VBlank.Count); return 0; }
        if (!_shownBase) { _shownBase = true; Log.Info($"Display: {Emu.Describe()} framebuffer 0x{_base:X8} {_width}x{_height} pitch {_pitch} format 0x{_format:X} in {Emu.Memory.FindBlock(_base)}"); }
        if (sync == 0 && ImmediateOnePerVblank && !FrameRate.NoWaits && _lastFlipVcount == VBlank.Count)
        {
            ImmediateFlipsPaced++;
            using (FrameLedger.Time(FrameLedger.Cat.GuestGpuWait)) VBlank.WaitFor(_lastFlipVcount + 1);
        }
        // fixed frame rate: a flip sooner than the interval waits for it (a 60 fps game held to 30); in the native mode
        // the early display signal's hold, so early never makes a game flip faster than the completion signal did
        if (FrameRate.FlipInterval is var k and > 0 && _lastFlipVcount >= 0 && VBlank.Count < _lastFlipVcount + k)
        {
            FrameRate.FlipsHeld++;
            using (FrameLedger.Time(FrameLedger.Cat.GuestGpuWait)) VBlank.WaitFor(_lastFlipVcount + k);
        }
        _lastSetVcount = _lastFlipVcount = VBlank.Count;
        NotePaceFlip(_lastFlipVcount);
        PresentCurrent();
        return 0;
    }

    /// <summary>
    /// sceDisplaySetFrameBuf(null, sync), as ksceDisplaySetFrameBufInternal (FW 3.74 display.skprx 0x16466675, study
    /// only) does it: an IMMEDIATE removal of a plane that has had a framebuffer is refused (0x80290006: its record
    /// keeps the pitch, so only a plane never set may go at once); otherwise the record loses its framebuffer and, when
    /// the process owns the plane (it is in front), the plane's IFTU unit gets an input without a framebuffer at the next
    /// vblank: the screen goes black, the shell's overlay still over it.
    /// </summary>
    int RemoveFrameBuf(uint sync)
    {
        if (sync == 0 && _pitch != 0)
        {
            return ErrorInvalidUpdateTiming;
        }

        _base = 0;
        _compatPlaced = false;
        _lastSetVcount = VBlank.Count;
        if (Emu.IsShell)
        {
            Emu.Vita.SetShellOverlay(null, VBlank.Count);
        }

        PresentCurrent();
        return 0;
    }

    /// <summary>What the process set last (<see cref="Current"/>, placed by <see cref="CurrentPlacement"/>) goes to the
    /// screen when the process is in front.</summary>
    void PresentCurrent()
    {
        // the display shows the foreground process (the shell, or the application it launched); a process in the
        // background keeps flipping its buffers, and what it last set comes back on screen when it is in front again.
        // A system program in front draws into the shell's shared framebuffer: the shell shows that frame with its own
        // layers over it (SceSharedFb), so the shell's frames stay on screen.
        // The shell showing a frame of its own while an application in front shows its own frames is the shell's overlay
        // plane (its on-screen keyboard, notifications): blended over that application's frames (VitaSystem.ShellOverlay).
        // An application the power save mode suspended flips nothing to blend over: the shell's screen lock is the picture.
        if (!Emu.IsForeground && !(Emu.IsShell && (Emu.Vita.Power.ApplicationHeld || SharedFb.ComposesForeground(Emu))))
        {
            if (Emu.IsShell)
            {
                Emu.Vita.SetShellOverlay(Current, _lastSetVcount);
            }

            return;
        }

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        bool lit = Emu.Vita.Power.PanelLit; // off or in standby: the program flips on, the panel is dark
        var present = new PresentCommand
        {
            // no framebuffer (_base 0): the renderer shows a black screen
            Frame = _base == 0 || !lit ? default : new DisplayFrame(_base, _pitch, _width, _height, (DisplayPixelFormat)_format),
            Placement = lit ? CurrentPlacement : null,
            Overlay = Emu.IsShell || !lit ? null : Emu.Vita.ShellOverlay(_lastSetVcount),
            Flip = FramesPresented,
            VBlank = _lastSetVcount,
            GuestUs = GuestClock.Microseconds,
            HostTicks = now,
            InputReadUs = t_onDisplayQueue ? t_queuedInputReadUs : Input.InputLatency.LastReadUs,
        };
        // the GXM display queue's callback flips a frame whose rendering is done: the flip is not ordered behind the
        // work the game queued since (a later scene into this very buffer, waiting for this flip: GpuQueue.SubmitFlip)
        if (t_onDisplayQueue)
        {
            Emu.Gpu.SubmitFlip(present);
        }
        else
        {
            if (PresentWait && _lastPresentSeq >= 0 && Emu.Gpu.Completed < _lastPresentSeq)
            {
                PresentWaits++;
                Emu.Gpu.WaitFor(_lastPresentSeq);
            }

            _lastPresentSeq = Emu.Gpu.Submit(present);
        }

        PresentTimes[FramesPresented & (PresentTimes.Length - 1)] = now;
        VitaSharp.Core.Util.FrameLedger.OnPresent(FramesPresented, Emu.Kernel);
        VitaSharp.Core.Util.StartupMeter.OnPresent();
        if (BootPhases.Recording)
        {
            LogBootPhases();
        }

        VitaSharp.Core.Util.GcWindow.OnPresent(FramesPresented);
        VitaSharp.Core.Util.GcPacer.OnPresent();
        FramesPresented++;
        Presented?.Invoke();
    }

    /// <summary>The first frame of the session: the PERF boot phases line, with this process's guest threads.</summary>
    private void LogBootPhases()
    {
        var threads = new List<BootPhases.GuestThreadTime>();
        foreach (GuestThread t in Emu.Kernel.Threads.ToArray())
        {
            Cpu.CpuCore core = t.Core;
            long hle = Volatile.Read(ref core.NativeHleTicks);
            threads.Add(new BootPhases.GuestThreadTime(t.Name, Volatile.Read(ref core.NativeTicks) - hle, hle, Volatile.Read(ref core.HostJitTicks),
                Volatile.Read(ref core.BlockCycles), Volatile.Read(ref core.ChargedCycles)));
        }

        var charges = new List<BootPhases.HleCharge>();
        foreach (Hle.HleFunction f in Emu.Hle.Functions)
        {
            if (f.CallCount > 0)
            {
                charges.Add(new BootPhases.HleCharge(f.Name, f.CallCount, f.ChargedCycles));
            }
        }

        if (BootPhases.TakeLine(threads, charges) is { } line)
        {
            Log.Info(line);
        }
    }

    /// <summary>The process has set a framebuffer (it is showing frames).</summary>
    internal bool HasFrame => _base != 0;

    /// <summary>The framebuffer the process set last (what is on screen while it is in front).</summary>
    internal DisplayFrame? Current => _base == 0 ? null : new DisplayFrame(_base, _pitch, _width, _height, (DisplayPixelFormat)_format);

    /// <summary>The process came to the foreground: its last framebuffer is shown again right away.</summary>
    internal void Represent()
    {
        if (_base == 0)
        {
            return;
        }

        bool lit = Emu.Vita.Power.PanelLit;
        Emu.Gpu.Submit(new PresentCommand
        {
            Frame = lit ? new DisplayFrame(_base, _pitch, _width, _height, (DisplayPixelFormat)_format) : default,
            Placement = lit ? CurrentPlacement : null,
        });
    }

    public static long FramesPresented;
    /// <summary>Frames that reached the screen: the flips plus the pictures the display's scanout showed of a CPU
    /// framebuffer the program changed without a flip (<see cref="DisplayScanout"/>). The frame rate on screen counts
    /// these; the guest's own frame count (<see cref="FramesPresented"/>) does not.</summary>
    public static long FramesShown => FramesPresented + Interlocked.Read(ref DisplayScanout.Frames);
    /// <summary>Called on the presenting guest thread after each frame the foreground process shows (the Android app
    /// reports the frame's work duration to its performance hint session here). Must be cheap and must not throw.</summary>
    public static Action? Presented;
    /// <summary>Host timestamps of the last 8192 presented frames, indexed by frame number (profiling).</summary>
    public static readonly long[] PresentTimes = new long[8192];
    public static int FrameSleepMs;


    [Hle("_sceDisplayGetFrameBuf")] // syscall: (pParam, sync, opt {pParam->size})
    [Hle("sceDisplayGetFrameBuf")]
    int GetFrameBuf(uint pParam, uint sync)
    {
        if (pParam == 0) return ERR_INVALID_ADDR;
        uint size = GuestMemory.R32(pParam);
        if (size is not (0x18 or 0x1C)) return ERR_INVALID_VALUE;
        if (size == 0x1C) GuestMemory.W32(pParam + 0x18, 0x00100000); // flags: bilinear filter (what the driver uses for 0x18 structs)
        GuestMemory.W32(pParam + 4, _base);
        GuestMemory.W32(pParam + 8, _pitch);
        GuestMemory.W32(pParam + 12, _format);
        GuestMemory.W32(pParam + 16, _width);
        GuestMemory.W32(pParam + 20, _height);
        return 0;
    }

    [Hle] int sceDisplayGetRefreshRate(Ptr<float> rate) { rate.TrySet(59.94005f); return 0; }
    [Hle] uint sceDisplayGetVcount() => (uint)VBlank.Count;
    [Hle] int sceDisplayGetPrimaryHead() => 0;

    [Hle("_sceDisplayGetMaximumFrameBufResolution")]
    [Hle("sceDisplayGetMaximumFrameBufResolution")]
    int GetMaxRes(Ptr<int> w, Ptr<int> h) { w.TrySet(960); h.TrySet(544); return 0; }

    // display waits go through the per-game frame rate mode (FrameRate): fixed modes cap the vblanks a wait asks for,
    // unlimited skips them
    [Hle(Cost = HleCost.SchedulerWait)] int sceDisplayWaitVblankStart() { if (!FrameRate.NoWaits) VBlank.WaitNext(); return 0; }
    [Hle(Cost = HleCost.SchedulerWait, CallbackWait = true)] int sceDisplayWaitVblankStartCB() { if (!FrameRate.NoWaits) VBlank.WaitNext(); RunCallbacks(); return 0; }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceDisplayWaitVblankStartMulti(uint count)
    {
        if (!FrameRate.NoWaits) VBlank.DisplayWait(VBlank.Count + FrameRate.Vblanks(count));
        return 0;
    }

    [Hle(Cost = HleCost.SchedulerWait, CallbackWait = true)] int sceDisplayWaitVblankStartMultiCB(uint count) { sceDisplayWaitVblankStartMultiThroughEntry(count); RunCallbacks(); return 0; }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceDisplayWaitSetFrameBuf()
    {
        NotePaceWait(1);
        if (!FrameRate.NoWaits)
        {
            VBlank.WaitFor(_lastSetVcount + 1);
        }

        return 0;
    }

    [Hle(Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceDisplayWaitSetFrameBufCB()
    {
        NotePaceWait(1);
        if (!FrameRate.NoWaits)
        {
            VBlank.WaitFor(_lastSetVcount + 1);
        }

        RunCallbacks();
        return 0;
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceDisplayWaitSetFrameBufMulti(uint count)
    {
        NotePaceWait(count);
        if (!FrameRate.NoWaits)
        {
            VBlank.DisplayWait(_lastSetVcount + FrameRate.Vblanks(count));
        }

        return 0;
    }

    [Hle(Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceDisplayWaitSetFrameBufMultiCB(uint count)
    {
        NotePaceWait(count);
        if (!FrameRate.NoWaits)
        {
            VBlank.DisplayWait(_lastSetVcount + FrameRate.Vblanks(count));
        }

        RunCallbacks();
        return 0;
    }

    /// <summary>On hardware the callbacks notified during a *CB wait run inside the wait, before it returns.</summary>
    static void RunCallbacks()
    {
        if (GuestThread.Current is { CanRunCallbacks: true } t && Volatile.Read(ref t.PendingCallbacks) > 0)
            t.CallbackProcessor?.Invoke(t);
    }

    // ---- vblank start callbacks: a host thread observes the vblank clock (it never advances guest time, which matters in
    // turbo mode) and notifies every registered callback once per vblank; they run when the owner enters a *CB wait or
    // calls sceKernelCheckCallback.

    readonly System.Collections.Concurrent.ConcurrentDictionary<int, Callback> _vblankCallbacks = new();
    Thread? _vblankNotifier;

    [Hle]
    int sceDisplayRegisterVblankStartCallback(int uid)
    {
        var cb = K.Objects.Get<Callback>(uid);
        if (cb == null) return ERR_INVALID_VALUE;
        _vblankCallbacks[uid] = cb;
        lock (_vblankCallbacks)
        {
            if (_vblankNotifier == null)
            {
                _vblankNotifier = new Thread(VblankNotifierLoop) { IsBackground = true, Name = "VBlank notifier" };
                _vblankNotifier.Start();
            }
        }
        return 0;
    }

    [Hle] int sceDisplayUnregisterVblankStartCallback(int uid) => _vblankCallbacks.TryRemove(uid, out _) ? 0 : ERR_INVALID_VALUE;

    void VblankNotifierLoop()
    {
        long last = VBlank.Count;
        while (Emu.Running || Emu.MainModule == null)
        {
            // phones: sleep to the next vblank instead of waking 1000 times a second (turbo mode, which moves the
            // clock forward, and a paused emulation keep the 1 ms poll)
            long wait = HostTuning.AvoidBusyWaits && !GuestClock.Turbo && !GuestClock.Frozen ? VBlank.HostTicksUntil(last + 1) : 0;
            if (wait > Stopwatch.Frequency / 1000) PreciseSleep.Microseconds(Math.Min(wait, Stopwatch.Frequency / 10) * 1_000_000 / Stopwatch.Frequency);
            else Thread.Sleep(1);
            long now = VBlank.Count;
            if (now <= last) continue;
            int n = (int)Math.Min(now - last, 4);
            last = now;
            foreach (var (uid, cb) in _vblankCallbacks)
            {
                if (K.Objects.Get<Callback>(uid) == null) { _vblankCallbacks.TryRemove(uid, out _); continue; }
                for (int i = 0; i < n; i++) cb.Notify(0);
            }
        }
    }

    // ---- display "Internal" variants (SceDisplayUser: head + framebuffer slot). VitaSharp has only head 0 (LCD/OLED)
    // and slot 0 (the game); slot 1 (LiveArea overlay) is accepted and ignored.

    const int ERR_INVALID_HEAD = unchecked((int)0x80290000), ERR_INVALID_UPDATETIMING = unchecked((int)0x80290006);

    [Hle] int sceDisplayGetVcountInternal(int display) => display == 0 ? (int)VBlank.Count : ERR_INVALID_HEAD;

    /// <summary>Inferred: (head, fb_idx, SceDisplayFrameBuf *pParam, sync), the _sceDisplayGetFrameBufInternal arguments without opt.</summary>
    [Hle]
    int sceDisplayGetFrameBufInternal(int head, int index, uint pParam, uint sync)
    {
        if (head != 0) return ERR_INVALID_HEAD;
        if (pParam == 0) return ERR_INVALID_ADDR;
        if (sync > 1) return ERR_INVALID_UPDATETIMING;
        if (index == 0) return GetFrameBufThroughEntry(pParam, sync);
        uint size = GuestMemory.R32(pParam);
        if (size is not (0x18 or 0x1C)) return ERR_INVALID_VALUE;
        GuestMemory.Fill(pParam + 4, 0, size - 4);
        return 0;
    }

    /// <summary>Inferred: (head, fb_idx, const SceDisplayFrameBuf *pParam, sync).</summary>
    [Hle]
    int sceDisplaySetFrameBufInternal(int head, int index, uint pParam, uint sync)
    {
        // head 0 is the handheld's screen, head 1 the external (HDMI) output: libpaf sets every frame on both. Nothing
        // is connected to head 1, so its framebuffer is checked and not shown.
        if (head is not (0 or 1)) return ERR_INVALID_HEAD;
        if (sync > 1) return ERR_INVALID_UPDATETIMING;
        if (head == 0 && index == 0) return SetFrameBufThroughEntry(pParam, sync);
        if (pParam != 0 && GuestMemory.R32(pParam) is not (0x18 or 0x1C)) return ERR_INVALID_VALUE;
        return 0;
    }

    /// <summary>Inferred: (head, SceDisplayResolutionInfo *info). Info (0x1C): size, screen_mode, width, height,
    /// output_format, scan_mode, fps (float).</summary>
    [Hle]
    [Hle("_sceDisplayGetResolutionInfoInternal")] // syscall: (head, info, opt {info->size})
    int sceDisplayGetResolutionInfoInternal(int head, uint info)
    {
        if (head != 0) return ERR_INVALID_HEAD;
        if (info == 0) return ERR_INVALID_ADDR;
        if (GuestMemory.R32(info) != 0x1C) return ERR_INVALID_VALUE;
        GuestMemory.W32(info + 0x04, 0);   // SCE_DISPLAY_SCREENMODE_INTERNAL_960X544
        GuestMemory.W32(info + 0x08, 960);
        GuestMemory.W32(info + 0x0C, 544);
        GuestMemory.W32(info + 0x10, 0);   // output format
        GuestMemory.W32(info + 0x14, 0);   // progressive
        GuestMemory.Write(info + 0x18, 59.94005f);
        return 0;
    }
}

public sealed partial class Ctrl : HleModule
{
    /// <summary>libctrl's calls are syscalls into the controller driver (SceCtrl, FW 3.74): Peek, the sampling mode, the
    /// rapid-fire rules and the light bar take the driver's mutex and copy or store, a kernel entry. Only the Read*
    /// calls wait for the next sample (the driver's read waits on its sampling event flag), and they declare the
    /// scheduler wait.</summary>
    public override HleCost DefaultCost => HleCost.KernelEntry;

    uint _samplingMode;
    long _lastRead;
    bool _psDown;
    /// <summary>The guest's reads of each port so far (<see cref="IGuestReadInput"/>): part of the save state, so a
    /// re-run from it counts on from the same read.</summary>
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: counted from 0 (their captures play back by guest time)
    long[] _padReads = new long[8];

    /// <summary>The number of this read of <paramref name="port"/> (1 = the first).</summary>
    internal static long NextRead(ref long[] reads, int port)
    {
        if ((uint)port >= (uint)reads.Length)
        {
            // a state of an earlier build has none
            System.Threading.Interlocked.CompareExchange(ref reads, new long[Math.Max(8, port + 1)], reads);
            if ((uint)port >= (uint)reads.Length)
            {
                return 0;
            }
        }

        return System.Threading.Interlocked.Increment(ref reads[port]);
    }
    [VitaSharp.Core.SaveState.SnapshotIgnore] // a lookup cache
    SystemServicesVsh? _kernelServices;

    /// <summary>The kernel side of the controller driver (its emulation slots), looked up once.</summary>
    SystemServicesVsh KernelServices => _kernelServices ??= Emu.Hle.Modules.OfType<SystemServicesVsh>().First();

    /// <summary>The buttons nobody reads while the display is off (ScePower 0x8100644C): all but PS, POWER and the
    /// volume.</summary>
    private const VitaButtons DisplayOffMask = (VitaButtons)0x0400FFFF | VitaButtons.L2 | VitaButtons.R2;

    /// <summary>The buttons and sticks this process sees: the host's for the foreground process, nothing for a process in
    /// the background. The PS button is a system button: a press seen by the shell's reads (whatever process is in
    /// front) is handed to the system (<see cref="Kernel.VitaSystem.OnPsButton"/>); applications never see it.</summary>
    ControllerState State(int port)
    {
        ControllerState s;
        long read = NextRead(ref _padReads, port);
        if (PsTv && port >= 1 && Emu.Host.Input is Host.IMultiControllerInput multi)
        {
            // a PS TV: the guest's port n (1-4) is the host's n-th controller; one not connected is neutral
            s = port > Math.Clamp(multi.ControllerCount, 0, 4) ? ControllerState.Neutral
                : multi is IGuestReadInput numbered ? numbered.GetPad(port - 1, read) : multi.GetPad(port - 1);
        }
        else if (Emu.Host.Input is IGuestReadInput ordered)
        {
            s = ordered.GetController(port, read);
        }
        else
        {
            s = Emu.Host.Input?.GetController(port) ?? ControllerState.Neutral;
        }

        if (!PsTv)
        {
            s.Buttons &= ~(VitaButtons.L2 | VitaButtons.R2);
        }

        if (!Emu.Vita.Power.DisplayOn)
        {
            s.Buttons &= ~DisplayOffMask;
        }

        bool ps = (s.Buttons & VitaButtons.PsButton) != 0;
        ControllerState delivered;
        if (Emu.IsShell)
        {
            // the press itself reaches the shell as a power event (Kernel.PowerButtonTracker)
            if (ps && !_psDown)
            {
                Emu.Vita.OnPsButton();
            }

            _psDown = ps;
            // POWER reaches the shell as ScePower's events (Kernel.SystemPower), not as a controller bit
            s.Buttons &= ~VitaButtons.PowerButton;
            delivered = Emu.IsForeground || Emu.Vita.ButtonsClaimedByShell() ? s : ShellInBackgroundState(s);
        }
        else
        {
            delivered = ApplicationState(s);
        }

        LogRoute(port, s.Buttons, delivered.Buttons);
        return delivered;
    }

    /// <summary>The volume + and - buttons: the shell reads them whatever process is in front (its volume bar).</summary>
    private const VitaButtons VolumeButtons = VitaButtons.VolumeUp | VitaButtons.VolumeDown;

    /// <summary>What the shell reads of the host state <paramref name="host"/> while another process is in front and the
    /// shell claims no button: only the volume buttons. The FW 3.74 sampler (SceCtrl FUN_8100107c, the per-process
    /// loop) writes a shell-privileged process's buffer with the buttons unmasked whatever process is in front (an
    /// application in the background gets only SCE_CTRL_INTERCEPTED), and the shell's volume code
    /// (shell.self FUN_8114547a) steps the system volume from them over any application. The other buttons stay
    /// neutral as before: the shell's own pages are not driven from the background.</summary>
    static ControllerState ShellInBackgroundState(ControllerState host)
    {
        ControllerState neutral = ControllerState.Neutral;
        neutral.Buttons = host.Buttons & VolumeButtons;
        return neutral;
    }

    /// <summary>What the application process reads of the host state <paramref name="host"/>. As the FW 3.74 driver
    /// (SceCtrl FUN_81003ef8 and the sampler): a process in the background reads nothing; one that intercepts its
    /// buttons (sceCtrlSetButtonIntercept(1)) reads only SCE_CTRL_INTERCEPTED (0x10000) and its sticks; a change of the
    /// intercept asked while buttons are down waits until every button is released (the button that opened or closed
    /// the system keyboard never reaches the application); until then an interception being turned on still shows the
    /// buttons, with the INTERCEPTED bit.</summary>
    ControllerState ApplicationState(ControllerState host)
    {
        if (!Emu.IsForeground || Emu.Vita.Power.Menu.IsOpen)
        {
            return ControllerState.Neutral; // in the background, or the system's power menu has the buttons
        }

        host.Buttons &= ~(VitaButtons.PsButton | VitaButtons.PowerButton | VitaButtons.VolumeUp | VitaButtons.VolumeDown); // system buttons: applications never see them
        if (_interceptChangePending && host.Buttons == 0)
        {
            _interceptOn = _interceptPendingValue;
            _interceptChangePending = false;
            Log.Info($"[ctrl] {Emu.Describe()}: button intercept {(_interceptOn ? "on" : "off")} (applied after the buttons were released)");
        }

        Emu.InterceptsButtons = _interceptOn || _interceptChangePending;
        if (_interceptOn)
        {
            host.Buttons = VitaButtons.Intercepted;
            return host;
        }

        if (_interceptChangePending)
        {
            host.Buttons |= VitaButtons.Intercepted;
            return host;
        }

        return Emu.Vita.ButtonsClaimedByShell() ? ControllerState.Neutral : host;
    }

    /// <summary>The "Gravar tudo" log of where the buttons go: one line per change of the host buttons this process reads
    /// (a press or a release), with what the process got, whether it is in front, whether the shell's overlay claims the
    /// buttons and this process's intercept. Under <see cref="MaxRouteLines"/> lines per process.</summary>
    void LogRoute(int port, VitaButtons host, VitaButtons delivered)
    {
        if (port != 0 || host == _lastRoutedHost || _routeLines >= MaxRouteLines)
        {
            return;
        }

        _lastRoutedHost = host;
        _routeLines++;
        Log.Info(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[ctrl] route {Emu.Describe()}{(Emu.IsShell ? " shell" : "")}: host 0x{(uint)host:X} -> delivered 0x{(uint)delivered:X}, {(Emu.IsForeground ? "in front" : "background")}, shell claims {(Emu.Vita.ButtonsClaimedByShell() ? "yes" : "no")}, intercept {(_interceptOn ? "on" : "off")}{(_interceptChangePending ? (_interceptPendingValue ? " (on pending release)" : " (off pending release)") : "")}"));
    }

    /// <summary>Lines <see cref="LogRoute"/> writes per process at most.</summary>
    internal const int MaxRouteLines = 400;

    [VitaSharp.Core.SaveState.SnapshotIgnore] // diagnostics only
    VitaButtons _lastRoutedHost;
    [VitaSharp.Core.SaveState.SnapshotIgnore] // diagnostics only
    int _routeLines;

    /// <summary>sceCtrlSetButtonIntercept's state of this process (SceCtrl 3.74 per-process data +0x2C applied, +0x2D
    /// and +0x28 the change waiting for the release).</summary>
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: no interception
    bool _interceptOn;
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: no interception
    bool _interceptChangePending;
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: no interception
    bool _interceptPendingValue;

    /// <summary>Which sceCtrl buffer API family is reading: <c>Ext</c> = the *Ext / *2 functions (report the system
    /// bits above 0xFFFF), <c>V2</c> = the "2" functions (sceCtrl*Buffer*2, *Ext2).</summary>
    [Flags]
    internal enum Api { Standard = 0, Ext = 1, V2 = 2 }

    /// <summary>
    /// Converts the host state (the handheld's L/R shoulder buttons arrive as LTRIGGER/RTRIGGER) into the buttons word
    /// one sceCtrl API family reports. The original functions (sceCtrlPeek/ReadBuffer*, including *Ext) report the
    /// shoulders as SCE_CTRL_LTRIGGER/RTRIGGER (0x100/0x200) and have no L3/R3. The "2" functions are the PS TV aware
    /// ones: per vita-headers they "bind L/R trigger value to L1/R1 instead of LTRIGGER/RTRIGGER", so the shoulders are
    /// SCE_CTRL_L1/R1 (0x400/0x800), 0x100/0x200 are the DualShock L2/R2 and L3/R3 exist (Vita3K ctrl.cpp, is_v2
    /// bindings). PS2 ports (God of War Collection) read L/R only as L1/R1 through sceCtrlReadBufferPositive2.
    /// SceCtrl 3.74 does the same: its original functions keep 0xFFFFF0F9 of the driver's word and move 0x400/0x800 to
    /// 0x100/0x200, so L2 and R2 exist in the "2" functions only.
    /// </summary>
    internal static uint MapButtons(uint host, Api api)
    {
        const uint Shoulders = (uint)(VitaButtons.LTrigger | VitaButtons.RTrigger);
        if ((api & Api.Ext) == 0) host &= 0xFFFF; // standard buttons only
        const uint Triggers = (uint)(VitaButtons.L2 | VitaButtons.R2);
        uint triggers = (host & Triggers) >> 20; // L2 -> 0x100, R2 -> 0x200
        host &= ~Triggers;
        if ((api & Api.V2) == 0) return host & ~(uint)(VitaButtons.L3 | VitaButtons.R3 | VitaButtons.L1 | VitaButtons.R1);
        return (host & ~Shoulders) | ((host & Shoulders) << 2) | triggers; // LTRIGGER 0x100 -> L1 0x400, RTRIGGER 0x200 -> R1 0x800
    }

    /// <summary>
    /// One port's ring of samples, as the controller driver keeps it (SceCtrl 3.74): the sampler writes a sample per
    /// vblank at the head of a 64-entry ring (FUN_8100107c, the per-process loop: head = (head + 1) % 64, the read
    /// cursor pushed on when the head reaches it, so at most 63 are unread). sceCtrlReadBuffer* (SceCtrlForDriver
    /// 0x9B96A1AA) waits for the port's sampling event flag only when no sample came since its previous read, then
    /// hands over min(n, unread) samples, the newest n of them, oldest first, each with its own timestamp, and moves
    /// the cursor to the head; sceCtrlPeekBuffer* (0xEA1D3A34) copies the newest n, oldest first, without waiting or
    /// moving the cursor. Each sample keeps its vblank (rapid fire and the driver's button emulation are per sample);
    /// the buttons and sticks are the host's at the call.
    /// </summary>
    sealed class PadRing
    {
        public const int Size = 64;
        public readonly long[] Vblanks = new long[Size];
        public readonly ulong[] TimeStamps = new ulong[Size];
        /// <summary>Samples taken so far; the newest is at (Written - 1) % Size.</summary>
        public long Written;
        /// <summary>Samples a Read has handed over (or skipped) so far: the driver's read cursor.</summary>
        public long ReadUpTo;
        /// <summary>The vblank sampled last (-1: none yet).</summary>
        public long LastVblank = -1;
        public ulong LastTimeStamp;
        /// <summary>The vblank the previous Read returned at (-1: none yet; a Read waits for a vblank after it).</summary>
        public long LastRead = -1;
        public CtrlReadStats Stats;
    }

    /// <summary>What one process's reads of one port asked for and got (the periodic "ctrl reads" log line).</summary>
    internal struct CtrlReadStats
    {
        public long Reads;
        public uint ReadAsked;
        public int ReadReturned;
        public long Peeks;
        public uint PeekAsked;
        public int PeekReturned;
        /// <summary>Unread samples a Read did not hand over because its n was smaller (the driver moves the cursor to
        /// the head anyway).</summary>
        public long SkippedBeyondCount;
    }

    /// <summary>Guest ports with a ring (0-4: the handheld's ports 0 and 1, a PS TV's 1-4).</summary>
    const int RingPorts = 5;

    /// <summary>The ports' samples: rebuilt from the next call on after a state load.</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore]
    readonly PadRing?[] _padRings = new PadRing?[RingPorts];

    /// <summary>This process's reads of guest port <paramref name="port"/> (tests, the log).</summary>
    internal CtrlReadStats ReadStats(int port) => (uint)port < RingPorts && _padRings[port] is { } ring ? ring.Stats : default;

    /// <summary>The periodic "ctrl reads" lines: one per port this process read.</summary>
    internal IEnumerable<string> ReadStatsLines()
    {
        for (int port = 0; port < RingPorts; port++)
        {
            if (_padRings[port] is not { } ring || (ring.Stats.Reads == 0 && ring.Stats.Peeks == 0))
            {
                continue;
            }

            CtrlReadStats stats = ring.Stats;
            yield return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"ctrl reads {Emu.Describe()} port {port}: Read n asked {stats.ReadAsked}, returned {stats.ReadReturned} (last; {stats.Reads} reads), Peek n asked/returned {stats.PeekAsked}/{stats.PeekReturned} ({stats.Peeks} peeks), samples skipped beyond n {stats.SkippedBeyondCount}");
        }
    }

    /// <summary>The ring of guest port <paramref name="guestPort"/>, sampled up to vblank <paramref name="vblankNow"/>:
    /// a sample per vblank since the last one taken (at most a ring's worth), the newest stamped now and each older one
    /// a period before the next. A fresh ring (the first call, or after a state load moved the clock back) is filled
    /// with the 64 vblanks up to now, as the driver's ring is full of the samples since the process started.</summary>
    PadRing SampledRing(int guestPort, long vblankNow, ulong now)
    {
        PadRing ring = _padRings[guestPort] ??= new PadRing();
        if (ring.LastVblank > vblankNow || ring.LastRead > vblankNow)
        {
            CtrlReadStats stats = ring.Stats;
            ring = _padRings[guestPort] = new PadRing();
            ring.Stats = stats;
        }

        long first = ring.LastVblank < 0 ? vblankNow - (PadRing.Size - 1) : Math.Max(ring.LastVblank + 1, vblankNow - (PadRing.Size - 1));
        for (long vblank = first; vblank <= vblankNow; vblank++)
        {
            ulong back = (ulong)(vblankNow - vblank) * 16667UL;
            ulong stamp = now > back ? now - back : 0UL;
            if (ring.Written > 0 && stamp <= ring.LastTimeStamp)
            {
                stamp = ring.LastTimeStamp + 1;
            }

            int slot = (int)(ring.Written % PadRing.Size);
            ring.Vblanks[slot] = vblank;
            ring.TimeStamps[slot] = stamp;
            ring.LastTimeStamp = stamp;
            ring.Written++;
        }

        ring.LastVblank = vblankNow;
        if (ring.Written - ring.ReadUpTo > PadRing.Size - 1)
        {
            ring.ReadUpTo = ring.Written - (PadRing.Size - 1); // the sampler pushes the cursor on: at most 63 unread
        }

        return ring;
    }

    /// <summary>Writes <paramref name="count"/> samples of <paramref name="ring"/> from sample number
    /// <paramref name="first"/> on (oldest first) to <paramref name="dst"/>, with the host state of host port
    /// <paramref name="port"/>.</summary>
    void WriteData(uint dst, PadRing ring, long first, int count, bool negative, int port, Api api)
    {
        var s = State(port);
        for (int i = 0; i < count; i++)
        {
            uint p = dst + (uint)i * 32;
            int slot = (int)((first + i) % PadRing.Size);
            long vblank = ring.Vblanks[slot];
            GuestMemory.Fill(p, 0, 32);
            if (PsTv && port != 0 && (api & Api.V2) != 0)
            {
                // the pressure bytes (+16..+27): SceDs3 3.74 fills L2's and R2's and zeroes the others, and SceCtrl hands them to
                // the "2" functions only. Port 0 takes port 1's buttons and sticks, not its pressures.
                GuestMemory.Write(p + 20, s.L2Pressure);
                GuestMemory.Write(p + 21, s.R2Pressure);
            }

            GuestMemory.Write(p, ring.TimeStamps[slot]);
            uint hostButtons = (uint)s.Buttons;
            byte leftX = s.Lx;
            byte leftY = s.Ly;
            byte rightX = s.Rx;
            byte rightY = s.Ry;
            if (port == 0)
            {
                // the driver's analog and button emulation (ksceCtrlSetAnalogEmulation/SetButtonEmulation) is merged
                // into port 0's samples
                KernelServices.CtrlApplyEmulation(vblank, ref hostButtons, ref leftX, ref leftY, ref rightX, ref rightY);
            }

            uint buttons = MapButtons(ApplyRapidFire(hostButtons, vblank), api);
            if (buttons != 0)
            {
                VitaSharp.Core.Util.Log.Debug($"ctrl port {port} buttons 0x{buttons:X} -> 0x{p:X8}");
            }

            GuestMemory.W32(p + 8, negative ? ~buttons : buttons);
            bool analog = _samplingMode != 0;
            GuestMemory.Write(p + 12, analog ? leftX : (byte)128);
            GuestMemory.Write(p + 13, analog ? leftY : (byte)128);
            GuestMemory.Write(p + 14, analog ? rightX : (byte)128);
            GuestMemory.Write(p + 15, analog ? rightY : (byte)128);
        }
    }

    /// <summary>The bookkeeping every Peek and Read does first (the input-wait detector, the latency log).</summary>
    void NoteRead(uint count, string function)
    {
        if (Input.InputWaitMonitor.Active)
        {
            Input.InputWaitMonitor.CtrlRead();
        }

        Input.InputLatency.ControllerRead(Emu.Pid, Emu.TitleId, function, count);
        if (Emu.IsForeground)
        {
            Input.InputLatency.GuestRead(Input.InputLatency.NowUs);
        }
    }

    /// <summary>sceCtrlPeekBuffer* of guest port <paramref name="guestPort"/> (host port <paramref name="port"/>): the
    /// newest n samples, oldest first, without waiting and without moving the read cursor (SceCtrlForDriver
    /// 0xEA1D3A34: start = head - n). Need for Speed Most Wanted peeks 2 samples into a 2-entry buffer.</summary>
    int Peek(int guestPort, int port, uint data, uint count, bool negative, Api api, [System.Runtime.CompilerServices.CallerMemberName] string function = "")
    {
        if (data == 0)
        {
            return ERR_INVALID_ARG;
        }

        if (count == 0)
        {
            return 0;
        }

        NoteRead(count, function);
        count = Math.Min(count, MaxSamples);
        int returned = (int)count;
        lock (_padRings)
        {
            PadRing ring = SampledRing(RingPort(guestPort), VBlank.Count, Emu.Kernel.ProcessTimeUs);
            WriteData(data, ring, ring.Written - returned, returned, negative, port, api);
            ring.Stats.Peeks++;
            ring.Stats.PeekAsked = count;
            ring.Stats.PeekReturned = returned;
        }

        return returned;
    }

    /// <summary>sceCtrlReadBuffer* of guest port <paramref name="guestPort"/> (host port <paramref name="port"/>), as
    /// SceCtrlForDriver 0x9B96A1AA: waits for the port's next sample only when none came since this port's previous
    /// read (the sampling event flag), then hands over min(n, unread) samples, the newest of the unread ones, oldest
    /// first, and moves the cursor to the head. A game that reads 8 at 30 Hz gets 2 per call, as on the Vita.</summary>
    int Read(int guestPort, int port, uint data, uint count, bool negative, Api api, [System.Runtime.CompilerServices.CallerMemberName] string function = "")
    {
        int ringPort = RingPort(guestPort);
        long target;
        lock (_padRings)
        {
            bool freshModule = Array.TrueForAll(_padRings, static existing => existing == null);
            PadRing waiting = SampledRing(ringPort, VBlank.Count, Emu.Kernel.ProcessTimeUs);
            if (freshModule && _lastRead > 0 && _lastRead <= VBlank.Count)
            {
                waiting.LastRead = _lastRead; // the first read after a state load: the state's last read waits as before
            }

            target = Math.Max(waiting.LastRead + 1, VBlank.Count);
        }

        long vblankNow = VBlank.WaitFor(target);
        _lastRead = vblankNow;
        if (data == 0)
        {
            return ERR_INVALID_ARG;
        }

        if (count == 0)
        {
            return 0;
        }

        NoteRead(count, function);
        count = Math.Min(count, MaxSamples);
        int returned;
        lock (_padRings)
        {
            PadRing ring = SampledRing(ringPort, VBlank.Count, Emu.Kernel.ProcessTimeUs); // up to now: another thread may have sampled past vblankNow
            ring.LastRead = vblankNow;
            long unread = ring.Written - ring.ReadUpTo;
            returned = (int)Math.Min(count, unread);
            WriteData(data, ring, ring.Written - returned, returned, negative, port, api);
            ring.Stats.SkippedBeyondCount += unread - returned;
            ring.ReadUpTo = ring.Written;
            ring.Stats.Reads++;
            ring.Stats.ReadAsked = count;
            ring.Stats.ReadReturned = returned;
        }

        return returned;
    }

    /// <summary>The ring a guest port's reads use (ports above the last ring share it). Under the rings' lock, as
    /// every ring access (guest threads read and peek at once).</summary>
    static int RingPort(int guestPort) => Math.Clamp(guestPort, 0, RingPorts - 1);

    /// <summary>The host port a guest port reads: on a handheld ports 0 and 1 are the built-in pad and n the host's n-1;
    /// on a PS TV the port itself (<see cref="State"/> serves ports 1-4 from the host's controllers).</summary>
    int Port(int port) => PsTv ? port : port <= 1 ? 0 : port - 1;

    /// <summary>Upper bound on the samples one call writes.</summary>
    const uint MaxSamples = 64;

    const Api Ext = Api.Ext, V2 = Api.Ext | Api.V2;
    [Hle]
    [Hle("ksceCtrlPeekBufferPositive", Cost = HleCost.KernelEntry)]
    int sceCtrlPeekBufferPositive(int port, uint data, uint count) => Peek(port, Port(port), data, count, false, Api.Standard);

    [Hle] int sceCtrlPeekBufferNegative(int port, uint data, uint count) => Peek(port, Port(port), data, count, true, Api.Standard);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCtrlReadBufferPositive(int port, uint data, uint count) => Read(port, Port(port), data, count, false, Api.Standard);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCtrlReadBufferNegative(int port, uint data, uint count) => Read(port, Port(port), data, count, true, Api.Standard);
    [Hle] int sceCtrlPeekBufferPositiveExt(int port, uint data, uint count) => Peek(port, Port(port), data, count, false, Ext);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCtrlReadBufferPositiveExt(int port, uint data, uint count) => Read(port, Port(port), data, count, false, Ext);
    [Hle] int sceCtrlPeekBufferPositive2(int port, uint data, uint count) => Peek(port, Port(port), data, count, false, V2);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCtrlReadBufferPositive2(int port, uint data, uint count) => Read(port, Port(port), data, count, false, V2);
    [Hle] int sceCtrlPeekBufferPositiveExt2(int port, uint data, uint count) => Peek(port, Port(port), data, count, false, V2);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCtrlReadBufferPositiveExt2(int port, uint data, uint count) => Read(port, Port(port), data, count, false, V2);
    [Hle] int sceCtrlPeekBufferNegative2(int port, uint data, uint count) => Peek(port, Port(port), data, count, true, V2);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCtrlReadBufferNegative2(int port, uint data, uint count) => Read(port, Port(port), data, count, true, V2);

    [Hle] int sceCtrlSetSamplingMode(uint mode) { uint old = _samplingMode; _samplingMode = mode; return (int)old; }
    [Hle] int sceCtrlSetSamplingModeExt(uint mode) { uint old = _samplingMode; _samplingMode = mode; return (int)old; }
    [Hle] int sceCtrlGetSamplingMode(Ptr<uint> mode) { mode.TrySet(_samplingMode); return 0; }
    [Hle] int sceCtrlGetSamplingModeExt(Ptr<uint> mode) { mode.TrySet(_samplingMode); return 0; }
    // analog stick check (semantics unconfirmed: the values are only stored and reported back)
    int _stickCheckMode, _stickCheckTarget;
    [Hle] int sceCtrlSetAnalogStickCheckMode(int mode) { _stickCheckMode = mode; return 0; }
    [Hle] int sceCtrlGetAnalogStickCheckMode(Ptr<int> mode) { if (mode.IsNull) return ERR_INVALID_ARG; mode.Value = _stickCheckMode; return 0; }
    [Hle] int sceCtrlSetAnalogStickCheckTarget(int target) { _stickCheckTarget = target; return 0; }
    [Hle] int sceCtrlGetAnalogStickCheckTarget(Ptr<int> target) { if (target.IsNull) return ERR_INVALID_ARG; target.Value = _stickCheckTarget; return 0; }
    /// <summary>sceCtrlSetButtonIntercept(intercept 0/1), SceCtrl 3.74 (0x433D71F4 into SceCtrlForDriver 0x06AA5E1A):
    /// 2 and up are 0x80340001. The same value as the applied one drops a waiting change; the process the driver samples
    /// for (the one in front) gets the change once every button is released, any other process at once. libpaf's IME
    /// client turns it on when it opens the system keyboard and off when the keyboard session closes.</summary>
    [Hle]
    int sceCtrlSetButtonIntercept(uint intercept)
    {
        if (intercept >= 2)
        {
            return ERR_INVALID_ARG;
        }

        bool on = intercept == 1;
        if (on == _interceptOn)
        {
            _interceptChangePending = false;
        }
        else if (Emu.IsForeground)
        {
            _interceptPendingValue = on;
            _interceptChangePending = true;
        }
        else
        {
            _interceptOn = on;
        }

        Emu.InterceptsButtons = _interceptOn || _interceptChangePending;
        Log.Info($"[ctrl] {Emu.Describe()}: sceCtrlSetButtonIntercept({intercept}) -> intercept {(_interceptOn ? "on" : "off")}{(_interceptChangePending ? " (change waits for the buttons to be released)" : "")}");
        return 0;
    }

    /// <summary>sceCtrlGetButtonIntercept(uint *intercept): 1 while the applied interception is on; NULL is 0x80340001.</summary>
    [Hle]
    int sceCtrlGetButtonIntercept(Ptr<uint> intercept)
    {
        if (intercept.IsNull)
        {
            return ERR_INVALID_ARG;
        }

        intercept.Value = _interceptOn ? 1u : 0u;
        return 0;
    }

    const int ERR_INVALID_ARG = unchecked((int)0x80340001);

    /// <summary>SceCtrlRapidFireRule (0x18): Mask, Trigger, Target, Delay, Make, Break (u32 each).</summary>
    sealed partial class RapidFireRule
    {
        public uint Mask, Trigger, Target, Delay, Make, Break;
        /// <summary>Vblank at which the trigger was first seen satisfied (-1 = not active).</summary>
        public long Start = -1;
    }

    readonly RapidFireRule?[] _rapid = new RapidFireRule?[16];

    /// <summary>Applies the rapid-fire rules to one sample (one per vblank): while (buttons &amp; Mask) == Trigger the
    /// Target bits stay as read for Delay samples, then are forced on for Make samples and off for Break samples, in a
    /// cycle. PSP sceCtrl semantics; exact ordering on the Vita unconfirmed.</summary>
    internal uint ApplyRapidFire(uint buttons, long vcount)
    {
        uint raw = buttons;
        lock (_rapid)
        {
            foreach (var r in _rapid)
            {
                if (r == null) continue;
                if ((raw & r.Mask) != r.Trigger) { r.Start = -1; continue; }
                if (r.Start < 0) r.Start = vcount;
                long t = vcount - r.Start;
                if (t < r.Delay) continue;
                long period = (long)r.Make + r.Break;
                if (period == 0) continue;
                long phase = (t - r.Delay) % period;
                buttons = phase < r.Make ? buttons | r.Target : buttons & ~r.Target;
            }
        }
        return buttons;
    }

    [Hle]
    int sceCtrlSetRapidFire(int port, int idx, uint rule)
    {
        if (idx is < 0 or > 15 || rule == 0 || port is < 0 or > 1) return ERR_INVALID_ARG;
        var r = new RapidFireRule
        {
            Mask = GuestMemory.R32(rule), Trigger = GuestMemory.R32(rule + 4), Target = GuestMemory.R32(rule + 8),
            Delay = GuestMemory.R32(rule + 12), Make = GuestMemory.R32(rule + 16), Break = GuestMemory.R32(rule + 20),
        };
        lock (_rapid) _rapid[idx] = r;
        return 0;
    }

    [Hle]
    int sceCtrlClearRapidFire(int port, int idx)
    {
        if (idx is < 0 or > 15 || port is < 0 or > 1) return ERR_INVALID_ARG;
        lock (_rapid) _rapid[idx] = null;
        return 0;
    }
    /// <summary>SceCtrlPortInfo port types (psp2/ctrl.h).</summary>
    const byte PortUnpaired = 0, PortPhysical = 1, PortVirtual = 2, PortDualShock3 = 4;

    /// <summary>The unit is a PS TV (<see cref="ConsoleModel.PsTv"/>): ports 1-4 are the host's controllers.</summary>
    bool PsTv => Emu.Options.Model == ConsoleModel.PsTv;

    /// <summary>Whether a PS TV has a host controller on <paramref name="port"/> (1-4).</summary>
    bool PsTvHasController(int port) => Emu.Host.Input is Host.IMultiControllerInput multi ? multi.IsConnected(port - 1) : port == 1;

    /// <summary>
    /// (int port, const SceCtrlActuator *state {small, large, reserved[6]}): the controller's vibration. FW 3.74 SceCtrl
    /// copies the 8 bytes (a NULL state is 0x80340001) and, while an external controller driver serves ports 1-4 (a PS
    /// TV's SceDs3/SceBt), hands them to it; on a handheld nothing vibrates and the call answers 0.
    /// </summary>
    [Hle]
    int sceCtrlSetActuator(int port, uint state)
    {
        if (state == 0)
        {
            return unchecked((int)0x80340001);
        }

        if (PsTv && port is >= 1 and <= 4)
        {
            Emu.Host.Vibration?.SetVibration(port, GuestMemory.Read<byte>(state), GuestMemory.Read<byte>(state + 1));
        }

        return 0;
    }

    /// <summary>
    /// (int port, r, g, b): the colour of a controller's light bar. SceCtrl 3.74 hands it to the controller driver: on a PS
    /// TV SceDs3 (read in the module, study only) takes ports 1-4 (else 0x80340001) and answers 0; it keeps the colour for
    /// the process and the port, with or without a controller there, and shows it on a DualShock 4 while the process is in
    /// front. Here the front-end shows it on a controller with a light (<see cref="Host.ControllerLightBars"/>). A handheld
    /// has no driver and the console answers 0x80340021; here it stays 0.
    /// </summary>
    [Hle]
    int sceCtrlSetLightBar(int port, byte r, byte g, byte b) => KeepLightBar(port, LightBarAsked | (r << 16) | (g << 8) | b);

    /// <summary>(int port): back to the port's own colour; the checks of sceCtrlSetLightBar.</summary>
    [Hle]
    int sceCtrlResetLightBar(int port) => KeepLightBar(port, 0);

    /// <summary>Set in a port's entry while the program asks for a colour there (black is a colour too).</summary>
    const int LightBarAsked = 1 << 24;

    /// <summary>What the program asked of the light bar of ports 1-4 (a PS TV): <see cref="LightBarAsked"/> and 0xRRGGBB,
    /// or 0 for the port's own colour.</summary>
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: the ports' own colours
    int[] _lightBars = new int[4];

    int KeepLightBar(int port, int entry)
    {
        if (!PsTv)
        {
            return 0;
        }

        if (port is < 1 or > 4)
        {
            return ERR_INVALID_ARG;
        }

        if (_lightBars.Length < 4)
        {
            _lightBars = new int[4]; // a state of an earlier build has none
        }

        Volatile.Write(ref _lightBars[port - 1], entry);
        return 0;
    }

    /// <summary>The colour (0xRRGGBB) the program asked for on port 1-4, -1 for the port's own.</summary>
    internal int LightBarColour(int port)
    {
        int[] entries = _lightBars;
        int entry = port <= entries.Length ? Volatile.Read(ref entries[port - 1]) : 0;
        return entry == 0 ? -1 : entry & 0xFFFFFF;
    }
    /// <summary>FW 3.74 SceCtrl asks SceSysroot for the model's capability: 1 on a PS TV, 0 on a handheld.</summary>
    [Hle] int sceCtrlIsMultiControllerSupported() => PsTv ? 1 : 0;
    [Hle] int sceCtrlSingleControllerMode(int mode) => 0;

    [Hle]
    int sceCtrlGetControllerPortInfo(uint info)
    {
        if (info == 0) return unchecked((int)0x80340002);
        GuestMemory.Fill(info, 0, 5);
        if (PsTv)
        {
            // a PS TV: port 0 is the virtual port, ports 1-4 the controllers connected (a DualShock 3 each)
            GuestMemory.Write(info, PortVirtual);
            for (int port = 1; port <= 4; port++)
            {
                GuestMemory.Write(info + (uint)port, PsTvHasController(port) ? PortDualShock3 : PortUnpaired);
            }

            return 0;
        }

        GuestMemory.Write(info, PortPhysical);     // port 0: vita built-in
        GuestMemory.Write(info + 1, PortPhysical);
        return 0;
    }

    [Hle]
    int sceCtrlGetWirelessControllerInfo(uint info)
    {
        if (info == 0) return unchecked((int)0x80340002);
        GuestMemory.Fill(info, 0, 16); // connected[4] + reserved[12]: no wireless controllers paired
        return 0;
    }

    [Hle]
    int sceCtrlGetBatteryInfo(int port, Ptr<byte> level) { level.TrySet(5); return 0; }
}

public sealed partial class Touch : HleModule
{
    /// <summary>libtouch's calls are syscalls into the touch driver (SceTouch, FW 3.74): Peek, the regions and the
    /// sampling state take the driver's mutex and copy or store, a kernel entry. Only sceTouchRead* and
    /// sceTouchReadRegion* wait for the next sample (the driver's read waits on the panel's event flag), and they declare
    /// the scheduler wait.</summary>
    public override HleCost DefaultCost => HleCost.KernelEntry;

    const int ERR_INVALID_ARG = unchecked((int)0x80350001);
    const int MaxBuffers = 64;

    /// <summary>SCE_TOUCH_SAMPLING_STATE_STOP (0) / START (1) per panel. Hardware (and Vita3K) start with both panels
    /// stopped: games call sceTouchSetSamplingState before reading.</summary>
    readonly uint[] _sampling = [0, 0];
    /// <summary>sceTouchEnableTouchForce: reports carry a force value only when enabled.</summary>
    readonly bool[] _force = [false, false];

    internal uint SamplingState(int port) => _sampling[port];

    /// <summary>The guest's reads of each panel so far (<see cref="IGuestReadInput"/>), kept in the save state.</summary>
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: counted from 0
    long[] _touchReads = new long[2];

    [Hle]
    int sceTouchGetPanelInfo(int port, uint info)
    {
        if (info == 0 || port is < 0 or > 1) return ERR_INVALID_ARG;
        GuestMemory.Fill(info, 0, 0x30);
        // minAaX minAaY maxAaX maxAaY minDispX minDispY maxDispX maxDispY (s16), minForce maxForce (u8)
        short[] v = port == 0 ? [0, 0, 1919, 1087, 0, 0, 1919, 1087] : [0, 108, 1919, 889, 0, 108, 1919, 889];
        for (int i = 0; i < 8; i++) GuestMemory.Write(info + (uint)i * 2, v[i]);
        GuestMemory.Write(info + 16, (byte)1);
        GuestMemory.Write(info + 17, (byte)128);
        return 0;
    }

    // Each new finger contact gets a fresh report id (1..127), as on hardware: games use the id to tell a new tap
    // from a finger that is still down from the previous screen.
    readonly Dictionary<int, byte>[] _ids = [new(), new()];
    readonly byte[] _nextId = [1, 1];

    /// <summary>
    /// One panel's ring of samples, as the touch driver keeps it (SceTouch 3.74): a sample per vblank since the
    /// previous read (from the host's touch history, <see cref="ITouchHistory"/>) and one at the read itself, each with
    /// its timestamp. sceTouchPeek copies the newest buffers of it, sceTouchRead the ones it has not read yet; libpaf
    /// peeks 16 per frame and processes every sample newer than the last one it saw.
    /// </summary>
    sealed class SampleRing
    {
        public const int Size = MaxBuffers;
        public readonly ulong[] TimeStamps = new ulong[Size];
        public readonly int[] Counts = new int[Size];
        public readonly byte[] Ids = new byte[Size * MaxReports];
        public readonly ushort[] X = new ushort[Size * MaxReports];
        public readonly ushort[] Y = new ushort[Size * MaxReports];
        /// <summary>Samples taken so far; the newest is at (Written - 1) % Size.</summary>
        public long Written;
        /// <summary>Samples sceTouchRead has handed over.</summary>
        public long ReadUpTo;
        /// <summary>The vblank sampled last (-1: none yet, nothing to sample backwards from).</summary>
        public long LastVblank = -1;
        public ulong LastTimeStamp;
        /// <summary>Per sample: the contacts that began in it and the ones that ended in it (the host's presses and
        /// releases this process sampled), and whether a read handed it over (<see cref="SampleFate"/>).</summary>
        public readonly int[] Presses = new int[Size];
        public readonly int[] Releases = new int[Size];
        public readonly SampleFate[] Fates = new SampleFate[Size];
        /// <summary>The report ids of the newest sample the previous Peek handed over (what a peek-only process
        /// last saw on the panel).</summary>
        public readonly byte[] PeekIds = new byte[MaxReports];
        public int PeekIdCount;
        /// <summary>What happened to this process's presses and releases (the "Gravar tudo" log).</summary>
        public TouchAccounting Accounting;
    }

    /// <summary>Whether a read handed a sample over yet.</summary>
    enum SampleFate : byte
    {
        Pending,
        Handed,
        Lost,
    }

    /// <summary>One process's touch delivery on one panel: the presses and releases its samples took from the host,
    /// the ones a read (Peek/Read) handed over, the ones never handed over (the sample was overwritten unread: the
    /// process did not read for 64 vblanks, or peeked fewer buffers than the samples since its previous peek; or a
    /// Read skipped it because nBufs was smaller than the unread samples, as the driver moves the cursor to the newest),
    /// and the nBufs of the last Peek and Read, asked and returned.</summary>
    internal struct TouchAccounting
    {
        public long HostPresses;
        public long HostReleases;
        public long DeliveredPresses;
        public long DeliveredReleases;
        public long LostPresses;
        public long LostReleases;
        public long Overwritten;
        public long SkippedByReadCount;
        public uint PeekAsked;
        public int PeekReturned;
        /// <summary>Contacts a Peek showed that the previous Peek did not (new report ids in the newest buffer) and
        /// contacts it no longer showed: what a process that only peeks saw press and lift, even when the sample in
        /// which a contact began was never handed over (the delivered counts are per sample).</summary>
        public long PeekSawPresses;
        public long PeekSawReleases;
        public uint ReadAsked;
        public int ReadReturned;
    }

    /// <summary>This process's touch delivery on panel <paramref name="port"/> (tests, the log).</summary>
    internal TouchAccounting Accounting(int port) => _rings[port].Accounting;

    /// <summary>Reports per sample (SCE_TOUCH_MAX_REPORT).</summary>
    const int MaxReports = 8;

    /// <summary>The panels' samples: rebuilt from the next read on after a state load (the host history is not the
    /// guest's).</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore]
    readonly SampleRing[] _rings = [new(), new()];

    /// <summary>Takes the samples of a read: one per vblank since the previous read from the host's touch history,
    /// then the contacts of now. False when the panel is stopped (the read gets one empty buffer). Under the
    /// panel's lock (its <see cref="SampleRing"/>).</summary>
    bool TakeSamples(int port)
    {
        if (_sampling[port] == 0)
        {
            return false;
        }

        // polled every frame: stack buffers instead of lists/LINQ (no garbage per call)
        Span<TouchPoint> touches = stackalloc TouchPoint[MaxReports];
        // only the foreground process is touched, except inside the shell's active touch regions over it (its status
        // bar, its on-screen keyboard): those contacts are the shell's
        bool claimed = Emu.Vita.TouchClaimedByShell(port);
        bool touched = claimed || Emu.IsForeground;
        SampleRing ring = _rings[port];
        ulong now = Emu.Kernel.ProcessTimeUs;
        long vblankNow = VBlank.Count;
        // nobody is touched while the display is off (ScePower 0x8100644C stops both panels)
        IInputBackend? input = touched && Emu.Vita.Power.DisplayOn ? Emu.Host.Input : null;
        // the number of this read (IGuestReadInput): the samples taken before it are kept with it by a recording
        long read = input != null ? Ctrl.NextRead(ref _touchReads, port) : -1;
        int replayed = input is IGuestTouchSamples replay ? replay.SampleCount(port == 1, read) : -1;
        if (replayed >= 0)
        {
            // a re-run: the recording's samples before this read, in order, between the previous sample and now
            ulong from = ring.LastTimeStamp;
            for (int index = 0; index < replayed; index++)
            {
                int past = ((IGuestTouchSamples)input!).Sample(port == 1, read, index, touches);
                ulong stamp = from + (now - Math.Min(from, now)) * (ulong)(index + 1) / (ulong)(replayed + 1);
                if (stamp > ring.LastTimeStamp && stamp < now)
                {
                    Push(port, touches[..Filter(port, touches[..past], claimed)], stamp);
                }
            }
        }
        else if (input is ITouchHistory history && ring.LastVblank >= 0)
        {
            double guestNow = GuestClock.Seconds;
            double speed = GuestClock.Speed > 0 ? GuestClock.Speed : 1;
            for (long vblank = Math.Max(ring.LastVblank + 1, vblankNow - (SampleRing.Size - 2)); vblank <= vblankNow; vblank++)
            {
                double age = guestNow - vblank * VBlank.PeriodSeconds / TimeScale.VBlank;
                if (age <= 0)
                {
                    continue;
                }

                ulong ageUs = (ulong)(age * 1e6 * TimeScale.Proc);
                if (ageUs >= now)
                {
                    continue; // before the process started
                }

                ulong stamp = now - ageUs;
                if (stamp <= ring.LastTimeStamp || stamp >= now)
                {
                    continue; // not after the previous sample: only the samples taken are asked for (and recorded)
                }

                int past = history.TouchesAgo(port == 1, (long)(age * 1e6 / speed), read, touches);
                if (past < 0)
                {
                    continue; // older than the host's history
                }

                Push(port, touches[..Filter(port, touches[..past], claimed)], stamp);
            }
        }

        ring.LastVblank = vblankNow;
        int reports = 0;
        if (input != null)
        {
            reports = input is IGuestReadInput ordered ? ordered.GetTouches(port == 1, touches, read) : input.GetTouches(port == 1, touches);
        }

        Push(port, touches[..Filter(port, touches[..reports], claimed)], Math.Max(now, ring.LastTimeStamp + 1));
        return true;
    }

    /// <summary>Keeps the contacts that belong to this process: inside the shell's active regions they are the
    /// shell's, outside them the application's. Returns how many are kept (moved to the front).</summary>
    int Filter(int port, Span<TouchPoint> touches, bool claimed)
    {
        if (!claimed)
        {
            return touches.Length;
        }

        int kept = 0;
        for (int r = 0; r < touches.Length; r++)
        {
            TouchPoint t = touches[r];
            bool shells = Emu.Vita.ShellTouchRegionAt(port, PanelX(t.X), PanelY(port, t.Y));
            if (shells == Emu.IsShell)
            {
                touches[kept++] = t;
            }
        }

        return kept;
    }

    /// <summary>Adds a sample to the panel's ring: report ids for its contacts (a new contact gets the next id, one
    /// no longer present frees its own) and panel coordinates, up to the panel's contacts.</summary>
    void Push(int port, ReadOnlySpan<TouchPoint> touches, ulong stamp)
    {
        // the panel reports as many contacts as SceTouch configures it for: 6 on the front, 4 on the rear
        touches = touches[..Math.Min(touches.Length, port == 0 ? MappedInput.MaxFrontContacts : MappedInput.MaxBackContacts)];
        SampleRing ring = _rings[port];
        int slot = (int)(ring.Written % SampleRing.Size);
        if (ring.Written >= SampleRing.Size && ring.Fates[slot] == SampleFate.Pending)
        {
            // the driver writes over the oldest sample (SceTouch 3.74 moves the read cursor past it): never handed over
            Lose(port, slot, "overwritten unread");
            ring.Accounting.Overwritten++;
        }

        int presses = 0;
        int releases = 0;
        ulong hash = TouchDiagnostics.Mix(TouchDiagnostics.HashSeed, (uint)touches.Length);
        lock (_ids)
        {
            Dictionary<int, byte> map = _ids[port];
            // forget contacts that are no longer reported
            Span<int> gone = stackalloc int[MaxReports];
            int goneCount = 0;
            bool overflow = false;
            foreach (int hostId in map.Keys)
            {
                if (Contains(touches, hostId))
                {
                    continue;
                }

                if (goneCount < gone.Length)
                {
                    gone[goneCount++] = hostId;
                }
                else
                {
                    overflow = true;
                }
            }

            for (int i = 0; i < goneCount; i++)
            {
                map.Remove(gone[i]);
            }

            releases = goneCount;
            if (overflow)
            {
                foreach (int hostId in map.Keys.ToList())
                {
                    if (!Contains(touches, hostId))
                    {
                        map.Remove(hostId);
                        releases++;
                    }
                }
            }

            for (int r = 0; r < touches.Length; r++)
            {
                if (!map.TryGetValue(touches[r].Id, out byte id))
                {
                    id = _nextId[port];
                    _nextId[port] = (byte)(_nextId[port] % 127 + 1); // 1..127: the game treats id 0 as no contact
                    map[touches[r].Id] = id;
                    presses++;
                }

                ushort x = (ushort)PanelX(touches[r].X), y = (ushort)PanelY(port, touches[r].Y);
                ring.Ids[slot * MaxReports + r] = id;
                ring.X[slot * MaxReports + r] = x;
                ring.Y[slot * MaxReports + r] = y;
                hash = TouchDiagnostics.Mix(TouchDiagnostics.Mix(TouchDiagnostics.Mix(hash, id), x), y);
            }
        }

        ring.Counts[slot] = touches.Length;
        ring.Presses[slot] = presses;
        ring.Releases[slot] = releases;
        ring.Fates[slot] = SampleFate.Pending;
        ring.Accounting.HostPresses += presses;
        ring.Accounting.HostReleases += releases;
        ring.TimeStamps[slot] = stamp;
        ring.LastTimeStamp = stamp;
        ring.Written++;
        TouchDiagnostics.Sampled(port, touches.Length, presses, hash);
    }

    static bool Contains(ReadOnlySpan<TouchPoint> touches, int hostId)
    {
        for (int r = 0; r < touches.Length; r++)
        {
            if (touches[r].Id == hostId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Copies the newest <paramref name="buffers"/> samples (oldest first) into the guest's SceTouchData
    /// array.</summary>
    void WriteSamples(int port, uint data, int buffers)
    {
        SampleRing ring = _rings[port];
        byte force = _force[port] ? (byte)128 : (byte)0; // panel force range is 1..128 and the host has no pressure
        GuestMemory.Fill(data, 0, (uint)(0x90 * buffers));
        for (int b = 0; b < buffers; b++)
        {
            int slot = (int)((ring.Written - buffers + b) % SampleRing.Size);
            if (ring.Fates[slot] == SampleFate.Pending)
            {
                ring.Fates[slot] = SampleFate.Handed;
                ring.Accounting.DeliveredPresses += ring.Presses[slot];
                ring.Accounting.DeliveredReleases += ring.Releases[slot];
            }

            uint buffer = data + (uint)b * 0x90;
            GuestMemory.Write(buffer, ring.TimeStamps[slot]);
            GuestMemory.W32(buffer + 12, (uint)ring.Counts[slot]);
            for (int r = 0; r < ring.Counts[slot]; r++)
            {
                uint report = buffer + 16 + (uint)r * 16;
                GuestMemory.Write(report, ring.Ids[slot * MaxReports + r]);
                GuestMemory.Write(report + 1, force);
                GuestMemory.Write(report + 2, ring.X[slot * MaxReports + r]);
                GuestMemory.Write(report + 4, ring.Y[slot * MaxReports + r]);
            }
        }
    }

    /// <summary>Test seam: called by a read of a panel (Peek, Read) between taking its samples and copying them, holding
    /// the panel's lock, so a test can stop one reader there and force another reader of the panel to arrive. Null in
    /// normal runs (one static read per call).</summary>
    internal static Action<int>? SamplesTakenForTest { get; set; }

    /// <summary>sceTouchPeek: the newest samples, up to <paramref name="count"/> (how many the ring holds); returns
    /// how many buffers were written. A stopped panel still succeeds, with one buffer and no reports (Vita3K:
    /// reportNum = 0).</summary>
    int Peek(int port, uint data, uint count)
    {
        if (data == 0 || port is < 0 or > 1 || count > MaxBuffers)
        {
            return ERR_INVALID_ARG;
        }

        if (count == 0)
        {
            return 0;
        }

        // the driver's mutex of the panel (SceTouch 3.74): two guest threads reading it, or a read and the samples
        // it takes, never interleave in the ring
        lock (_rings[port])
        {
            if (!TakeSamples(port))
            {
                GuestMemory.Fill(data, 0, 0x90);
                GuestMemory.Write(data, (ulong)Emu.Kernel.ProcessTimeUs);
                return 1;
            }

            SamplesTakenForTest?.Invoke(port);
            int buffers = (int)Math.Min(count, Math.Min(_rings[port].Written, SampleRing.Size));
            WriteSamples(port, data, buffers);
            CountPeekedContacts(_rings[port]);
            _rings[port].Accounting.PeekAsked = count;
            _rings[port].Accounting.PeekReturned = buffers;
            TouchDiagnostics.Peeked(port, buffers);
            NoteReadLatency();
            LogDelivered(port, "peek", count, buffers);
            return buffers;
        }
    }

    /// <summary>The process in front read a panel (<see cref="InputLatency"/>).</summary>
    void NoteReadLatency()
    {
        if (Emu.IsForeground)
        {
            InputLatency.GuestRead(InputLatency.NowUs);
        }
    }

    /// <summary>The contacts this Peek showed (its newest sample) against the previous Peek's: the new report ids are
    /// presses the process saw, the missing ones releases. Under the panel's lock.</summary>
    static void CountPeekedContacts(SampleRing ring)
    {
        int slot = (int)((ring.Written - 1) % SampleRing.Size);
        int reports = ring.Counts[slot];
        ReadOnlySpan<byte> now = ring.Ids.AsSpan(slot * MaxReports, reports);
        ReadOnlySpan<byte> before = ring.PeekIds.AsSpan(0, ring.PeekIdCount);
        foreach (byte id in now)
        {
            if (!before.Contains(id))
            {
                ring.Accounting.PeekSawPresses++;
            }
        }

        foreach (byte id in before)
        {
            if (!now.Contains(id))
            {
                ring.Accounting.PeekSawReleases++;
            }
        }

        now.CopyTo(ring.PeekIds);
        ring.PeekIdCount = reports;
    }

    /// <summary>The newest sample a read handed over, into the touch log when it changed (<see
    /// cref="TouchDiagnostics.DeliveryChanged"/>). Under the panel's lock.</summary>
    void LogDelivered(int port, string call, uint asked, int returned)
    {
        SampleRing ring = _rings[port];
        int slot = (int)((ring.Written - 1) % SampleRing.Size);
        int reports = ring.Counts[slot];
        ulong signature = TouchDiagnostics.Mix(TouchDiagnostics.HashSeed, (uint)reports);
        for (int r = 0; r < reports; r++)
        {
            int at = slot * MaxReports + r;
            signature = TouchDiagnostics.Mix(TouchDiagnostics.Mix(TouchDiagnostics.Mix(signature, ring.Ids[at]), ring.X[at]), ring.Y[at]);
        }

        if (!TouchDiagnostics.DeliveryChanged(port, signature))
        {
            return;
        }

        var text = new System.Text.StringBuilder();
        text.Append(System.Globalization.CultureInfo.InvariantCulture, $"[touch] {(port == 0 ? "front" : "back")} {call}(count={asked}) -> {returned}: vblank {VBlank.Count} t={ring.TimeStamps[slot]} reportNum={reports}");
        for (int r = 0; r < reports; r++)
        {
            int at = slot * MaxReports + r;
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $" [id {ring.Ids[at]} x {ring.X[at]} y {ring.Y[at]} force {(_force[port] ? 128 : 0)}]");
        }

        Log.Info(text.ToString());
        LogRoute(port);
    }

    /// <summary>A sample no read handed over and none will: its presses and releases count as lost, and the "Gravar
    /// tudo" log gets a line (under <see cref="MaxRouteLines"/> per process). Under the panel's lock.</summary>
    void Lose(int port, int slot, string why)
    {
        SampleRing ring = _rings[port];
        ring.Fates[slot] = SampleFate.Lost;
        int presses = ring.Presses[slot];
        int releases = ring.Releases[slot];
        ring.Accounting.LostPresses += presses;
        ring.Accounting.LostReleases += releases;
        if (presses + releases == 0)
        {
            return;
        }

        if (_routeLines < MaxRouteLines)
        {
            _routeLines++;
            Log.Info(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"[touch] lost {Emu.Describe()}{(Emu.IsShell ? " shell" : "")}: {(port == 0 ? "front" : "back")} sample t={ring.TimeStamps[slot]} with {presses} press(es) and {releases} release(s) never handed over ({why})"));
        }

        LogRoute(port);
    }

    /// <summary>The "Gravar tudo" log of where this process's touches went, in the pattern of the <c>[ctrl] route</c>
    /// line: the presses and releases its samples took from the host, the ones its reads handed over and the ones lost
    /// (overwritten unread, skipped by a Read with a smaller nBufs), and the nBufs of its last Peek and Read, asked and
    /// returned. Written when what a read hands over changes and at every loss, under <see cref="MaxRouteLines"/> lines
    /// per process.</summary>
    void LogRoute(int port)
    {
        if (_routeLines >= MaxRouteLines)
        {
            return;
        }

        _routeLines++;
        TouchAccounting a = _rings[port].Accounting;
        Log.Info(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[touch] route {Emu.Describe()}{(Emu.IsShell ? " shell" : "")}: {(port == 0 ? "front" : "back")} host presses {a.HostPresses} releases {a.HostReleases} -> delivered presses {a.DeliveredPresses} releases {a.DeliveredReleases}, lost presses {a.LostPresses} releases {a.LostReleases} (samples overwritten unread {a.Overwritten}, skipped by read nBufs {a.SkippedByReadCount}), peek nBufs {a.PeekAsked} -> {a.PeekReturned} (peeks saw presses {a.PeekSawPresses} releases {a.PeekSawReleases}), read nBufs {a.ReadAsked} -> {a.ReadReturned}, {(Emu.IsForeground ? "in front" : "background")}, shell claims {(Emu.Vita.TouchClaimedByShell(port) ? "yes" : "no")}"));
    }

    /// <summary>Lines <see cref="LogRoute"/> and <see cref="Lose"/> write per process at most.</summary>
    internal const int MaxRouteLines = 400;

    [VitaSharp.Core.SaveState.SnapshotIgnore] // diagnostics only
    int _routeLines;

    // front panel covers 1920x1088; the rear panel's active area is y 108..889 (see sceTouchGetPanelInfo)
    static int PanelX(float x) => (int)Math.Clamp(x * 1919, 0, 1919);

    static int PanelY(int port, float y)
    {
        float yMin = port == 0 ? 0 : 108, yMax = port == 0 ? 1087 : 889;
        return (int)Math.Clamp(yMin + y * (yMax - yMin), yMin, yMax);
    }

    /// <summary>Peek returns how many samples sceTouchRead has not consumed yet (0 when none: the newest sample is still
    /// written, like Vita3K's memset + copy). Sonic & All-Stars Racing Transformed drains the panel with
    /// "while (sceTouchPeek(port, &d, 1) > 0) { if (new timestamp) sceTouchRead(port, buf, 16); process; }" and never
    /// leaves that loop when Peek always says 1 (the same hang Vita3K shows). VITASHARP_TOUCH_PEEK_UNREAD=0: always 1.</summary>
    static readonly bool PeekUnread = Environment.GetEnvironmentVariable(EnvVars.TouchPeekUnread) != "0";

    [Hle("sceTouchPeek")]
    [Hle("sceTouchPeek2")]
    int sceTouchPeek(int port, uint data, uint count)
    {
        int r = Peek(port, data, count);
        if (r <= 0 || !PeekUnread || port is < 0 or > 1)
        {
            return r;
        }

        // a port the game never reads keeps the old behaviour (every peek sees a sample)
        long lastRead = _lastRead[port];
        return lastRead < 0 || VBlank.Count > lastRead ? r : 0;
    }

    readonly long[] _lastRead = [-1, -1];

    /// <summary>Blocks only until a sample newer than the previous read exists (one per vblank), like the hardware,
    /// then hands over the samples it has not read yet (the newest <paramref name="count"/>).</summary>
    [Hle("sceTouchRead", Cost = HleCost.SchedulerWait)]
    [Hle("sceTouchRead2", Cost = HleCost.SchedulerWait)]
    int sceTouchRead(int port, uint data, uint count)
    {
        if (data == 0 || port is < 0 or > 1 || count > MaxBuffers)
        {
            return ERR_INVALID_ARG;
        }

        _lastRead[port] = VBlank.WaitFor(Math.Max(_lastRead[port] + 1, VBlank.Count));
        if (count == 0)
        {
            return 0;
        }

        // the panel's mutex, taken after the vblank wait (a waiting reader holds nothing)
        SampleRing ring = _rings[port];
        lock (ring)
        {
            if (!TakeSamples(port))
            {
                GuestMemory.Fill(data, 0, 0x90);
                GuestMemory.Write(data, (ulong)Emu.Kernel.ProcessTimeUs);
                return 1;
            }

            SamplesTakenForTest?.Invoke(port);
            // at most 63 unread: when the driver's write index catches the process's cursor it moves the cursor past
            // the oldest sample (SceTouch 3.74, 64 entries)
            long unread = Math.Min(ring.Written - ring.ReadUpTo, SampleRing.Size - 1);
            int buffers = (int)Math.Max(1, Math.Min(count, unread));
            ring.Accounting.ReadAsked = count;
            ring.Accounting.ReadReturned = buffers;
            // SceTouch 3.74 copies the newest min(nBufs, unread) and moves the cursor to the newest: the older unread
            // samples are skipped for good
            for (long skipped = ring.Written - unread; skipped < ring.Written - buffers; skipped++)
            {
                int slot = (int)(skipped % SampleRing.Size);
                if (ring.Fates[slot] == SampleFate.Pending)
                {
                    Lose(port, slot, "skipped by sceTouchRead nBufs");
                    ring.Accounting.SkippedByReadCount++;
                }
            }

            WriteSamples(port, data, buffers);
            ring.ReadUpTo = ring.Written;
            TouchDiagnostics.Peeked(port, buffers);
            NoteReadLatency();
            LogDelivered(port, "read", count, buffers);
            return buffers;
        }
    }

    // Regions split the panel between processes/overlays; a game owns the whole panel, so the region is ignored.
    [Hle("sceTouchPeekRegion")]
    [Hle("sceTouchPeekRegionExt")]
    int sceTouchPeekRegion(int port, uint data, uint count, int region) => region > 0xFF ? ERR_INVALID_ARG : sceTouchPeekThroughEntry(port, data, count);

    [Hle("sceTouchReadRegion", Cost = HleCost.SchedulerWait)]
    [Hle("sceTouchReadRegionExt", Cost = HleCost.SchedulerWait)]
    int sceTouchReadRegion(int port, uint data, uint count, int region) => region > 0xFF ? ERR_INVALID_ARG : sceTouchReadThroughEntry(port, data, count);

    /// <summary>(port, region, rect: u16 x, y, width, height in panel coordinates, attr). The shell's ime_plugin keeps
    /// region 2 over its on-screen keyboard and the status bar region 1 over the bar while they are up over an
    /// application in front: the contacts inside are the shell's (<see cref="Kernel.VitaSystem.ShellTouchRegionAt"/>).</summary>
    [Hle]
    int sceTouchSetRegion(int port, int region, uint rect, int attr)
    {
        if (port is < 0 or > 1 || region is < 0 or > 0xFF) return ERR_INVALID_ARG;
        if (Emu.IsShell && rect != 0)
            Emu.Vita.SetShellTouchRegion(port, region, GuestMemory.Read<ushort>(rect), GuestMemory.Read<ushort>(rect + 2),
                GuestMemory.Read<ushort>(rect + 4), GuestMemory.Read<ushort>(rect + 6));
        return 0;
    }
    [Hle] int sceTouchSetRegionAttr() => 0;
    /// <summary>(port, region, enable, attr). Region 0 is the whole panel of the process.</summary>
    [Hle]
    int sceTouchActivateRegion(int port, int region, int enable, int attr)
    {
        if (port is < 0 or > 1 || region is < 0 or > 0xFF) return ERR_INVALID_ARG;
        if (Emu.IsShell && region > 0) Emu.Vita.ActivateShellTouchRegion(port, region, enable != 0, attr);
        return 0;
    }

    /// <summary>The regions a process can clear (SceTouch 3.74: eight per port).</summary>
    const int TouchClearableRegions = 8;

    /// <summary>sceTouchClearRegion(port, region): SceTouch 3.74 clears the region's entry of the process (port 0..1,
    /// region 0..7, else 0x80350001); the shell's regions over an application are the ones that matter here.</summary>
    [Hle]
    int sceTouchClearRegion(uint port, uint region)
    {
        return TouchClearRegionKernelThroughEntry(port, region);
    }

    /// <summary>NID_E1C5D95F (SceTouchForDriver)(port, region): the kernel side of sceTouchClearRegion (the syscall
    /// calls it).</summary>
    [Hle("NID_E1C5D95F", Nid = 0xE1C5D95F, Library = "SceTouchForDriver")]
    int TouchClearRegionKernel(uint port, uint region)
    {
        if (port >= 2 || region >= TouchClearableRegions)
        {
            return ERR_INVALID_ARG;
        }

        if (Emu.IsShell)
        {
            Emu.Vita.ClearShellTouchRegion((int)port, (int)region);
        }

        return 0;
    }

    [Hle] int sceTouchEnableIdleTimerCancelSetting(int port, int enable) => 0; // a touch on the PC always counts as activity

    // system-only queries: a game process lacks the privilege (SCE_TOUCH_ERROR_PRIV_REQUIRED, psp2/touch.h)
    const int ERR_PRIV_REQUIRED = unchecked((int)0x80350002);
    [Hle] int sceTouchGetDeviceInfo(uint portType, uint info) => ERR_PRIV_REQUIRED;
    [Hle] int sceTouchGetProcessInfo(uint a0, uint a1) => ERR_PRIV_REQUIRED;

    /// <summary>The touch privilege the process set for itself (sceTouchSetProcessPrivilege; the driver keeps it in the
    /// process's touch control block, +8).</summary>
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: never set
    int _processPrivilege;

    internal int ProcessPrivilege => _processPrivilege;

    /// <summary>(int privilege): FW 3.74 SceTouch 0x609EA489: a system program stores the value in its process's touch
    /// control block and gets 0 (the shell calls it with 0 each time it takes the screen back, after the PS button);
    /// anything else gets 0x80350002. It answered 0x80350002 to the shell too.</summary>
    [Hle]
    int sceTouchSetProcessPrivilege(int privilege)
    {
        if (!Emu.Access.IsSystemProgram)
        {
            return ERR_PRIV_REQUIRED;
        }

        _processPrivilege = privilege;
        return 0;
    }

    [Hle("sceTouchSetSamplingState")]
    [Hle("sceTouchSetSamplingStateExt")]
    int sceTouchSetSamplingState(int port, uint state)
    {
        if (port is < 0 or > 1 || state > 1) return ERR_INVALID_ARG;
        _sampling[port] = state;
        Log.Debug($"sceTouchSetSamplingState(port={port}, state={state})");
        return 0;
    }

    [Hle("sceTouchGetSamplingState")]
    [Hle("sceTouchGetSamplingStateExt")]
    int sceTouchGetSamplingState(int port, Ptr<uint> state)
    {
        if (port is < 0 or > 1 || state.IsNull) return ERR_INVALID_ARG;
        state.Value = _sampling[port];
        return 0;
    }

    [Hle("sceTouchEnableTouchForce")]
    [Hle("sceTouchEnableTouchForceExt")]
    int sceTouchEnableTouchForce(int port) { if (port is < 0 or > 1) return ERR_INVALID_ARG; _force[port] = true; return 0; }

    [Hle("sceTouchDisableTouchForce")]
    [Hle("sceTouchDisableTouchForceExt")]
    int sceTouchDisableTouchForce(int port) { if (port is < 0 or > 1) return ERR_INVALID_ARG; _force[port] = false; return 0; }

    /// <summary>Panel density; Vita3K reports 22.0 for its default hardware info (0x30), 17.54 for the other model.</summary>
    const float PixelDensity = 22.0f;

    [Hle]
    int sceTouchGetPixelDensity(Ptr<float> front, Ptr<float> back)
    {
        if (front.IsNull || back.IsNull) return ERR_INVALID_ARG;
        front.Value = back.Value = PixelDensity;
        return 0;
    }

    [Hle]
    int sceTouchGetPixelDensity2(Ptr<float> p1, Ptr<float> p2, Ptr<float> p3, Ptr<float> p4)
    {
        if (p1.IsNull || p2.IsNull || p3.IsNull || p4.IsNull) return ERR_INVALID_ARG;
        p1.Value = p2.Value = p3.Value = p4.Value = PixelDensity;
        return 0;
    }
}
