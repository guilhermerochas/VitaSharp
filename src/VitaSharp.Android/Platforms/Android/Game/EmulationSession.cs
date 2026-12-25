using VitaSharp.Core.Localization;
using System.Diagnostics;
using VitaSharp.Android.Audio;
using VitaSharp.Android.Gpu;
using VitaSharp.Android.Media;
using VitaSharp.Android.Services;
using VitaSharp.Core;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Np;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Gpu;
using VitaSharp.Mobile.Core.Input;
using VitaSharp.Mobile.Core.Library;
using VitaSharp.Mobile.Core.Logging;
using VitaSharp.Mobile.Core.Settings;
using VitaSharp.Mobile.Core.Storage;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Android.Game;

/// <summary>
/// One game run in the game process: the Android counterpart of the desktop's Runner. The emulator runs on its own
/// threads (guest threads, GPU worker, audio); this class connects it to the activity:
/// <list type="bullet">
/// <item>surface: the renderer is created on the first surfaceCreated (with the Android surface's instance
/// extensions), detached in surfaceDestroyed and attached to the new window in the next surfaceCreated;</item>
/// <item>lifecycle and pause menu: onPause and the menu pause the whole emulation (<see cref="EmulationPause"/>: guest
/// threads of every process stop at their next safe point, the guest clock stops, the audio streams pause); onResume
/// and closing the menu resume it, with no time jump for the game;</item>
/// <item>input: <see cref="AndroidInput"/> (on-screen pad + physical controllers) is the core's IInputBackend;</item>
/// <item>settings: the game's settings over the global ones (<see cref="EffectiveSettings"/>): CPU backend, clock,
/// GPU profile, VSync; play time and average FPS are added to the game's statistics when it ends.</item>
/// </list>
/// </summary>
public sealed partial class EmulationSession : IDisposable
{
    readonly object _surfaceLock = new();
    readonly GameEntry _game;
    readonly EffectiveSettings _settings;
    readonly Emulator _emu;
    readonly VulkanRendererOptions _rendererOptions;
    readonly AndroidAudioBackend? _audio;
    readonly Stopwatch _played = new();
    readonly SessionStatistics _stats;
    VulkanRenderer? _renderer;
    Thread? _boot;
    long _framesAtStart;
    bool _started, _disposed;
    // "it worked before" (Core.Util.GoodRuns): Android has no watchdog, so this timer detects the stall as the
    // desktop's does and logs the good-run line
    GoodRunTracker? _goodRuns;
    System.Threading.Timer? _goodRunTimer;
    volatile bool _emuStarted;

    /// <summary>Raised (on an emulator thread) when the game crashes or cannot start.</summary>
    public event Action<string>? Failed;

    /// <summary>Raised (on an emulator thread) when the game ended by itself (sceKernelExitProcess, exit()) with no
    /// shell to take the screen back, or the system turned off: the session is over, as the Vita returns to its home
    /// screen.</summary>
    public event Action? Exited;

    /// <summary>The emulated system rebooted: the session is over and a new one boots the same title.</summary>
    public event Action? Rebooted;

    /// <summary>Raised (on an emulator thread) on a trophy unlock.</summary>
    public event Action<TrophyUnlockedEvent>? TrophyUnlocked;

    /// <summary>Raised (on the system buttons' thread) when the system's volume bar opens, changes or closes (a game
    /// booted without the shell: the system does what the shell does for the volume buttons).</summary>
    public event Action<VitaSharp.Core.Kernel.SystemVolumeIndicator>? VolumeIndicatorChanged;

    /// <summary>Raised (on the system buttons' thread) when the system's power menu opens, moves or closes (a game
    /// booted without the shell, POWER held 2 s): whether it is open and the highlighted choice, if any.</summary>
    public event Action<bool, VitaSharp.Core.Kernel.PowerMenuItem?>? PowerMenuChanged;

    /// <summary>A touch on a choice of the system's power menu: chosen as with the controller.</summary>
    public void TouchPowerMenu(VitaSharp.Core.Kernel.PowerMenuItem item) => _emu.Vita.Power.Menu.Touch(item);

    /// <summary>The text of a choice of the system's power menu, in the system's language.</summary>
    public string PowerMenuText(VitaSharp.Core.Kernel.PowerMenuItem item) => _emu.Vita.Power.Menu.Text(item);

    public GameEntry Game => _game;
    public EffectiveSettings Settings => _settings;
    public bool Paused { get; private set; }

    /// <summary>Thread placement, ADPF and the game's frame rate (for the display refresh rate).</summary>
    public GamePerformance Performance { get; }

    public EmulationSession(GameEntry game, AndroidInput input, string rpcnPassword, VitaSharp.Mobile.Core.Performance.HeatNotice heat, int startSlot = 0)
    {
        _game = game;
        _startSlot = GameStates.LaunchSlot(startSlot);
        var data = AppServices.Data;
        var prefs = AppServices.Prefs;
        _settings = EffectiveSettings.Resolve(prefs, AppServices.GameSettingsFor(game.TitleId));
        // recordings a dead game process left open (the app died while recording; no launcher outlives it): their log
        // and crash record are read before this session's log takes last.log's place and its crash record is armed;
        // the analysis and the zip once the log is open, in the background
        string capturesRoot = Path.Combine(data.Root, "captures");
        List<VitaSharp.Core.Capture.CaptureCrashSalvage.Claimed> deadCaptures = VitaSharp.Mobile.Core.Capture.DeadCaptures.Collect(capturesRoot);
        SessionLog.Open(data.Logs, game.TitleId);
        // a SIGSEGV/SIGILL/SIGBUS of the previous session (its record in logs/) becomes a FATAL line; this one is armed
        VitaSharp.Core.Util.NativeCrashRecord.Open(data.Logs);
        Log.Info(VitaSharp.Mobile.Core.Capture.DeadCaptures.Summary(deadCaptures.Count));
        if (deadCaptures.Count > 0)
        {
            _ = Task.Run(() => VitaSharp.Mobile.Core.Capture.DeadCaptures.Finish(deadCaptures));
        }

        foreach (var line in RuntimeReport.Lines())
            Log.Info(line);
        // the GC's configuration, and VITASHARP_GC_TRACE=1 (config/env.txt) starts the PERF gc phases trace
        foreach (string line in VitaSharp.Core.Util.GcPhaseTrace.StartupLines())
        {
            Log.Info(line);
        }

        Log.Info($"Game {game.TitleId} '{game.Title}' {game.Version}: CPU {(_settings.CpuBackend.Length > 0 ? _settings.CpuBackend : "auto")}, " +
                 $"{_settings.ClockHz / 1_000_000} MHz, GPU profile {(_settings.GpuProfile.Length > 0 ? _settings.GpuProfile : "native")}, VSync {_settings.VSync}" + (_settings.ResScale.Length > 0 ? $", resolution scale {_settings.ResScale}" : "") + (_settings.FastLoading ? ", fast loading" : ""));
        VitaSharp.Core.Hle.Modules.FrameRate.Mode = _settings.StartFrameRate(Environment.GetEnvironmentVariable(VitaSharp.Core.Util.EnvVars.FrameRate));
        if (VitaSharp.Core.Hle.Modules.FrameRate.Mode != VitaSharp.Core.Hle.Modules.FrameRateMode.Native)
        {
            Log.Info($"Frame rate: {VitaSharp.Core.Hle.Modules.FrameRate.Name(VitaSharp.Core.Hle.Modules.FrameRate.Mode)}");
        }

        CpuCore.InstructionsPerSecond = _settings.ClockHz;
        VitaSharp.Core.Util.IoTiming.FastLoading = _settings.FastLoading; // "Carregamento rapido" (else the Vita memory card's speed)
        HostThreads.Enabled = true;
        VitaSharp.Core.Gpu.ShaderCacheLoad.Reset(); // a "Cancelar" of an earlier session in this process does not carry over
        VitaSharp.Core.Cpu.CodePrecompileLog.Reset();
        Performance = new GamePerformance(AppServices.AppContext, heat);
        // VITASHARP_NET_ALLOW in env.txt limits real internet to those hosts (the desktop's --net-allow)
        var (psn, net, rpcn) = prefs.Network.ToOptions(rpcnPassword, Environment.GetEnvironmentVariable(EnvVars.NetAllow));
        // the game screen's loading screen (GameActivity.LoadingScreen.cs) follows these steps, as the desktop's does
        VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Firmware);
        VitaSharp.Core.Firmware.FirmwareLibraries.Prepare(data.Fs);
        _emu = new Emulator(new EmulatorOptions
        {
            FsRoot = data.Fs,
            CpuBackend = _settings.CpuBackend.Length > 0 ? _settings.CpuBackend : null,
            PatchDir = data.Patches,
            NpRoot = data.Np,
            Psn = psn,
            Net = net,
            Rpcn = rpcn,
            KernelPlugins = prefs.KernelPlugins,
            PspKernel = PspKernelSettings.Option(prefs.PspKernel), // "Kernel do PSP" (automatic: VITASHARP_PSP_KERNEL in env.txt, else auto)
            SystemLanguage = _settings.SystemLanguageValue, // "Idioma do sistema" of this game
            // "Carregar o cache de shaders antes de jogar" (global and per game): the progress and "Cancelar" are the game
            // screen's loading screen (GameActivity.LoadingScreen.cs)
            LoadShaderCacheBeforeStart = _settings.LoadShaderCacheBeforePlaying,
            // "Precompilar codigo ARM" (global and per game): the boot step waits for the code as on the desktop, with
            // the progress and "Cancelar" on the game screen's loading screen (GameActivity.LoadingScreen.cs)
            CodeCacheDir = data.CodeCache,
            CodeStoreDir = data.CodeStore,
            PrecompileCode = _settings.PrecompileCode,
        });
        _emu.Fatal += (t, e) =>
        {
            Log.Error($"Fatal error in thread {t.Name}: {e}");
            Failed?.Invoke(Loc.Format("MGameThreadError", t.Name, e.Message));
        };
        _emu.ProcessExited += status =>
        {
            Log.Info($"Game exited (0x{status:X}): leaving the game screen");
            Exited?.Invoke();
        };
        // the system's volume bar (no shell: the system plays the shell's part for the volume buttons)
        _emu.Vita.VolumeIndicatorChanged += indicator => VolumeIndicatorChanged?.Invoke(indicator);
        // the system's power menu (no shell: the system opens the shell's menu on a POWER hold)
        _emu.Vita.Power.Menu.Changed += menu => PowerMenuChanged?.Invoke(menu.IsOpen, menu.Selected);
        // the system turned off (POWER held, the shell's Power Off): the same end of the session
        _emu.Vita.Power.PoweredOff += () =>
        {
            Log.Info("The system turned off: leaving the game screen");
            Exited?.Invoke();
        };
        // the system rebooted (kscePowerRequestSoftReset, the syscon's reset): the screen boots it again
        _emu.Vita.Power.Rebooted += () =>
        {
            Log.Info("The system rebooted: booting it again");
            Rebooted?.Invoke();
        };
        _emu.Host.Input = input;
        _emu.Host.Motion = input.Keyboard; // the keyboard's tilt keys (VirtualMotion), from their first use
        _stats = new SessionStatistics(_emu, () => Paused);
        VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Audio);
        _emu.Host.Audio = _audio = AndroidAudioBackend.TryCreate(AppServices.AppContext);
        // VITASHARP_AUDIO_DUMP=<folder, relative to the data folder>: per-port WAVs of what the guest output (--audio-dump)
        if (System.Environment.GetEnvironmentVariable(EnvVars.AudioDump) is { Length: > 0 } dump)
        {
            string dir = Path.Combine(data.Root, dump);
            VitaSharp.Core.Util.AudioDump.Enable(dir);
            Log.Info($"Audio: guest output dumped to {dir}");
        }
        // no FFmpeg in the app: H.264 (SceAvcdec, SceVideodec, movies) through MediaCodec, SceAvPlayer movies demuxed by
        // MediaExtractor with AAC through MediaCodec
        VitaSharp.Core.Media.VideoDecoders.Backend = new MediaCodecVideoBackend();
        VitaSharp.Core.Media.MediaPlayers.Backend = AndroidMediaPlayer.Open;
        // SceMp4 (F1 2011's movies): MediaExtractor
        VitaSharp.Core.Media.Mp4Demuxers.Backend = MediaExtractorDemuxer.Open;
        // SceAudiodec AAC (movie sound): MediaCodec
        VitaSharp.Core.Media.AudioFrameDecoders.AacBackend = MediaCodecAacDecoder.Create;
        VitaSharp.Core.Media.AudioFrameDecoders.Mp3Backend = MediaCodecAacDecoder.CreateMp3;
        TrophyNotifications.Unlocked += OnTrophy;

        // a custom Adreno/Turnip driver (Driver da GPU) goes in before the first Vulkan call of the process
        var ctx = AppServices.AppContext;
        var gpuSettings = GpuDriverSettings.Load(data.GpuDriverSettingsFile);
        var gpuStore = new CustomDriverStore(data.GpuDrivers);
        VulkanLoader.DriverProvider = AdrenoToolsDriverLoader.Create(gpuSettings, gpuStore, data, ctx.ApplicationInfo!.NativeLibraryDir!, ctx.CacheDir!.AbsolutePath);
        // the screens' process reads this to know which driver the running game loaded ("Driver da GPU" restarts it)
        try
        {
            GameProcessMarker.Write(data.GameProcessFile, new GameProcessInfo(global::Android.OS.Process.MyPid(), game.TitleId, game.Title,
                GpuDriverScreen.ConfigOf(gpuSettings, gpuStore), DateTime.UtcNow));
        }
        catch (IOException e)
        {
            Log.Warn($"Game process marker: {e.Message}");
        }

        _rendererOptions = new VulkanRendererOptions
        {
            ShaderCacheDir = data.ShaderCache,
            VSync = _settings.VSync,
            GpuProfile = _settings.GpuProfile.Length > 0 ? _settings.GpuProfile : null,
            ResScale = MeasuredResScale.Resolve(System.Environment.GetEnvironmentVariable(EnvVars.MeasureResScale), _settings.ResScaleValue), // per-game internal resolution (0: VITASHARP_RES_SCALE in env.txt, else native)
            Msaa = _settings.MsaaValue, // per-game MSAA, ss or off (null: VITASHARP_MSAA in env.txt, else native)
            // Ajustes > shaders, as the desktop launcher (VITASHARP_SHADERC_OPT / VITASHARP_ASYNC_SHADERS in env.txt win)
            ShaderOptimization = prefs.ShaderOptimization,
            AsyncShaders = prefs.BackgroundShaderCompile,
        };
#if VITASHARP_DEVELOPER
        // developer APK, VITASHARP_FLICKER_CHECK=1[:threshold] in env.txt: every presented frame is read back small and
        // checked for one-frame flashes and dark/stale frames on the device (FLICKER lines in the log)
        if (System.Environment.GetEnvironmentVariable(EnvVars.FlickerCheck) is { Length: > 0 } fc && fc != "0")
        {
            var det = new FlickerDetector(double.TryParse(fc.Split(':').ElementAtOrDefault(1), System.Globalization.CultureInfo.InvariantCulture, out var ft) ? ft : 6);
            _rendererOptions.FrameSink = (n, px, w, h) =>
            {
                if (det.Add(n, px, w, h) is { } f) Log.Info($"FLICKER {det.Describe(f)}");
                if (det.Frames % 600 == 0) Log.Info($"{det.Summary}");
            };
        }
#endif
        // "Gravar tudo" (pause menu, every build): the session capture into files/captures (docs/notes/session-capture.md)
        Capture = new Core.Capture.SessionCapture(_emu, new Core.Capture.SessionCaptureOptions
        {
            Root = capturesRoot,
            Platform = "android",
            SetPresentTap = tap => _rendererOptions.PresentTap = tap,
            DumpHeader = DumpHeader,
            LogFile = () => Path.Combine(AppServices.Data.Logs, "last.log"),
            // shaders.tsv: the GLSL of each program checked by a compiler of its own, made at the first capture
            CompileShader = (glsl, vertex) => SpirvCheck().CompileError(glsl, vertex),
            Info = () => $"build: android {RuntimeReport.BuildRuntime ?? "?"}, {RuntimeReport.Runtime}\n{RuntimeReport.CodegenLine(RuntimeReport.BuildCodegen, RuntimeReport.CpuFeatures())}\naudio: {AudioSummary}\nrenderer: {_renderer?.DeviceName}\nsettings: CPU {(_settings.CpuBackend.Length > 0 ? _settings.CpuBackend : "auto")}, {_settings.ClockHz / 1_000_000} MHz, GPU profile {(_settings.GpuProfile.Length > 0 ? _settings.GpuProfile : "native")}, VSync {_settings.VSync}",
            RunOptions = [$"--cpu-mhz={_settings.ClockHz / 1_000_000}"],
            // a phone has less memory and slower cores than a PC
            PreRollMaxBytes = 64L << 20,
            PreRollStateMaxBytes = 128L << 20,
            // the image an incremental state keeps (the non-zero guest memory) does not fit a phone's budget
            IncrementalStates = false,
            KernelNotes = false,
            EncoderQueueFrames = 48,
            DumpMaxFrames = 1800,
            StopHint = Loc.Get("MStopHint"),
            Status = s => CaptureStatus?.Invoke(s),
        });
        // VITASHARP_CAPTURE_PREROLL=SECONDS in env.txt, or the pause menu's "Pre-gravacao"
        if (double.TryParse(System.Environment.GetEnvironmentVariable(EnvVars.CapturePreRoll), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var preRoll))
            Capture.SetPreRoll(preRoll);
#if VITASHARP_DEVELOPER
        // developer APK, VITASHARP_AUTO_CAPTURE in env.txt: captures that start by themselves (stopped music, black
        // screen, no frame; Core/Util/Developer/AutoCapture.cs)
        Core.Util.Developer.AutoCapture.Attach(Capture);
#endif

        // sceAppMgrLoadExec: restart the process with the requested executable (new renderer: all GPU state is stale)

        _emu.ExecRequested += () => Task.Run(() =>
        {
            try
            {
                _emu.PerformExec(() =>
                {
                    lock (_surfaceLock)
                        return _renderer = NewRenderer();
                });
            }
            catch (Exception e)
            {
                Log.Error($"LoadExec failed: {e}");
                Failed?.Invoke(Loc.Format("MRestartFailed", e.Message));
            }
        });
    }

    void OnTrophy(TrophyUnlockedEvent e) => TrophyUnlocked?.Invoke(e);

    VitaSharp.Core.Shell.PcmSound? _trophySound;

    /// <summary>"Som de trofeu" (on by default): the firmware's notice chime, else the built-in one, on a device stream
    /// of its own (the guest's ports are untouched). Called when the trophy toast appears.</summary>
    public void PlayTrophySound()
    {
        if (!AppServices.Prefs.TrophySound || _audio is not { } audio)
            return;
        // the first time reads the firmware's RCO: off the UI thread
        Task.Run(() =>
        {
            if (Volatile.Read(ref _trophySound) is not { } pcm)
            {
                (pcm, string source) = VitaSharp.Core.Shell.TrophySound.Load(AppServices.Data.Fs);
                Log.Info($"Trophy sound: {source}, {pcm.Seconds:F2} s");
                Volatile.Write(ref _trophySound, pcm);
            }
            audio.PlayEffect(pcm, 0.8f);
        });
    }

    /// <summary>The host text entry for the IME dialog and the in-game keyboard (the activity's soft keyboard).</summary>
    public void SetTextInput(VitaSharp.Core.Host.IImeDialogBackend dialog, VitaSharp.Core.Host.ITextInputBackend keyboard)
    {
        _emu.Host.ImeDialog = dialog;
        _emu.Host.TextInput = keyboard;
    }

    /// <summary>Which SceMotion clients sample now (the phone's sensors follow it).</summary>
    public VitaSharp.Core.Host.MotionDemand MotionDemand => _emu.Host.MotionDemand;

    /// <summary>The phone's (or a controller's) motion sensors for SceMotion and, for SceCamera, what Ajustes chose for
    /// each Vita camera (the phone's camera of that side, a picture, nothing) and the microphone, as the desktop's options
    /// (GameSensors). The motion source set before (the keyboard's tilt keys) becomes the fallback.</summary>
    public void SetSensors(AndroidMotion motion, VitaSharp.Core.Host.ICameraSource camera, VitaSharp.Core.Host.IMicrophoneSource microphone,
        VitaSharp.Core.Host.ILocationSource location)
    {
        if (!ReferenceEquals(_emu.Host.Motion, motion))
        {
            motion.Fallback ??= _emu.Host.Motion;
        }

        _emu.Host.Motion = motion;
        var prefs = AppServices.Prefs;
        _emu.Host.Camera = VitaSharp.Core.Host.FacingCameras.FromSettings(prefs.CameraFront, prefs.CameraBack, (_, _) => camera, AppServices.Data.Root);
        // SceAudioIn: the "Microfone" setting (the phone's microphone, off, or the test tone)
        _emu.Host.Microphone = VitaSharp.Core.Host.MicrophoneSpec.Parse(prefs.Microphone).CreateSource(_ => microphone);
        // SceLibLocation: the "Localizacao" setting (off by default, the phone's location service, or a fixed position)
        _emu.Host.Location = VitaSharp.Core.Host.LocationSpec.Parse(prefs.Location).CreateSource(() => location);
        // SceHid: the "Teclado e mouse Bluetooth" setting pairs the phone's keyboard and mouse with the Vita
        if (prefs.BluetoothKeyboardMouse)
        {
            _emu.Host.HidKeyboard = HidKeyboard = new VitaSharp.Core.Host.HidKeyboard();
            _emu.Host.HidMouse = HidMouse = new VitaSharp.Core.Host.HidMouse();
        }

        // ad hoc: the "Ad hoc pela rede local" setting; Android drops multicast unless a lock is held
        if (prefs.AdhocLan && _emu.Host.Adhoc == null)
        {
            _emu.Host.Adhoc = VitaSharp.Core.Host.UdpAdhocMedium.Start(null);
            if (_emu.Host.Adhoc != null
                && global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.WifiService) is global::Android.Net.Wifi.WifiManager wifi)
            {
                _multicastLock = wifi.CreateMulticastLock("vitasharp-adhoc");
                _multicastLock?.SetReferenceCounted(false);
                _multicastLock?.Acquire();
            }
        }
    }

    /// <summary>Held while ad hoc is on (Android delivers multicast to the app only then).</summary>
    global::Android.Net.Wifi.WifiManager.MulticastLock? _multicastLock;

    /// <summary>The phone's keyboard as the Vita's paired keyboard (the setting), null = not paired.</summary>
    public VitaSharp.Core.Host.HidKeyboard? HidKeyboard { get; private set; }

    /// <summary>The phone's mouse as the Vita's paired mouse (the setting), null = not paired.</summary>
    public VitaSharp.Core.Host.HidMouse? HidMouse { get; private set; }

    /// <summary>surfaceCreated: the first one boots the game, later ones re-attach the renderer.</summary>
    public void SurfaceCreated(AndroidVulkanSurface surface)
    {
        lock (_surfaceLock)
        {
            _rendererOptions.Surface = surface;
            if (_renderer != null)
            {
                _renderer.AttachSurface(surface);
                return;
            }
            if (_started)
                return;
            _started = true;
        }
        _boot = new Thread(Boot) { Name = "boot", IsBackground = true };
        _boot.Start();
    }

    void Boot()
    {
        try
        {
            lock (_surfaceLock)
            {
                if (_disposed)
                    return;
                // the window went away before the boot thread ran: the next surfaceCreated boots
                if (_rendererOptions.Surface == null)
                {
                    _started = false;
                    return;
                }
                VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Gpu);
                _renderer = NewRenderer();
            }
            Log.Info($"Renderer: {_renderer.DeviceName}");
            _emu.Gpu.Backend = _renderer;
            _emu.LoadTitle(_game.AppDir, BootExecutable());
            _framesAtStart = VitaSharp.Core.Hle.Modules.Display.FramesShown;
            _played.Start();
            _emu.Start();
            _emuStarted = true;
            // the boot steps are over (the ARM code precompilation ran in Start): the loading screen goes
            VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Ready);
            LoadStartSlot();
            ScheduleGpuDump();
#if VITASHARP_DEVELOPER
            // developer APK, a bench matrix boot (VITASHARP_BENCH_RUN in env.txt, written by Developer/BenchActivity.cs)
            global::VitaSharp.Android.Developer.BenchRunProbe.StartIfRequested(path => _rendererOptions.ShotPath = path);
            // VITASHARP_CAPTURE=KIND@START:STOP (seconds after the game starts): the pause menu's capture, scripted
            if (System.Environment.GetEnvironmentVariable(EnvVars.Capture) is { Length: > 0 } cap && cap.Split('@', ':') is [var kind, var a, var b]
                && int.TryParse(a, out int startS) && int.TryParse(b, out int stopS) && stopS > startS)
                Task.Run(async () =>
                {
                    await Task.Delay(startS * 1000);
                    StartCapture(kind);
                    await Task.Delay((stopS - startS) * 1000);
                    StopCapture();
                });
#endif

            _stats.Start();
            Performance.Start();
            _goodRuns = new GoodRunTracker(AppServices.Data.Root, () => _emu.TitleId, SaveStateFile.EmulatorVersion);
            _goodRunTimer = new System.Threading.Timer(_ => CheckGoodRun(), null, 1000, 1000);
        }
        catch (Exception e)
        {
            Log.Error($"Could not start {_game.TitleId}: {e}");
            // the desktop's words for the same failure: the system's refusals (no license, a key that does not open
            // the files) keep their text, anything else is the reason with the place of this session's log
            Failed?.Invoke(e switch
            {
                DllNotFoundException => Loc.Format("MNativeLibraryMissing", e.Message),
                _ => TitleLaunchFailure.Message(_game.TitleId, e, Log.FilePath),
            });
        }
    }

    /// <summary>surfaceChanged: the window was resized (rotation within landscape, multi-window).</summary>
    public void SurfaceChanged() => _renderer?.NotifyResized();

    /// <summary>surfaceDestroyed: must return only once nothing presents to the window any more.</summary>
    public void SurfaceDestroyed()
    {
        lock (_surfaceLock)
        {
            _renderer?.DetachSurface();
            _rendererOptions.Surface = null;
        }
    }

    /// <summary>The pause menu or the activity going to the background: the Core's pause of the whole emulation (the
    /// desktop's pause key does the same), which also pauses the audio streams.</summary>
    public void Pause(string reason = "pause menu")
    {
        if (Paused || _disposed)
            return;
        Paused = true;
        _played.Stop();
        EmulationPause.Pause(reason);
        _stats.WritePeriodic(); // the last callback Android guarantees before it may kill the process
        Log.Flush();
    }

    public void Resume(string reason = "pause menu")
    {
        if (!Paused || _disposed)
            return;
        Paused = false;
        EmulationPause.Resume(reason);
        if (_started)
            _played.Start();
    }

    /// <summary>The game was started and its process has stopped by itself (the guest exited, a stack-protector
    /// failure or a crash terminated it): nothing more will be drawn, the activity offers to leave.</summary>
    public bool Ended => _emuStarted && !_disposed && !_emu.Running && _emu.ExecRequest == null && !_emu.Execing;

    /// <summary>Frames shown since the game started: the flips and the scanout's pictures of a CPU framebuffer
    /// changed without a flip (Display.FramesShown).</summary>
    public long Frames => VitaSharp.Core.Hle.Modules.Display.FramesShown - _framesAtStart;

    /// <summary>The audio device and every stream's buffering and underruns (periodic log line).</summary>
    public string AudioSummary => _audio?.Describe() ?? "no audio backend";

    /// <summary>"Gravar tudo" messages for the player (any thread).</summary>
    public event Action<string>? CaptureStatus;

    /// <summary>A renderer for this session: a lost GPU device is told to the player (the renderer draws nothing more),
    /// as the desktop's status line does, and "Gravar tudo" saves what it holds of the moment by itself.</summary>
    private VulkanRenderer NewRenderer()
    {
        var renderer = new VulkanRenderer(_rendererOptions);
        renderer.DeviceLost += where =>
        {
            CaptureStatus?.Invoke(Loc.Get("GameDeviceLost"));
            Capture.SaveOnFailure($"GPU device lost in {where}");
        };
        return renderer;
    }

    /// <summary>"Gravar tudo": the session capture of this game run (pause menu).</summary>
    public Core.Capture.SessionCapture Capture { get; }

    /// <summary>Seconds of pre-roll when the player turns "Pre-gravacao" on.</summary>
    public const double PreRollSeconds = 10;

#if VITASHARP_DEVELOPER
    /// <summary>The capture the player started from the pause menu (developer APK), or null.</summary>
    public string? CaptureDir { get; private set; }
    string _captureKind = "";
    DateTime _captureStart;
    long _captureFrames0;
    GpuDumpRecorder? _captureDump;
    bool _captureAudio;

    /// <summary>
    /// "Gravar tempo" (kind tempo): the developer trace markers on (a Perfetto session started with build/android-trace.*
    /// sees them), fps and the renderer's PERF lines at the stop. "Gravar conteudo" (conteudo): a GPU dump of the
    /// next frames (up to 600) for the bench and replay-gpu, with every guest memory range the GPU read (texture data
    /// and descriptors, so the texture uploads), and the guest audio ports as WAVs (audio/). Output:
    /// files/captures/TITLE_DATE_KIND/ with info.txt and the log; pulled with adb (docs/notes/developer-tools.md).
    /// </summary>
    public void StartCapture(string kind)
    {
        if (CaptureDir != null) return;
        string dir = Path.Combine(AppServices.Data.Root, "captures", $"{_game.TitleId}_{DateTime.Now:yyyyMMdd_HHmmss}_{kind}");
        Directory.CreateDirectory(dir);
        (_captureKind, _captureStart, _captureFrames0) = (kind, DateTime.Now, Frames);
        if (kind is "tempo" or "tudo") Core.Util.Developer.DevTrace.On = true;
        // content: the guest audio ports as WAVs from now on (unless VITASHARP_AUDIO_DUMP already records them)
        _captureAudio = kind is "conteudo" or "tudo" && !VitaSharp.Core.Util.AudioDump.Enabled;
        if (_captureAudio) VitaSharp.Core.Util.AudioDump.Enable(Path.Combine(dir, "audio"));
        _captureTiming = null;
        CaptureDir = dir;
        Log.Warn($"[capture] {kind} started: {dir}");
        if (kind == "conteudo") StartCaptureDump(dir);
        // everything: the dump slows the game, so the first 5 s are timing only, then the dump starts
        if (kind == "tudo")
            Task.Run(async () =>
            {
                await Task.Delay(5000);
                if (CaptureDir != dir) return;
                double s = (DateTime.Now - _captureStart).TotalSeconds;
                long f = Frames - _captureFrames0;
                _captureTiming = FormattableString.Invariant($"timing part (no dump): first {s:F1} s, {f} frames, {f / Math.Max(s, 0.001):F1} fps; ") + (_renderer?.Report() ?? "");
                Log.Warn($"[capture] {_captureTiming.Split('\n')[0]}; GPU dump starts now");
                StartCaptureDump(dir);
            });
    }

    string? _captureTiming;

    void StartCaptureDump(string dir)
    {
        _captureDump = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Queue = _emu.Gpu,
            Path = Path.Combine(dir, $"{_game.TitleId}{GpuDumpFormat.Extension}"), Header = DumpHeader(),
            StartAfterPresent = _renderer?.PresentCount ?? 0, MaxFrames = 600,
            Finished = r => Log.Warn(r.Error != null ? $"[capture] dump failed: {r.Error}" : $"[capture] dump saved {r.Path} ({r.Frames} frames, {r.FileBytes / 1048576.0:F0} MB)"),
        });
        Log.Warn($"[capture] GPU dump from present {_renderer?.PresentCount ?? 0} (up to 600 frames)");
    }

    public void StopCapture()
    {
        if (CaptureDir is not { } dir) return;
        double secs = (DateTime.Now - _captureStart).TotalSeconds;
        long frames = Frames - _captureFrames0;
        _captureDump?.Stop();
        _captureDump = null;
        if (_captureAudio) VitaSharp.Core.Util.AudioDump.Disable();
        _captureAudio = false;
        Core.Util.Developer.DevTrace.On = false;
        var info = new System.Text.StringBuilder();
        info.AppendLine($"game: {_game.Title} ({_game.TitleId})");
        info.AppendLine($"kind: {_captureKind}");
        info.AppendLine($"start: {_captureStart:yyyy-MM-dd HH:mm:ss}, {secs:F1} s, {frames} frames, {frames / Math.Max(secs, 0.001):F1} fps");
        info.AppendLine($"build: {RuntimeReport.BuildRuntime ?? "?"}, {RuntimeReport.Runtime}");
        info.AppendLine(RuntimeReport.CodegenLine(RuntimeReport.BuildCodegen, RuntimeReport.CpuFeatures()));
        info.AppendLine($"audio: {AudioSummary}");
        info.AppendLine("scene: (write a note here)");
        if (_captureTiming != null) info.AppendLine(_captureTiming).AppendLine("dump part (slowed by the recording): the rest; renderer report at the stop:");
        info.AppendLine("contents: info.txt, log.txt" + (File.Exists(Path.Combine(dir, $"{_game.TitleId}{GpuDumpFormat.Extension}")) ? $", {_game.TitleId}{GpuDumpFormat.Extension} (GPU dump: commands, shaders, every guest range the GPU read incl. textures)" : "")
            + (Directory.Exists(Path.Combine(dir, "audio")) ? ", audio/ (guest port WAVs)" : ""));

        if (_renderer?.Report() is { } rep) info.AppendLine(rep);
        File.WriteAllText(Path.Combine(dir, "info.txt"), info.ToString());
        Log.Warn($"[capture] {_captureKind} stopped: {frames} frames in {secs:F1} s");
        Log.Flush();
        try
        {
            using var src = new FileStream(Path.Combine(AppServices.Data.Logs, "last.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = File.Create(Path.Combine(dir, "log.txt"));
            src.CopyTo(dst);
        }
        catch (IOException e)
        {
            Log.Warn($"[capture] log copy: {e.Message}");
        }
        CaptureDir = null;
    }
#endif

    /// <summary>
    /// VITASHARP_GPU_DUMP_AT=F1:F2[:file] in env.txt: records renderer presents F1..F2 into &lt;data&gt;/gpudumps (the
    /// desktop's --gpu-dump-at; docs/notes/gpu-dump.md), for <c>replay-gpu</c> on the PC. A LoadExec creates a new
    /// renderer whose presents count from 1 again: the dump is armed for the renderer running when F1 is reached.
    /// </summary>
    void ScheduleGpuDump()
    {
        if (System.Environment.GetEnvironmentVariable(EnvVars.GpuDumpAt) is not { Length: > 0 } spec)
            return;
        var parts = spec.Split(':', 3);
        if (parts.Length < 2 || !long.TryParse(parts[0].TrimStart('f'), out long f1) || !long.TryParse(parts[1].TrimStart('f'), out long f2) || f1 < 1 || f2 < f1)
        {
            Log.Warn($"{EnvVars.GpuDumpAt}={spec} not recognised (use FIRST:LAST[:file], frames counted from 1)");
            return;
        }
        string dir = Path.Combine(AppServices.Data.Root, "gpudumps");
        Directory.CreateDirectory(dir);
        string path = parts.Length > 2 && parts[2].Length > 0 ? Path.Combine(dir, parts[2]) : Path.Combine(dir, $"{_game.TitleId}_{DateTime.Now:yyyyMMdd_HHmmss}{GpuDumpFormat.Extension}");
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = path,
            Queue = _emu.Gpu,
            Header = DumpHeader(),
            StartAfterPresent = f1 - 1,
            MaxFrames = f2 - f1 + 1,
            Finished = r => Log.Warn(r.Error != null ? $"[gpudump] failed: {r.Error}" : $"[gpudump] saved {r.Path} ({r.Frames} frames, {r.FileBytes / 1048576.0:F0} MB)"),
        });
        if (rec != null)
            Log.Warn($"[gpudump] armed: {path} after present #{f1 - 1}, {f2 - f1 + 1} frames");
    }

    GpuDumpHeader DumpHeader()
    {
        var header = new GpuDumpHeader();
        header["title-id"] = _emu.TitleId;
        header["title"] = _emu.Title;
        header["app-path"] = _emu.AppPath;
        header["build"] = $"android {RuntimeReport.BuildRuntime ?? "?"}, {RuntimeReport.Runtime}";
        header["created"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        header["os"] = $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}, .NET {System.Environment.Version}";
        header["cpu"] = Jit.Describe();
        if (_renderer != null)
        {
            header["gpu"] = _renderer.DeviceName;
            int i = 0;
            foreach (var line in _renderer.DescribeForDiagnostics().Split('\n'))
                header[$"renderer.{i++}"] = line.TrimEnd('\r');
        }
        foreach (System.Collections.DictionaryEntry e in System.Environment.GetEnvironmentVariables())
            if (e.Key is string k && k.StartsWith("VITASHARP_", StringComparison.OrdinalIgnoreCase))
                header["env." + k] = e.Value as string ?? "";
        return header;
    }


    /// <summary>Stops the game and records the session in the game's statistics.</summary>
    /// <summary>Once a second: the frames to the good-run tracker; a stall (no frame for 5 s once the game presents, a
    /// pause not counted) logs the version that last ran the title without one, the hang's cause and the guest threads,
    /// as the desktop watchdog's STALL does.</summary>
    void CheckGoodRun()
    {
        try
        {
            if (_goodRuns?.Tick(VitaSharp.Core.Hle.Modules.Display.FramesPresented, DateTime.Now, EmulationPause.IsPaused) is { } stall)
            {
                // the cause and the threads, as the desktop watchdog's STALL dump (Core.Kernel.HangCause)
                Log.Warn("[session] " + stall + "\n" + VitaSharp.Core.Capture.SessionCapture.DescribeThreads(_emu).TrimEnd());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.WarnOnce("good-run-check", $"good runs: {e.Message}");
        }
    }

    readonly object _spirvLock = new();
    VitaSharp.Renderer.Vulkan.ShaderCompiler? _spirv;

    /// <summary>The capture's shaders.tsv compiler (ShaderCompiler.ForChecks), made at the first capture.</summary>
    VitaSharp.Renderer.Vulkan.ShaderCompiler SpirvCheck()
    {
        lock (_spirvLock)
        {
            return _spirv ??= VitaSharp.Renderer.Vulkan.ShaderCompiler.ForChecks();
        }
    }

    public void Dispose()
    {
        lock (_surfaceLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        TrophyNotifications.Unlocked -= OnTrophy;
        _stats.Stop();
        _goodRunTimer?.Dispose();
        RecordStatistics();
        try
        {
            GameProcessMarker.SessionEnded(AppServices.Data.GameProcessFile, global::Android.OS.Process.MyPid());
        }
        catch (IOException) { }
        Log.Info($"Session of {_game.TitleId} ends after {_played.Elapsed:hh\\:mm\\:ss}, {Frames} frames");
        // a recording still running is completed (its GPU dump while the GPU worker runs)
#if VITASHARP_DEVELOPER
        Core.Util.Developer.AutoCapture.Detach();
#endif
        Capture.StopAndWait(300000);
        // an orderly end: a fault the runtime handled is not a crash (Util/NativeCrashRecord.cs)
        VitaSharp.Core.Util.NativeCrashRecord.MarkCleanExit();
        Capture.Dispose();
        lock (_spirvLock)
        {
            _spirv?.Dispose();
            _spirv = null;
        }
        // a GPU dump still recording is completed while the GPU worker runs
        if (GpuDumpRecorder.Current is { } dump && dump.StopNow(15000) == null)
            Log.Warn("[gpudump] the recording did not finish in time");
        try
        {
            _emu.Stop();
            EmulationPause.Resume("session ended"); // the clock and the parked threads let go (they see the stop)
            _boot?.Join(5000);
            if (_emuStarted)
                _stats.WriteFinal(); // the desktop Runner's end-of-run lines (SessionReport)
            Performance.Dispose();
            _emu.Dispose();
            _multicastLock?.Release();
            // the renderer the emulator disposed kept the window's device for a next one: there is none
            lock (_surfaceLock)
            {
                _rendererOptions.ReleaseKeptDevice();
            }
        }
        catch (Exception e)
        {
            Log.Warn($"Shutdown: {e.Message}");
        }
        Log.Flush();
    }

    int _recorded;

    /// <summary>
    /// Adds the play time and average FPS to the game's statistics (once). Called when the player leaves the game,
    /// before the activity finishes: the screens' activity resumes (and re-reads the statistics) as soon as this one
    /// finishes, before its onDestroy runs, so recording only there showed the previous numbers.
    /// </summary>
    /// <summary>The per-game MSAA option now: "" (native), "ss" (2x supersampling) or "off" (one sample).</summary>
    public string MsaaValue => _rendererOptions.Msaa ?? "";

    /// <summary>Changes the per-game MSAA option while the game runs (the pause menu's "MSAA", the desktop's F3): saved
    /// for the title, and the renderer is replaced between two scenes with the new mode (as a state load does; its
    /// caches are built again).</summary>
    public void SetMsaa(string mode)
    {
        string? value = mode.Length > 0 ? mode : null;
        try
        {
            var gs = GameSettings.Load(AppServices.Data.GameSettingsFile(_game.TitleId));
            gs.Msaa = value;
            AppServices.SaveGameSettings(_game.TitleId, gs);
        }
        catch (Exception e)
        {
            Log.Warn($"MSAA setting: {e.Message}");
        }
        _rendererOptions.Msaa = value;
        if (!_started)
        {
            return;
        }

        string name = value ?? "native";
        Task.Run(() =>
        {
            var why = SaveStates.ReplaceBackendBetweenScenes(_emu, () =>
            {
                lock (_surfaceLock)
                {
                    return _renderer = NewRenderer();
                }
            });
            if (why != null)
            {
                Log.Warn($"MSAA {name} applies at the next start: {why}");
            }
            else
            {
                Log.Info($"MSAA {name}: renderer replaced");
            }
        });
    }

    /// <summary>The frame rate option's value now ("" = native, "30", "60", "unlimited").</summary>
    public string FrameRateValue
    {
        get
        {
            VitaSharp.Core.Hle.Modules.FrameRateMode mode = VitaSharp.Core.Hle.Modules.FrameRate.Mode;
            return mode == VitaSharp.Core.Hle.Modules.FrameRateMode.Native ? "" : VitaSharp.Core.Hle.Modules.FrameRate.Name(mode);
        }
    }

    /// <summary>Changes the per-game frame rate while the game runs: saved for the title and applied at the next display
    /// wait (the mode is read on every vblank wait, as the desktop's F2 hotkey does).</summary>
    public void SetFrameRate(string value)
    {
        try
        {
            var gs = GameSettings.Load(AppServices.Data.GameSettingsFile(_game.TitleId));
            gs.FrameRate = value.Length > 0 ? value : null;
            AppServices.SaveGameSettings(_game.TitleId, gs);
        }
        catch (Exception e)
        {
            Log.Warn($"Frame rate setting: {e.Message}");
        }
        VitaSharp.Core.Hle.Modules.FrameRate.Mode = VitaSharp.Core.Hle.Modules.FrameRate.Parse(value);
        Log.Info($"Frame rate: {VitaSharp.Core.Hle.Modules.FrameRate.Name(VitaSharp.Core.Hle.Modules.FrameRate.Mode)} (pause menu)");
    }

    public void RecordStatistics()
    {
        if (Interlocked.Exchange(ref _recorded, 1) != 0)
            return;
        _played.Stop();
        try
        {
            var stats = GameSettings.Load(AppServices.Data.GameSettingsFile(_game.TitleId));
            stats.RecordSession(_played.Elapsed, Frames, DateTime.UtcNow);
            AppServices.SaveGameSettings(_game.TitleId, stats);
            AppServices.ReloadPrefs();
            AppServices.Prefs.LastPlayed = _game.TitleId;
            AppServices.SavePrefs();
        }
        catch (Exception e)
        {
            Log.Warn($"Play statistics: {e.Message}");
        }
    }
}
