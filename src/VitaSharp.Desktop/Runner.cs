using System.Diagnostics;
using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Host;
using VitaSharp.HostDevices;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Desktop;

/// <summary>Boots a title in a window (default) or headless (--headless, for automated testing).</summary>
public static class Runner
{
    static FrameFindings? _flicker;
    static double _flickerThreshold = 6;

    internal static string? Opt(string[] options, string name) =>

        options.FirstOrDefault(o => o.StartsWith(name + "="))?[(name.Length + 1)..];

    /// <summary>The Vita microphone for a --microphone= value ("" or null = the default capture device, "none", "tone[:HZ]",
    /// a device name or index): OpenAL Soft's capture, null for "none".</summary>
    internal static IMicrophoneSource? CreateMicrophone(string? value) =>
        MicrophoneSpec.Parse(value).CreateSource(spec => DesktopMicrophone.TryCreate(spec));

    /// <summary>The SceLibLocation source of --location=: off, a fixed position, or "system", the PC's own location
    /// service (<see cref="SystemLocation"/>). The position itself is never logged.</summary>
    internal static ILocationSource? CreateLocation(string? value)
    {
        LocationSpec spec = LocationSpec.Parse(value);
        ILocationSource? source = spec.CreateSource(SystemLocation.TryCreate);
        if (source != null)
        {
            string kind = spec.Kind == LocationSpecKind.System ? "the PC's location service" : "a fixed position";
            Log.Info($"Location: on ({kind}); withheld while Gravar tudo is armed or recording, unless --capture-location");
        }

        return source;
    }

    /// <summary>A trace filter: --name=value, or --name value as the HLE docs write it (without this the filter was
    /// silently ignored).</summary>
    internal static string? TraceOpt(string[] options, string name)
    {
        if (Opt(options, name) is { } v)
        {
            return v;
        }

        int i = Array.IndexOf(options, name);
        return i >= 0 && i + 1 < options.Length && !options[i + 1].StartsWith("--", StringComparison.Ordinal) ? options[i + 1] : null;
    }

    /// <summary>--system-language=&lt;0-19&gt;: a SceSystemParamLang, null when absent or not one.</summary>
    internal static int? SystemLanguageOpt(string[] options)
    {
        if (int.TryParse(Opt(options, "--system-language"), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int language)
            && VitaSharp.Core.Firmware.SystemLanguage.IsValid(language))
        {
            return language;
        }

        return null;
    }

    /// <summary>--load-shader-cache=on|off, or its earlier name --precompile-shaders (accepted with a warning that names
    /// the new one); null when absent.</summary>
    internal static bool? LoadShaderCacheChoice(string[] options)
    {
        bool? choice = OnOff(options, VitaSharp.Core.Gpu.ShaderCacheLoad.Option);
        if (choice == null && Opt(options, VitaSharp.Core.Gpu.ShaderCacheLoad.OldOption) != null)
        {
            Log.Warn($"{VitaSharp.Core.Gpu.ShaderCacheLoad.OldOption} is the earlier name of {VitaSharp.Core.Gpu.ShaderCacheLoad.Option} "
                + "(it loads the shader cache of earlier sessions, it does not precompile): use the new name");
            choice = OnOff(options, VitaSharp.Core.Gpu.ShaderCacheLoad.OldOption);
        }

        return choice;
    }

    /// <summary>--load-shader-cache and --precompile-code (both default on, like the launcher); when either is on, a
    /// background reader of standard input takes the launcher's <see cref="VitaSharp.Core.Gpu.ShaderCacheLoad.CancelCommand"/>
    /// and <see cref="VitaSharp.Core.Cpu.CodePrecompileLog.CancelCommand"/> (each stops its own wait).</summary>
    static (bool ShaderCache, bool Code) BootWaitOpts(string[] options)
    {
        bool shaderCache = LoadShaderCacheChoice(options) ?? true;
        bool code = OnOff(options, VitaSharp.Core.Cpu.CodePrecompileLog.Option) ?? true;
        if ((shaderCache || code) && Console.IsInputRedirected)
        {
            var reader = new Thread(() =>
            {
                try
                {
                    while (Console.In.ReadLine() is { } line)
                    {
                        if (line.Trim() == VitaSharp.Core.Gpu.ShaderCacheLoad.CancelCommand)
                        {
                            VitaSharp.Core.Gpu.ShaderCacheLoad.Cancel();
                        }
                        else if (line.Trim() == VitaSharp.Core.Cpu.CodePrecompileLog.CancelCommand)
                        {
                            VitaSharp.Core.Cpu.CodePrecompileLog.Cancel();
                        }
                        else if (VitaSharp.Core.Boot.BootProgress.TryParseLauncherLog(line, out string? launcherLine))
                        {
                            // the launcher's focus hand-off from its loading window: in this log, so F8 has it
                            Log.Info("[launcher] " + launcherLine);
                        }
                    }
                }
                catch (IOException)
                {
                    // the launcher closed the pipe
                }
            })
            {
                Name = "Boot wait cancel",
                IsBackground = true,
            };
            reader.Start();
        }

        return (shaderCache, code);
    }

    /// <summary>--name=on|off (also 1/0, true/false, yes/no); null when absent or not recognised.</summary>
    internal static bool? OnOff(string[] options, string name)
    {
        var v = Opt(options, name);
        if (v == null)
        {
            return null;
        }

        switch (v.Trim().ToLowerInvariant())
        {
            case "on" or "1" or "true" or "yes":
                return true;
            case "off" or "0" or "false" or "no":
                return false;
            default:
                Log.Warn($"{name}={v} not recognised (use on or off): using the default");
                return null;
        }
    }

    /// <summary>The title-bar notice of a trophy unlock ("Trofeu desbloqueado: <name> (Ouro)").</summary>
    internal static string TrophyNotice(VitaSharp.Core.Hle.Np.TrophyUnlockedEvent e) =>
        Loc.Format("GameTrophyUnlocked", e.Trophy.Name, TrophyToast.GradeName(e.Trophy.Grade));

    /// <summary>
    /// --env=KEY=VALUE (repeatable): sets an environment switch for this run, the same as setting it before starting
    /// (run, test, boot-shell and rerun; replay-gpu has its own, merged with the dump's recorded switches). Applied
    /// before anything reads them (renderer and shader generator switches are read once, when their types initialise).
    /// Options are first-match-wins, so for a key given twice (command line before a scenario's args=) the first wins.
    /// </summary>
    internal static void ApplyEnvOptions(string[] options)
    {
        var seen = new HashSet<string>();
        foreach (var e in options)
        {
            if (!e.StartsWith("--env=", StringComparison.Ordinal))
            {
                continue;
            }

            var kv = e["--env=".Length..];
            int eq = kv.IndexOf('=');
            if (eq <= 0)
            {
                Log.Warn($"{e} ignored (use --env=KEY=VALUE)");
                continue;
            }
            if (!seen.Add(kv[..eq]))
            {
                continue;
            }

            Environment.SetEnvironmentVariable(kv[..eq], kv[(eq + 1)..]);
            Console.WriteLine($"Environment: {kv}");
        }
    }

    public static int Run(string appPath, string[] options)
    {
        ApplyEnvOptions(options);
        // 1 ms system timer resolution while a game runs (guest wait timeouts and audio/vsync pacing rely on it), kept
        // when the window is minimized or hidden (Windows 11 drops the request then: Util/HostTimerResolution.cs)
        HostTimerResolution.Begin();
        // guest threads and the GPU worker above normal host priority (docs/notes/thread-priority.md); VITASHARP_HOST_PRIO wins
        HostThreads.Enabled = OnOff(options, "--host-prio") ?? true;
        try
        {
            // a reboot of the emulated system (kscePowerRequestSoftReset, the syscon's reset) ends the session and
            // boots the same target again, as the console's boot runs again after a reset
            while (true)
            {
                s_rebootRequested = false;
                int result = RunCore(appPath, options);
                if (!s_rebootRequested)
                {
                    return result;
                }

                Log.Info("The emulated system rebooted: booting it again");
                // the launcher's loading window is only for the first boot: a reboot shows its window as before
                s_launcherLoadingScreenDone = true;
            }
        }
        catch (Exception failure) when (ReportStartFailure(appPath, failure, VitaSharp.Core.Boot.BootProgress.Last, Console.Error))
        {
            // a failed start: the reason is on the error output; the emulator's threads may still be up, so the
            // process ends here with the failure code
            Log.Flush();
            Environment.Exit(TitleLaunchFailure.ExitCode);
            return TitleLaunchFailure.ExitCode;
        }
        finally
        {
            HostTimerResolution.End();
        }
    }

    /// <summary>The session ended because the emulated system rebooted: <see cref="Run"/> boots it again.</summary>
    static volatile bool s_rebootRequested;

    /// <summary>The launcher's loading window was shown for this process's first boot (<see cref="VitaSharp.Core.Boot.BootProgress.LauncherScreenOption"/>).</summary>
    static bool s_launcherLoadingScreenDone;

    /// <summary>--window-pos=X,Y: where the game window opens (the launcher's loading window's place), null when unset or invalid.</summary>
    internal static Silk.NET.Maths.Vector2D<int>? WindowPositionOpt(string[] options)
    {
        if (Opt(options, "--window-pos")?.Split(',') is [var xs, var ys]
            && int.TryParse(xs, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int x)
            && int.TryParse(ys, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int y))
        {
            return new Silk.NET.Maths.Vector2D<int>(x, y);
        }

        return null;
    }

    /// <summary>
    /// The first step of closing the "Gravar tudo" recordings a dead session left open under <paramref name="capturesRoot"/>
    /// (its process died while recording and no launcher closed them; docs/notes/session-capture.md): their log and
    /// crash record are read before this session's log takes the dead one's place.
    /// </summary>
    internal static List<CaptureCrashSalvage.Claimed> CollectDeadCaptures(string capturesRoot)
    {
        try
        {
            return CaptureCrashSalvage.CollectOrphans(capturesRoot, "the next start");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the captures root cannot be read: nothing to close, the game starts as before
            return [];
        }
    }

    /// <summary>The rest of <see cref="CollectDeadCaptures"/>: the analysis, the privacy pass and the zip.</summary>
    internal static void FinishDeadCaptures(List<CaptureCrashSalvage.Claimed> captures, CapturePrivacy? privacy = null)
    {
        foreach (CaptureCrashSalvage.Claimed claimed in captures)
        {
            CaptureCrashSalvage.Finish(claimed, privacy);
        }
    }

    static int RunCore(string appPath, string[] options)
    {
        // watchpoints are compiled out unless enabled before the CPU helpers are first used
        if (options.Any(o => o.StartsWith("--watch")))
        {
            Environment.SetEnvironmentVariable(EnvVars.Watch, "1");
        }

        bool trace = options.Contains("--trace-hle");
        bool noJit = options.Contains("--no-jit");
        bool headless = options.Contains("--headless") || Opt(options, "--seconds") != null;
        if (options.Contains("--debug"))
        {
            Log.Level = LogLevel.Debug;
        }
        // the detailed log for the whole run (developers; the player gets it inside an F8 capture), see docs/notes/debug-mode.md
        if (options.Contains("--debug-mode") || Environment.GetEnvironmentVariable(EnvVars.DebugMode) is "1" or "on" or "true")
        {
            DebugMode.Enable();
        }
        // recordings a dead session left open (no launcher closed them): their log and crash record are read before
        // this session's log takes last.log's place; the analysis and the zip once the log is open, in the background
        List<CaptureCrashSalvage.Claimed> deadCaptures = CollectDeadCaptures(SessionCaptureControl.Root);
        // logs/last.log for this session, the previous sessions kept as logs/<time>_<title>.log
        if (Opt(options, "--log") is { } logPath)
        {
            Log.OpenFile(logPath);
        }
        else
        {
            LogFiles.OpenSession(Path.Combine(Program.DataRoot, "logs"), LogFiles.TitleOf(appPath));
        }

        if (deadCaptures.Count > 0)
        {
            _ = Task.Run(() => FinishDeadCaptures(deadCaptures));
        }

        Log.Info("Data folder: " + DataPaths.Current.Describe());
        if (DataPaths.Current.Warning.Length > 0)
        {
            Log.Warn("Data folder: " + DataPaths.Current.Warning);
        }

        if (PhoneProfile.Active)
        {
            Log.Info($"Phone profile: {PhoneProfile.Describe(Environment.GetEnvironmentVariable)}");
        }

        if (DebugMode.Enabled)
        {
            Log.Info("[dbg] debug mode on (first-use logging, HLE errors, anomaly checks, periodic PERF, deduplicated warnings)");
        }

        // where this session's log is: the launcher shows it when a start fails and says there how this process died
        VitaSharp.Core.Boot.BootProgress.ReportLogFile(Log.FilePath);
        InstallCrashLogging();
        Log.Info(HostTimerResolution.Line());
        // the GC's configuration, and VITASHARP_GC_TRACE=1 starts the PERF gc phases trace
        foreach (string line in GcPhaseTrace.StartupLines())
        {
            Log.Info(line);
        }

        if (HostProcessMitigations.Line() is { } mitigations)
        {
            Log.Info(mitigations);
        }

        // --ime-text=<text>: every IME dialog / SceIme keyboard is answered with this text and Enter, without any UI
        // (automated runs; "\n" in the value is a line break for multiline dialogs)
        if (Opt(options, "--ime-text") is { } imeText)
        {
            VitaSharp.Core.Hle.Modules.CommonDialog.ImeDefaultText = imeText.Replace("\\n", "\n");
            Log.Info($"IME: scripted answer \"{imeText}\" (--ime-text)");
        }

        // --video-decoder=auto|sw|<FFmpeg hwaccel device> (default: VITASHARP_VIDEO_HW, else auto = software; hw or a device: hardware with software fallback)
        if (Opt(options, "--video-decoder") is { } vdec && VitaSharp.Core.Media.VideoDecoders.Backend is VitaSharp.Core.Media.FFmpegVideoBackend ffv)
        {
            ffv.Configure(vdec);
        }
        // --psn=on|off: emulated PSN account signed in or signed out (default: no network, NP signed out, like Vita3K); --psn-id=<online id> names the account
        // (launcher: Configuracoes > Geral > Rede e PSN). Nothing is ever sent to Sony's servers.
        // --net=off|real (default VITASHARP_NET, else off): real internet for SceNet/SceHttp; --net-allow=h1,h2 limits it to
        // those hosts (default VITASHARP_NET_ALLOW). Sony's servers are always blocked.
        string? netOpt = Opt(options, "--net") ?? Environment.GetEnvironmentVariable(EnvVars.Net);
        var netMode = NetConfig.ParseMode(netOpt);
        if (netOpt != null && netMode == null)
        {
            Log.Warn($"--net={netOpt} not recognised (use off or real): internet stays off");
        }

        var net = new NetConfig(netMode ?? NetMode.Off,
            (Opt(options, "--net-allow") ?? Environment.GetEnvironmentVariable(EnvVars.NetAllow))?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        // --rpcn=host[:port] --rpcn-user=<name> [--rpcn-token=]: Score/TUS on an RPCN server (real internet only); the
        // password comes from VITASHARP_RPCN_PASSWORD (the launcher sets it) so it never appears on a command line
        VitaSharp.Core.Hle.Np.Rpcn.RpcnConfig? rpcn = null;
        if (VitaSharp.Core.Hle.Np.Rpcn.RpcnConfig.ParseServer(Opt(options, "--rpcn")) is { } server)
        {
            string user = Opt(options, "--rpcn-user") ?? "";
            string pass = Environment.GetEnvironmentVariable(EnvVars.RpcnPassword) ?? "";
            if (user.Length == 0 || pass.Length == 0)
            {
                Log.Warn($"--rpcn={server.Host}: needs --rpcn-user and the password in {EnvVars.RpcnPassword}; using the local PSN services");
            }
            else
            {
                rpcn = new VitaSharp.Core.Hle.Np.Rpcn.RpcnConfig(server.Host, server.Port, user, pass, Opt(options, "--rpcn-token") ?? "");
            }
        }
        string? psnId = Opt(options, "--psn-id") ?? (rpcn != null && PsnAccount.IsValidOnlineId(rpcn.User) ? rpcn.User : null);
        if (psnId != null && !PsnAccount.IsValidOnlineId(psnId))
        {
            Log.Warn($"--psn-id={psnId} is not a valid online ID (3-16 letters, digits, '-' or '_', starting with a letter): using {PsnAccount.DefaultOnlineId}");
        }
        // --psn-local=on|off: local PSN services (TUS / Cross-Save, rankings, tickets, matching, in <data>/np; default on)
        // or every PSN server request failing as unreachable
        var psn = PsnAccount.Create(OnOff(options, "--psn") ?? PsnAccount.Default.SignedIn, psnId, OnOff(options, "--psn-local") ?? true);
        // --lle-modules=libsas,libatrac: also load these from the installed firmware although VitaSharp has HLE for
        // them; --hle-modules=libult,...: keep these on HLE even when the game or the firmware has the module
        // (defaults: VITASHARP_LLE_MODULES / VITASHARP_HLE_MODULES)
        static string[]? ModuleListOpt(string[] o, string name) => Opt(o, name)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (FirmwareInfo.Read(Program.FsRoot) is { } fw)
        {
            Log.Info($"Firmware {fw.Display} installed ({string.Join(", ", fw.Partitions)})");
        }
        else
        {
            Log.Info("No firmware installed: Json runs on HLE; system libraries without HLE (Xml, Sqlite...) are unavailable");
        }
        // a window and a headless run alike (the launcher passes them: "Clock da CPU", "Taxa de quadros" per game)
        if (long.TryParse(Opt(options, "--cpu-mips"), out var mips))
        {
            VitaSharp.Core.Cpu.CpuCore.InstructionsPerSecond = mips * 1_000_000;
        }

        if (long.TryParse(Opt(options, "--cpu-mhz"), out var cpuMhz))
        {
            VitaSharp.Core.Cpu.CpuCore.InstructionsPerSecond = cpuMhz * 1_000_000; // 0 = unpaced
        }
        // --system-language=<0-19>: the SceSystemParamLang the game reads (the launcher's "Idioma do sistema" per game)
        if (SystemLanguageOpt(options) is int systemLanguage)
        {
            Log.Info($"System language: {systemLanguage} (--system-language; the game reads it instead of the system's)");
        }
        else if (Opt(options, "--system-language") is { } badLanguage)
        {
            Log.Warn($"--system-language={badLanguage} not recognised (use 0-19): the system's language");
        }

        // --frame-rate=native|30|60|unlimited: vblanks per flip (the launcher's "Taxa de quadros" per game)
        if (Opt(options, "--frame-rate") is { } frameRate)
        {
            VitaSharp.Core.Hle.Modules.FrameRate.Mode = VitaSharp.Core.Hle.Modules.FrameRate.Parse(frameRate);
        }

        if (VitaSharp.Core.Hle.Modules.FrameRate.Mode != VitaSharp.Core.Hle.Modules.FrameRateMode.Native)
        {
            Log.Info($"Frame rate: {VitaSharp.Core.Hle.Modules.FrameRate.Label} (--frame-rate)");
        }
        // storage speed: the Vita memory card's by default (VITASHARP_IO_SPEED); --fast-loading[=on|off] is the launchers'
        // "Carregamento rapido" (per game or the global default: no read speed limit), --io-speed=<MB/s> sets it (0 = instant)
        if (options.Contains("--fast-loading"))
        {
            VitaSharp.Core.Util.IoTiming.FastLoading = true;
        }
        else if (OnOff(options, "--fast-loading") is { } fastLoading)
        {
            VitaSharp.Core.Util.IoTiming.FastLoading = fastLoading;
        }

        if (Opt(options, "--io-speed") is { } ioSpeed)
        {
            if (VitaSharp.Core.Util.IoTiming.ParseSpeed(ioSpeed) is { } bps)
            {
                VitaSharp.Core.Util.IoTiming.BytesPerSecond = bps;
            }
            else
            {
                Log.Warn($"--io-speed={ioSpeed} not recognised (use MB/s, vita or fast): using the default");
            }
        }
        Log.Info(VitaSharp.Core.Util.IoTiming.FastLoading ? "Storage: fast loading (no read speed limit)"
            : $"Storage: {VitaSharp.Core.Util.IoTiming.BytesPerSecond / 1e6:0.#} MB/s (the Vita memory card's speed is {VitaSharp.Core.Util.IoTiming.VitaBytesPerSecond / 1e6:0} MB/s)");
        // --cpu=native|il|interp selects the CPU backend (default: VITASHARP_CPU, else the best one the host supports)
        (bool ShaderCache, bool Code) bootWait = BootWaitOpts(options);
        VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Firmware);
        // --model=pstv: the launcher's "Modelo" (a PlayStation TV; default VITASHARP_MODEL, else the handheld)
        VitaSharp.Core.Hle.ConsoleModel model = VitaSharp.Core.Hle.ConsoleIdentity.ParseModel(Opt(options, "--model") ?? Environment.GetEnvironmentVariable(EnvVars.Model));
        FirmwareLibraries.Prepare(Program.FsRoot, model);
        using var emu = new Emulator(new EmulatorOptions
        {
            FsRoot = Program.FsRoot,
            Model = model,
            EnableJit = !noJit,
            CpuBackend = Opt(options, "--cpu"),
            TraceHle = trace,
            PatchDir = Path.Combine(Program.DataRoot, "patches"),
            Psn = psn,
            NpRoot = Path.Combine(Program.DataRoot, "np"),
            Net = net,
            Rpcn = rpcn,
            LleModules = ModuleListOpt(options, "--lle-modules"),
            HleModules = ModuleListOpt(options, "--hle-modules"),
            // --kernel-plugins=on|off: the emulator option "Enable Kernel Plugins" (launcher: Configuracoes > Avancado;
            // default VITASHARP_KERNEL_PLUGINS, else off = the pure firmware, no plugin)
            KernelPlugins = OnOff(options, "--kernel-plugins"),
            // --psp-kernel=auto|firmware|reimplementation: the emulator option "PSP kernel" (launcher: Configuracoes >
            // Avancado; default VITASHARP_PSP_KERNEL, else auto = the user's firmware file when there, else the
            // reimplementation)
            PspKernel = VitaSharp.Core.Compat.Psp.PspKernelChoice.ParseSetting(Opt(options, "--psp-kernel")),
            // --system-language=<0-19>: the launcher's "Idioma do sistema" per game (SceSystemParamLang the game reads)
            SystemLanguage = SystemLanguageOpt(options),
            // --load-shader-cache=on|off: the launcher's "Carregar o cache de shaders antes de jogar" (per game or the global
            // default, on): the recorded shaders and pipelines are built before the game starts; "cancel-shader-cache-load"
            // on standard input stops the wait
            LoadShaderCacheBeforeStart = bootWait.ShaderCache,
            // --precompile-code=on|off: the launcher's "Precompilar codigo ARM": the modules' ARM code (the blocks earlier
            // sessions ran, or the code reached from the entry points) is translated before the game starts;
            // "cancel-code-precompile" on standard input stops the wait
            PrecompileCode = bootWait.Code,
            // --code-cache=<dir>|off: the code cache (the blocks each module ran); default <data>/codecache
            CodeCacheDir = Opt(options, "--code-cache") is { } codeCache ? (codeCache == "off" ? null : codeCache) : Path.Combine(Program.DataRoot, "codecache"),
            // the blocks' translated code (VITASHARP_JIT_CODE_STORE=1, ARM64 hosts), also off with --code-cache=off
            CodeStoreDir = Opt(options, "--code-cache") == "off" ? null : Path.Combine(Program.DataRoot, "codestore"),
        });
        var fatal = new ManualResetEventSlim();
        emu.Fatal += (t, e) => fatal.Set();

        var rendererOptions = new VulkanRendererOptions
        {
            ShaderCacheDir = Opt(options, "--shader-cache") ?? Path.Combine(Program.DataRoot, "shadercache"),
            Validation = options.Contains("--validation"),
            VSync = !options.Contains("--no-vsync"),
            // stutter options (launcher: Configuracoes > Geral > Desempenho); VITASHARP_ASYNC_SHADERS,
            // VITASHARP_ASYNC_PIPELINES and VITASHARP_SHADER_WORKERS override them
            AsyncShaders = OnOff(options, "--async-shaders") ?? true,
            AsyncPipelines = OnOff(options, "--async-pipelines") ?? true,
            // --compile-on-program-load=on|off: shaders and pipelines compiled when the game creates its programs
            // (VulkanRenderer.ProgramLoad.cs; default on, VITASHARP_COMPILE_ON_PROGRAM_LOAD overrides it)
            CompileOnProgramLoad = OnOff(options, "--compile-on-program-load") ?? true,
            ShaderWorkers = int.TryParse(Opt(options, "--shader-workers"), out var shaderWorkers) && shaderWorkers > 0 ? shaderWorkers : 0,
            // --gpu-profile=adreno|mali|desktop: behave as that GPU class (test the mobile paths on a desktop GPU)
            GpuProfile = Opt(options, "--gpu-profile"),
            // --gpu=<name|index>: the launcher's "GPU" choice (global or the game's own); VITASHARP_GPU_DEVICE wins over
            // it, and a device no longer there falls back to the automatic order (Core/Gpu/GpuDeviceChoice.cs)
            GpuDevice = Opt(options, Core.Gpu.GpuDeviceChoice.Option),
            // --res-scale=0.75|0.5|2|3|4: internal resolution below or above native (VITASHARP_RES_SCALE; VulkanRenderer.ResScale.cs)
            ResScale = float.TryParse(Opt(options, "--res-scale"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var resScale) ? resScale : 0,
            // --msaa=native|ss|off: MSAA scenes (VITASHARP_MSAA; F3 changes it while the game runs)
            Msaa = Opt(options, "--msaa"),
        };
        // before the window, which may load Vulkan, and with it the driver, on its own
        rendererOptions.DriverDiskCacheDir = DriverDiskCache.TitleFolder(rendererOptions.ShaderCacheDir, LogFiles.TitleOf(appPath), DriverDiskCache.HasNvidiaDriver());
        DriverDiskCache.Use(rendererOptions.DriverDiskCacheDir);
        // --flicker-check[=threshold]: every presented frame is read back small and run, at the end, through the capture
        // report's picture rules (FrameFindings: [flash] of the whole picture or a 4x4 cell, black flashes, frozen
        // pictures; test scenarios turn it on): FLICKER lines in the log and the report, and findings.txt
        // (--findings-out=DIR, default the --dump-frames folder) in the format replay-gpu --findings and verify write
        if (options.Any(o => o == "--flicker-check" || o.StartsWith("--flicker-check=")))
        {
            _flickerThreshold = double.TryParse(Opt(options, "--flicker-check"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ft) && ft > 0 ? ft : 6;
            FrameFindings findings = _flicker = new FrameFindings();
            rendererOptions.FrameSink = (n, px, w, h) => findings.Add(FlickerFrame(n), px, w, h);
        }
        if (RetiredShaderSwitches.OptionNote(options) is { } retiredOption)
        {
            Log.Warn(retiredOption);
        }

        if (headless)
        {
            return RunHeadless(emu, appPath, options, rendererOptions, fatal);
        }
        // --dump-frames in a window too (the windowed path's frames, e.g. a VITASHARP_HIDDEN_WINDOW=1 check)
        if (options.Any(o => o.StartsWith("--dump-frames")) && ApplyFrameDumpOptions(options, rendererOptions) is { } windowDumpDir)
        {
            Log.Info($"Frame dumps: {windowDumpDir}");
        }

        // the launcher shows its loading window from the click on (--loading-screen=launcher): this window stays hidden
        // until the game is ready, at the loading window's place (--window-pos), on the first boot of the process
        bool launcherScreen = options.Contains(VitaSharp.Core.Boot.BootProgress.LauncherScreenOption) && !s_launcherLoadingScreenDone;
        VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Input);
        using var window = new WindowHost("VitaSharp", Opt(options, "--scale") is { } s ? int.Parse(s) : 1, options.Contains("--fullscreen"),
            startHidden: launcherScreen, position: launcherScreen ? WindowPositionOpt(options) : null);
        // a hidden test window (VITASHARP_HIDDEN_WINDOW=1) stays silent too: the PC may be in use
        VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Audio);
        using var audio = Environment.GetEnvironmentVariable(EnvVars.HiddenWindow) == "1" ? null : OpenAlAudio.TryCreate(Opt(options, "--audio-device"));
        // scripted input also works in a window (automated checks of the windowed path: swapchain, LoadExec)
        var scripted = Opt(options, "--input") is { } windowScript ? new ScriptedInput(windowScript) : null;
        if (scripted != null)
        {
            // "fN+S" steps count the window loop's time (a stopped window thread does not skip a step the overlays
            // read); subscribed before the overlays, so each update reads the clock it has just advanced
            window.Tick += scripted.WindowTick;
        }

        emu.Host.Input = scripted ?? (IInputBackend)window;
        // a PS TV's controllers vibrate (sceCtrlSetActuator); a script has none
        emu.Host.Vibration = scripted == null ? window.Vibration : null;
        // and show the colour of its light bar (sceCtrlSetLightBar); closing the controllers gives it back
        if (scripted == null && emu.Options.Model == VitaSharp.Core.Hle.ConsoleModel.PsTv)
        {
            emu.Host.LightBar = window.LightBar;
            var lightBars = new VitaSharp.Core.Host.ControllerLightBars(window.LightBar);
            window.Tick += () => lightBars.Update(emu.Vita.Foreground, EmulationPause.IsUserPaused);
        }

        // motion sensors: the controller's gyro (SDL), or the script's tilt steps
        emu.Host.Motion = scripted ?? window.Motion;
        emu.Host.Audio = audio;
        // SceCamera sources: --camera= sets both Vita cameras, --camera-front= / --camera-back= one (webcam name or
        // index, "none" = grey, or a .png/.jpg picture); unset = front first webcam, back the next other webcam
        var (camFront, camBack) = CameraSpec.FromOptions(Opt(options, "--camera"), Opt(options, "--camera-front"), Opt(options, "--camera-back"));
        emu.Host.Camera = FlashCapCamera.CreateForVita(camFront, camBack);
        // "Ativar cartas VR" (--ar-cards=on, off by default): the rear camera and the motion sensors come from the
        // "Ambiente AR virtual"; off leaves the cameras and sensors above untouched
        // the panel's switch turns it on and off while the game runs (saved as the game's own choice)
        window.ArSwitch = VitaSharp.Core.Host.ArCards.ArCardsOption.Install(emu.Host, OnOff(options, VitaSharp.Core.Host.ArCards.ArCardsOption.Option) == true,
            VitaSharp.Core.Host.ArCards.ArCardsOption.CardFolder(Program.DataRoot),
            VitaSharp.Core.Host.ArCards.ArCardsOption.ParseBackground(Opt(options, VitaSharp.Core.Host.ArCards.ArCardsOption.BackgroundOption)),
            OnOff(options, VitaSharp.Core.Host.ArCards.ArCardsOption.TouchOnlyOption) == true);
        // SceAudioIn: --microphone= (capture device name or index, "none", or "tone[:HZ]"); unset = the default capture
        // device, except in hidden test windows (VITASHARP_HIDDEN_WINDOW=1), which stay off the PC's microphone
        emu.Host.Microphone = Environment.GetEnvironmentVariable(EnvVars.HiddenWindow) == "1" && Opt(options, "--microphone") == null
            ? null
            : CreateMicrophone(Opt(options, "--microphone"));
        // SceLibLocation: --location= (off by default; "latitude,longitude[,altitude[,accuracy]]" a fixed position)
        emu.Host.Location = CreateLocation(Opt(options, "--location"));
        // SceHid: --bt-keyboard-mouse=on pairs the PC keyboard and mouse with the Vita as Bluetooth devices (off by
        // default: the keyboard is the controller; with it the keys go to both)
        if (OnOff(options, "--bt-keyboard-mouse") == true)
        {
            emu.Host.HidKeyboard = window.HidKeyboard = new HidKeyboard();
            emu.Host.HidMouse = window.HidMouse = new HidMouse();
            Log.Info("SceHid: the PC keyboard and mouse are paired with the Vita");
        }

        // ad hoc: --adhoc-lan=on puts the Vita's ad hoc Wi-Fi on the LAN (other instances with it on), plus the stations
        // of --adhoc-peer=host[:port],... (off by default)
        if (OnOff(options, "--adhoc-lan") == true)
        {
            emu.Host.Adhoc = UdpAdhocMedium.Start(Opt(options, "--adhoc-peer"));
        }
        VulkanRenderer? renderer = null;
        var clock = Stopwatch.StartNew();
        long lastFrames = 0, titleTicks = 0;
        double fps = 0;
        // short feedback in the title bar (diagnostic captures), shown for a few seconds instead of the FPS line
        string? status = null;
        long statusUntil = 0;
        // the top-left badge (pause, REC, saving): what it shows now, and until when a short notice keeps it
        string? shownBadge = null;
        long noticeUntil = 0;
        SessionCaptureControl? capture = null;
        SaveStateOverlay? statePickerRef = null;
        void ShowTitle()
        {
            string? st = Environment.TickCount64 < Interlocked.Read(ref statusUntil) ? Volatile.Read(ref status) : null;
            string rate = emu.Vita.Power.Suspended ? Loc.Get("GameStandby")
                : EmulationPause.IsUserPaused ? PauseBadge.Text(window.PauseKeyLabel)
                : EmulationPause.IsPaused ? Loc.Get(statePickerRef?.IsOpen == true ? "SsTitle" : "GameSavingState") : $"{fps:F0} FPS"
                + (VitaSharp.Core.Hle.Modules.FrameRate.Label is { Length: > 0 } fr ? $" ({fr})" : "");
            string rec = capture?.Capture.IsRecording == true ? $"\u25CF REC {RecTime(capture.Capture.RecordingSeconds)} | " : "";
            if (capture?.Capture.SavePercent is int pct && pct >= 0)
            {
                st = Loc.Format("GameSavingRecordingPct", pct);
            }

            HostGuard.Run("window-title", "Window: the title could not be set",
                () => window.Title = st != null ? $"VitaSharp | {rec}{st}" : WindowTitle.Game(rec, emu.TitleId, emu.Title, rate, renderer?.DeviceName));
        }
        // errors stay longer than the short confirmations (a refused save state was gone before it could be read)
        void ShowStatus(string s, int ms)
        {
            Volatile.Write(ref status, s);
            Interlocked.Exchange(ref statusUntil, Environment.TickCount64 + ms);
            ShowTitle();
        }
        var titleTimer = new System.Threading.Timer(_ =>
        {
            // the frames that reached the screen: flips, and the scanout's pictures of a CPU framebuffer changed
            // without a flip (DisplayScanout)
            long frames = VitaSharp.Core.Hle.Modules.Display.FramesShown;
            fps = (frames - lastFrames) / 1.0;
            lastFrames = frames;
            if (++titleTicks % 5 == 0)
            {
                long scanned = Interlocked.Read(ref VitaSharp.Core.Gpu.DisplayScanout.Frames);
                Log.Info($"FPS frame {VitaSharp.Core.Hle.Modules.Display.FramesPresented}: {fps:F0} frames/s{(scanned > 0 ? $" ({scanned} frames shown by the scanout of a CPU framebuffer, without a flip)" : "")}");
            }

            ShowTitle();
            ShowPauseBadge(renderer);
        }, null, 1000, 1000);
        var diag = new Diagnostics(emu, () => renderer, options)
        {
            Status = s => ShowStatus(s, 6000),
            HostInfo = () => $"Window: framebuffer {window.FramebufferSize.Width}x{window.FramebufferSize.Height}, scale option {Opt(options, "--scale") ?? "1"}, fullscreen at start {options.Contains("--fullscreen")}",
        };
        // trophy unlocks: a card in the top-right corner of the window (renderer overlay) and a notice in the title bar,
        // like the console's pop-up
        // --trophy-sound=on|off (launcher "Som de trofeu", on by default): the firmware's notice chime, else a built-in
        // one, on its own OpenAL source when the card appears
        var trophySound = (OnOff(options, "--trophy-sound") ?? true) && audio != null
            ? new Lazy<VitaSharp.Core.Shell.PcmSound>(() =>
            {
                var (pcm, source) = VitaSharp.Core.Shell.TrophySound.Load(Program.FsRoot);
                Log.Info($"Trophy sound: {source}, {pcm.Seconds:F2} s");
                return pcm;
            })
            : null;
        // "Ativar cartas VR": the "Ambiente AR virtual" panel over the game (Tab opens / closes it, also with the option
        // off: its first row turns the option on and off for this game, saved as the game's own choice)
        using var arPanel = window.ArSwitch is { } arSwitch
            ? new ArPanelHost(arSwitch, (bgra, w, h) => renderer?.SetSideOverlay(bgra, w, h), () => window.FramebufferSize, () => window.ArPanelKeyLabel)
            : null;
        window.ArPanel = arPanel;
        if (arPanel != null)
        {
            window.ArPanelKey += arPanel.Toggle;
            window.ArSwitch!.Changed += enabled =>
            {
                if (emu.TitleId is { Length: > 0 } arTitle)
                {
                    Launcher.LauncherSettings.SaveGameArCards(arTitle, enabled);
                }
            };
            // "Cliques e toques so para o jogo": saved as the game's own choice too
            window.ArSwitch!.TouchOnlyChanged += touchOnly =>
            {
                if (emu.TitleId is { Length: > 0 } arTitle)
                {
                    Launcher.LauncherSettings.SaveGameArCardsTouchOnly(arTitle, touchOnly);
                }
            };
        }
        using var trophyToast = new TrophyToast((bgra, w, h) => renderer?.SetOverlay(bgra, w, h), () => window.FramebufferSize.Height,
            trophySound != null ? () => audio!.PlayEffect(trophySound.Value) : null);
        // text entry for the IME dialog and SceIme: an overlay over the game typed with the physical keyboard
        // (Enter / Cross confirm, Esc / Circle cancel)
        // --overlay-dump=<dir>: every panel drawn over the game (IME, message dialogs, save state picker) is also written
        // there as overlay_NNN.png (automated checks of the hidden window, whose frame dumps do not include them)
        string? overlayDump = Opt(options, "--overlay-dump");
        int overlayDumps = 0;
        void ShowCenter(byte[]? bgra, int w, int h)
        {
            renderer?.SetCenterOverlay(bgra, w, h);
            if (overlayDump == null || bgra == null)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(overlayDump);
                Program.WriteBgraPng(Path.Combine(overlayDump, $"overlay_{Interlocked.Increment(ref overlayDumps):D3}.png"), bgra, w, h);
            }
            catch (IOException e)
            {
                Log.WarnOnce("overlay-dump", $"--overlay-dump: {e.Message}");
            }
        }
        var imeOverlay = new ImeOverlay(window, ShowCenter, scripted != null ? () => scripted.GetController(0) : null);
        emu.Host.ImeDialog = imeOverlay;
        emu.Host.TextInput = imeOverlay;
        // system message dialogs (sceMsgDialog, the save data dialog's messages): a panel over the game that waits for the
        // user (arrows / Enter / Esc, d-pad / Cross / Circle, click); --dialogs=auto answers them at once as headless runs do
        var msgOverlay = new MessageOverlay(window, ShowCenter, scripted != null ? () => scripted.GetController(0) : null);
        if (Opt(options, "--dialogs") == "auto")
        {
            Log.Info("Message dialogs: automatic answers (--dialogs=auto)");
        }
        else
        {
            emu.Host.MessageDialog = msgOverlay;
        }
        // the script drives the dialog, not the game, while one is open (as the window's own input does)
        if (scripted != null)
        {
            emu.Host.Input = new DialogGatedInput(scripted, () => window.TextCapture != null);
        }

        VitaSharp.Core.Hle.Np.TrophyNotifications.Unlocked += e => { trophyToast.Enqueue(e); diag.Status?.Invoke(TrophyNotice(e)); };
        // --trophy-toast-test=<seconds>: shows the notification of the title's trophy 1 (nothing is unlocked), to check it
        if (int.TryParse(Opt(options, "--trophy-toast-test"), out int toastAt))
        {
            _ = Task.Delay(TimeSpan.FromSeconds(toastAt)).ContinueWith(_ =>
            {
                var set = VitaSharp.Core.Hle.Np.TrophyPackage.FindSets(appPath).FirstOrDefault();
                var pkg = set.TrpPath != null ? VitaSharp.Core.Hle.Np.TrophyPackage.Load(set.TrpPath, set.CommId) : null;
                if (pkg?.Trophies.Count > 1)
                {
                    trophyToast.Enqueue(new VitaSharp.Core.Hle.Np.TrophyUnlockedEvent(set.CommId, pkg.Title, pkg.Trophies[1], pkg.TrophyIcon(pkg.Trophies[1].Id)));
                }
            });
        }
        // F8: "Gravar tudo", the session capture (docs/notes/session-capture.md), the player's only debugging tool: it has
        // the detailed log, the GPU dump and the diagnostics; the pre-roll is the launcher's "Pre-gravacao"
        capture = new SessionCaptureControl(emu, rendererOptions, () => renderer, options, diag.Status, diag.HostInfo);
        capture.Capture.Options.RecordingChanged = _ => { ShowTitle(); ShowPauseBadge(renderer); };
        window.SessionCaptureToggled += () => capture.Capture.Toggle("F8");
        window.BugMarked += () => capture.Capture.MarkBug("Shift+F8");
        // an --input script's "Ctrl+F8" step (developer runs): a GPU dump alone (docs/notes/gpu-dump.md)
        window.GpuDumpToggled += () => { capture.Capture.NoteKey("Ctrl+F8"); GpuDumpControl.Toggle(emu, () => renderer, options, diag.Status, diag.HostInfo); };
        using var watchdog = new Watchdog(emu, () => renderer);
        // save states: F5/F7 quick save/load, F6 picks a slot, Shift+F5/F7 that slot (SaveStateControl)
        var states = new SaveStateControl(emu, rendererOptions, () => { var r = NewRenderer(rendererOptions); r.AnomalyDetected += diag.OnAnomaly; r.DeviceLost += OnDeviceLost; ShowPauseBadge(r); return renderer = r; }, diag.Status, s => ShowStatus(s, 15000));
        // F6: the save state picker over the game (slots with their pictures and dates), opened on the next slot
        var statePicker = new SaveStateOverlay(window, ShowCenter, states.PathOf, states.LoadProblem,
            scripted != null ? () => scripted.GetController(0) : null);
        statePickerRef = statePicker;
        // the game is paused while the picker is open (the emulator's own pause: no "Pausado" badge), once the picture of
        // the current screen was taken; a game the player had paused stays paused when it closes
        var pickerLock = new object();
        bool pickerPaused = false;
        byte[]? pickerPicture = null;
        Task? pickerGrab = null;
        statePicker.Opened += () =>
        {
            lock (pickerLock)
            {
                pickerPicture = null;
            }

            pickerGrab = Task.Run(() =>
            {
                byte[]? png = EmulationPause.IsPaused ? null : SaveStateControl.GrabThumbnail(rendererOptions, 300);
                lock (pickerLock)
                {
                    if (!statePicker.IsOpen)
                    {
                        return;
                    }

                    pickerPicture = png;
                    if (EmulationPause.Pause("save state picker", @internal: true))
                    {
                        pickerPaused = true;
                    }
                }
                statePicker.SetCurrentPicture(png);
                ShowTitle();
            });
        };
        statePicker.Closed += () =>
        {
            pickerGrab?.Wait(1000);
            lock (pickerLock)
            {
                if (!pickerPaused)
                {
                    return;
                }

                pickerPaused = false;
            }
            EmulationPause.Resume("save state picker");
            ShowTitle();
        };
        statePicker.SaveRequested += slot =>
        {
            states.Select(slot);
            byte[]? png;
            lock (pickerLock)
            {
                png = pickerPicture;
            }

            states.SaveAsync(slot, png);
        };
        statePicker.LoadRequested += slot => { states.Select(slot); states.LoadAsync(slot); };
        statePicker.Deleted += slot => ShowStatus(Loc.Format("StateDeleted", slot == 0 ? Loc.Get("StateQuickLabel") : slot.ToString()), 3000);
        window.SaveStateKey += slot =>
        {
            capture.Capture.NoteKey(slot < 0 ? "F6" : "F5");
            if (slot >= 0)
            {
                states.SaveAsync(slot == 0 ? 0 : states.Slot);
                return;
            }
            states.NextSlot();
            statePicker.Open(states.Slot);
        };
        window.LoadStateKey += slot => { capture.Capture.NoteKey("F7"); states.LoadAsync(slot == 0 ? 0 : states.Slot); };
        states.StartScheduled(options);
        capture.StartScheduled(options);
        var playback = SessionCaptureControl.Playback.Install(emu, rendererOptions, () => renderer, options);
        StartScheduledCaptures(options, diag);
        StartDebugModeToggles(options);
        GpuDumpControl.StartScheduled(emu, () => renderer, options);

        // the GPU driver reset (TDR) or lost the device: the game stops drawing, the process stays up and says so; a state load
        // or a restart makes a new device; "Gravar tudo" saves what it holds of the moment by itself
        void OnDeviceLost(string where)
        {
            ShowStatus(Loc.Get("GameDeviceLost"), 600_000);
            capture?.Capture.SaveOnFailure($"GPU device lost in {where}");
        }

        // pause hotkey (Controles > "Pausar emulacao": P by default, or a controller combination): freezes every guest
        // process, the guest clock and the audio; the window keeps the last frame with a "Pausado" badge
        // the same corner shows "Gravar tudo": a red dot with the elapsed time while it records, the save's progress while
        // it is written (the title bar is not visible in fullscreen); the overlay never reaches the captured frames
        void ShowPauseBadge(VulkanRenderer? r)
        {
            if (r == null)
            {
                return;
            }

            if (Environment.TickCount64 < Interlocked.Read(ref noticeUntil))
            {
                return; // a short notice (mouse mode) is shown
            }

            bool paused = EmulationPause.IsUserPaused;
            var c = capture?.Capture;
            // the system's volume bar (a game without the shell: VitaSystem.SystemVolume.cs) while it is open
            Core.Kernel.SystemVolumeIndicator volume = emu.Vita.VolumeIndicator;
            if (volume.Visible && !emu.Vita.Power.Suspended)
            {
                string volumeKey = $"{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(r)}|volume|{volume.Volume}|{volume.Muted}|{window.FramebufferSize.Height}";
                if (volumeKey != Volatile.Read(ref shownBadge))
                {
                    Volatile.Write(ref shownBadge, volumeKey);
                    (byte[] bar, int barWidth, int barHeight) = VolumeBar.Render(volume, window.FramebufferSize.Height);
                    r.SetStatusOverlay(bar, barWidth, barHeight);
                }

                return;
            }

            string? text = emu.Vita.Power.Suspended ? Loc.Get("GameStandby")
                : paused ? PauseBadge.Text(window.PauseKeyLabel)
                : c?.IsRecording == true ? $"REC {RecTime(c.RecordingSeconds)}"
                : c?.SavePercent is int pct && pct >= 0 ? Loc.Format("GameSavingRecordingPct", pct) : null;
            string key = $"{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(r)}|{paused}|{text}|{window.FramebufferSize.Height}";
            if (key == Volatile.Read(ref shownBadge))
            {
                return; // unchanged: nothing to redraw
            }

            Volatile.Write(ref shownBadge, key);
            var badge = text != null ? PauseBadge.Render(text, window.FramebufferSize.Height, pauseSign: paused, recDot: !paused && c?.IsRecording == true) : null;
            if (badge is { } b)
            {
                r.SetStatusOverlay(b.Bgra, b.Width, b.Height);
            }
            else
            {
                r.SetStatusOverlay(null, 0, 0);
            }
        }
        void OnPauseChanged(bool paused)
        {
            ShowPauseBadge(renderer);
            ShowTitle();
        }
        EmulationPause.Changed += OnPauseChanged;
        window.PauseToggled += () => { capture.Capture.NoteKey("pause"); EmulationPause.Toggle("pause key"); };
        window.Resized += () =>
        {
            if (EmulationPause.IsUserPaused)
            {
                ShowPauseBadge(renderer);
            }
        };
        // the mouse mode (F4 cycles giroscopio / analogico direito / analogico esquerdo / desligado): a notice in the
        // top-left corner for 3 s and in the title bar
        int mouseNotice = 0;
        void ShowMouseNotice(string text)
        {
            diag.Status?.Invoke(text);
            if (renderer is { } r && PauseBadge.Render(text, window.FramebufferSize.Height, pauseSign: false) is { } b)
            {
                r.SetStatusOverlay(b.Bgra, b.Width, b.Height);
            }

            Volatile.Write(ref shownBadge, null);
            Interlocked.Exchange(ref noticeUntil, Environment.TickCount64 + 2900);
            int n = Interlocked.Increment(ref mouseNotice);
            _ = Task.Delay(3000).ContinueWith(_ =>
            {
                if (Volatile.Read(ref mouseNotice) == n)
                {
                    ShowPauseBadge(renderer);
                }
            });
        }
        window.MouseModeChanged += ShowMouseNotice;
        // F1 / F2 / F3: internal resolution, frame rate mode and MSAA mode while the game runs, with the same notice
        var graphics = new GraphicsHotkeys(emu, rendererOptions, () => renderer,
            () => { var r = NewRenderer(rendererOptions); r.AnomalyDetected += diag.OnAnomaly; r.DeviceLost += OnDeviceLost; ShowPauseBadge(r); return renderer = r; },
            text => { ShowMouseNotice(text); ShowTitle(); });
        window.GraphicsKey += k => { capture.Capture.NoteKey(k); graphics.Press(k); };
        // F8: every host key as GLFW delivered it (key, scancode, modifiers, NumLock), input.tsv kind hostkey
        window.HostKeyNoted += capture.Capture.NoteHostKey;
        // scripted pause / F10 / F1 / F2 / F3 key steps (--input key@...:P) also work in the window
        if (scripted is { HasHostKeySteps: true })
        {
            window.Tick += () => RunScriptedHostKeys(scripted, diag, window, graphics);
        }

        bool licenseMissing = false;
        bool loadFailed = false;
        window.Loaded += () =>
        {
            rendererOptions.Surface = window;
            rendererOptions.KeepDevice = true; // state loads and LoadExec keep the window's Vulkan device
            VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Gpu);
            renderer = new VulkanRenderer(rendererOptions);
            renderer.AnomalyDetected += diag.OnAnomaly;
            renderer.DeviceLost += OnDeviceLost;
            emu.Gpu.Backend = renderer;
            // state loads and LoadExec make a new renderer for this window: on this thread, like the first one
            emu.Gpu.ReplaceOn = window.RunOnWindowThread;
            try
            {
                LoadTitleOrState(emu, appPath, options);
            }
            catch (TitleLicenseMissingException noLicense)
            {
                // the system refuses the launch (appmgr's missing-license error): the process never starts, the
                // window closes and the launcher shows the message for this exit code
                ReportLicenseMissing(noLicense);
                licenseMissing = true;
                window.Close();
                return;
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                // any other load failure (a key that does not open the files, an executable that is no SELF): the
                // process never started; the window closes and the launcher shows the reason for this exit code
                ReportLoadFailure(appPath, failure);
                loadFailed = true;
                window.Close();
                return;
            }

            // the system's start-up picture (the app's sce_sys/pic0.png) until the game's first frame; the system
            // software (run from vs0:) has none
            if (!emu.IsSystemProgram)
            {
                ShowBootSplash(renderer, emu);
            }

            window.TitleId = emu.TitleId; // its saved mouse mode (input.json)
            if (!StartTitleOrState(emu, options))
            {
                loadFailed = true;
                window.Close();
                return;
            }

            // the boot steps are over (the ARM code precompilation ran in Start): the window appears (it waited hidden
            // behind the launcher's loading window) and the loading window goes
            s_launcherLoadingScreenDone |= window.HiddenUntilReady;
            window.ShowWhenReady();
            VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Ready);
            StartShellLaunch(emu, options);
            StartMediaImport(emu, options);
            // --start-paused: the threads stop right after the start (debugging: attach, set up captures, then P)
            if (options.Contains("--start-paused"))
            {
                EmulationPause.Pause("--start-paused");
            }
        };
        // sceAppMgrLoadExec: restart the process with the requested executable (new renderer: all GPU state is stale)
        emu.ExecRequested += () => Task.Run(() =>
        {
            try
            {
                emu.PerformExec(() => { var r = NewRenderer(rendererOptions); r.AnomalyDetected += diag.OnAnomaly; r.DeviceLost += OnDeviceLost; ShowPauseBadge(r); return renderer = r; });
            }
            catch (Exception e)
            {
                Log.Error($"LoadExec failed: {e}");
                fatal.Set();
            }
        });
        window.Resized += () => renderer?.NotifyResized();
        window.Closing += () => emu.Stop();
        // closing the window (X, Alt+F4, the launcher's Stop) while "Gravar tudo" records or saves: the window stays open
        // until the recording is complete, with the game still running, then closes itself
        bool closeAfterSave = false;
        int closeNow = 0;
        window.CloseVeto = () =>
        {
            var c = capture.Capture;
            if (Volatile.Read(ref closeNow) == 1 || (!c.IsRecording && c.Idle.IsSet))
            {
                return false;
            }

            if (!closeAfterSave)
            {
                closeAfterSave = true;
                Log.Info($"[capture] window closing with a recording {(c.IsRecording ? "running" : $"being saved ({c.SaveStep} {c.SavePercent}%)")}: the window closes when it is saved; the analysis (report.txt) is skipped");
                Console.WriteLine("Saving the recording (Gravar tudo) before closing...");
                // only the files themselves are waited for: the optional analysis is skipped
                c.Hurry();
                new Thread(() =>
                {
                    var sw = Stopwatch.StartNew();
                    // a recording still starting keeps the stop for when it has started; then wait for the save, with
                    // its progress in the title bar and the badge
                    while (c.IsRecording && !c.Stop("window closed"))
                    {
                        Thread.Sleep(250);
                    }

                    int last = -1, lastTen = -1;
                    while (!c.Idle.Wait(250))
                    {
                        int pct = c.SavePercent;
                        if (pct == last)
                        {
                            continue;
                        }

                        last = pct;
                        ShowTitle();
                        ShowPauseBadge(renderer);
                        if (pct >= 0 && pct / 10 != lastTen)
                        {
                            lastTen = pct / 10;
                            Console.WriteLine($"Saving the recording: {pct}% ({c.SaveStep})");
                        }
                    }
                    Log.Info(FormattableString.Invariant($"[capture] closing: the recording was saved {sw.Elapsed.TotalSeconds:F1} s after the window was closed"));
                    Console.WriteLine(c.LastZip is { } z ? $"Recording saved: {z}" : "Recording saved (see the log)");
                    Volatile.Write(ref closeNow, 1);
                })
                {
                    IsBackground = true,
                    Name = "capture close"
                }.Start();
            }
            ShowTitle();
            return true;
        };
        // the game ended by itself (sceKernelExitProcess, exit()) with no shell to take the screen back: the window
        // closes as with its X button, so a "Gravar tudo" recording is still saved first, and the launcher comes back
        int processExited = 0;
        emu.ProcessExited += status =>
        {
            Log.Info($"Window: the game exited (0x{status:X}): closing the window");
            Volatile.Write(ref processExited, 1);
        };
        // the system turned off (POWER held, the shell's Power Off): the same end of the session
        emu.Vita.Power.PoweredOff += () =>
        {
            Log.Info("Window: the system turned off: closing the window");
            Volatile.Write(ref processExited, 1);
        };
        // the system rebooted: this session ends and Run boots the system again
        emu.Vita.Power.Rebooted += () =>
        {
            Log.Info("Window: the system rebooted: ending the session to boot again");
            s_rebootRequested = true;
            Volatile.Write(ref processExited, 1);
        };
        // standby: the panel goes dark (SystemPower.PanelLit), with the standby notice until POWER wakes the system
        emu.Vita.Power.StandbyChanged += _ =>
        {
            ShowPauseBadge(renderer);
            ShowTitle();
        };
        // the system's volume bar over the game (no shell): shown and taken away with the status badge
        emu.Vita.VolumeIndicatorChanged += _ => ShowPauseBadge(renderer);
        // the system's power menu over the game (no shell: POWER held 2 s), driven by the controller; taken away only
        // if it is the one shown (an IME or message panel keeps its own)
        int powerMenuShown = 0;
        emu.Vita.Power.Menu.Changed += menu =>
        {
            if (menu.IsOpen)
            {
                (byte[] panel, int panelWidth, int panelHeight) = PowerMenuOverlay.Render(menu, window.FramebufferSize.Height);
                ShowCenter(panel, panelWidth, panelHeight);
                Volatile.Write(ref powerMenuShown, 1);
            }
            else if (Interlocked.Exchange(ref powerMenuShown, 0) == 1)
            {
                ShowCenter(null, 0, 0);
            }
        };
        window.Tick += () =>
        {
            if (Volatile.Read(ref closeNow) == 1 && closeAfterSave)
            {
                closeAfterSave = false;
                window.Close();
            }
            if (Interlocked.CompareExchange(ref processExited, 2, 1) == 1)
            {
                window.RequestClose();
            }
        };
        emu.Fatal += (t, e) => Log.Error($"Fatal error in thread {t.Name}: {e.Message}");
        window.Run();
        Log.Info($"Window: longest stop of the window thread {window.MaxUpdateGapMs:F0} ms");
        capture.Dispose(); // completes a running recording (its GPU dump first)
        GpuDumpControl.StopAtExit();
        titleTimer.Dispose();
        EmulationPause.Changed -= OnPauseChanged;
        emu.Stop();
        EmulationPause.Resume("window closed"); // parked threads see the stop; the summary's timings stay right
        diag.WaitIdle(20000);
        PrintStats(emu);
        // the renderer (its swapchain and window surface) goes before the window: the window is disposed first at the
        // end of this method (declared after the emulator), and a surface must not outlive its window
        emu.Gpu.ReplaceBackend(null);
        if (licenseMissing)
        {
            return TitleLicense.ExitCode;
        }

        return loadFailed ? TitleLaunchFailure.ExitCode : 0;
    }

    /// <summary>The launched title could not be loaded: the reason in plain words, in the log and as the last line on
    /// the error output (the launcher shows it for <see cref="TitleLaunchFailure.ExitCode"/>).</summary>
    static void ReportLoadFailure(string appPath, Exception failure)
    {
        string titleId = Path.GetFileName(Path.TrimEndingDirectorySeparator(appPath));
        string message = TitleLaunchFailure.Message(titleId, failure, Log.FilePath);
        Log.Error($"{message}{Environment.NewLine}{failure}");
        Console.Error.WriteLine(message);
    }

    /// <summary>
    /// An exception that ended <see cref="RunCore"/> (on the thread that starts the title: the window's load, the
    /// renderer's Vulkan device, the emulator's set-up) while the title was still being started (<paramref name="reached"/>
    /// before <see cref="VitaSharp.Core.Boot.BootStep.Ready"/>) is a failed start, as a load failure: its reason in plain
    /// words with the log's place on <paramref name="error"/> (the launcher's loading window shows that line for
    /// <see cref="TitleLaunchFailure.ExitCode"/>) instead of a crash with only a stack in the log. On the Vita the system
    /// shows an error dialog when an application does not start, and goes back to the home screen. Returns false (the
    /// exception goes on as a crash) once the title is running.
    /// </summary>
    internal static bool ReportStartFailure(string appPath, Exception failure, VitaSharp.Core.Boot.BootStep reached, TextWriter error)
    {
        if (reached == VitaSharp.Core.Boot.BootStep.Ready || failure is OutOfMemoryException)
        {
            return false;
        }

        string titleId = Path.GetFileName(Path.TrimEndingDirectorySeparator(appPath));
        string message = TitleLaunchFailure.Message(titleId, failure, Log.FilePath);
        Log.Error($"Start failed at boot step {VitaSharp.Core.Boot.BootProgress.Name(reached)}: {message}{Environment.NewLine}{failure}");
        error.WriteLine(message);
        return true;
    }

    /// <summary>The launched application is encrypted and its license is not installed: the localized message with
    /// the system's error code, in the log and on the console (the launcher shows it for <see cref="TitleLicense.ExitCode"/>).</summary>
    static void ReportLicenseMissing(TitleLicenseMissingException noLicense)
    {
        Log.Error($"{noLicense.UserMessage} ({noLicense.Message})");
        Console.Error.WriteLine(noLicense.UserMessage);
    }

    /// <summary>"01:23": the REC badge's elapsed time.</summary>
    internal static string RecTime(double seconds) => $"{(int)seconds / 60:D2}:{(int)seconds % 60:D2}";

    /// <summary>The emulator keys of an --input script that came due: the pause key toggles the pause, F10 captures,
    /// F11 toggles fullscreen, F8 / Ctrl+F8 start or stop "Gravar tudo" / the GPU dump (window runs), F5 / F6 / F7 are the save state keys, F1 / F2 / F3 (Shift = back)
    /// change the internal resolution / frame rate mode / MSAA mode.</summary>
    internal static void RunScriptedHostKeys(ScriptedInput script, Diagnostics diag, WindowHost? window = null, GraphicsHotkeys? graphics = null)
    {
        if (script.TakeHostKeys() is not { } keys)
        {
            return;
        }

        foreach (var k in keys)
        {
            if (k == ScriptedInput.PauseKey)
            {
                EmulationPause.Toggle("--input");
            }
            else if (k == "F10")
            {
                diag.Capture("--input F10");
            }
            else if (k == "F11")
            {
                window?.ToggleFullscreen();
            }
            else if (k == "Close")
            {
                window?.RequestClose();
            }
            else if (k is "F8" or "Ctrl+F8" or "Shift+F8")
            {
                window?.PressF8(k == "Ctrl+F8", k == "Shift+F8");
            }
            else if (k is "F5" or "F6" or "F7" or "Shift+F5" or "Shift+F7")
            {
                window?.PressStateKey(k);
            }
            else if (GraphicsHotkeys.IsHotkey(k))
            {
                graphics?.Press(k);
            }
        }
    }

    /// <summary>--debug-mode-at=FRAME[,FRAME...]: toggles the detailed log when the guest frame is reached (tests).</summary>
    static void StartDebugModeToggles(string[] options)
    {
        if (Opt(options, "--debug-mode-at") is not { } spec)
        {
            return;
        }

        var frames = new SortedSet<long>(spec.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => long.Parse(s.TrimStart('f'))));
        new Thread(() =>
        {
            while (frames.Count > 0)
            {
                if (VitaSharp.Core.Hle.Modules.Display.FramesPresented >= frames.Min)
                {
                    frames.Remove(frames.Min);
                    if (DebugMode.Enabled)
                    {
                        DebugMode.Disable();
                    }
                    else
                    {
                        DebugMode.Enable();
                    }

                    Log.Info($"[dbg] debug mode {(DebugMode.Enabled ? "on" : "off")} (--debug-mode-at) at guest frame {DebugMode.Frame}");
                }
                Thread.Sleep(5);
            }
        })
        {
            IsBackground = true,
            Name = "debug-mode-at"
        }.Start();
    }

    /// <summary>--diag-at=FRAME[,FRAME...]: the diagnostic capture, triggered when the guest frame is reached (tests).</summary>
    static void StartScheduledCaptures(string[] options, Diagnostics diag)
    {
        if (Opt(options, "--diag-at") is not { } spec)
        {
            return;
        }

        var frames = new SortedSet<long>(spec.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => long.Parse(s.TrimStart('f'))));
        new Thread(() =>
        {
            while (frames.Count > 0)
            {
                if (VitaSharp.Core.Hle.Modules.Display.FramesPresented >= frames.Min)
                {
                    frames.Remove(frames.Min);
                    diag.Capture("--diag-at");
                }
                Thread.Sleep(5);
            }
        })
        {
            IsBackground = true,
            Name = "diag-at"
        }.Start();
    }

    /// <summary>Unhandled exceptions (any thread) and unobserved task failures go to the log, which is flushed. Every
    /// orderly exit logs a last "Process exit" line: a log that ends without it (and without an UNHANDLED line) means
    /// the process was terminated from outside or died in native code (Windows Error Reporting then has an
    /// Application Error event, a kill leaves none).</summary>
    static void InstallCrashLogging()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            Log.Info($"{NativeCrashRecord.OrderlyExit} {VitaSharp.Core.Hle.Modules.Display.FramesPresented}");
            NativeCrashRecord.MarkCleanExit();
            Log.Flush();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error($"UNHANDLED EXCEPTION (terminating: {e.IsTerminating}) on thread '{Thread.CurrentThread.Name}' at guest frame {VitaSharp.Core.Hle.Modules.Display.FramesPresented}: {e.ExceptionObject}");
            Log.Flush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error($"Unobserved task exception: {e.Exception}");
            Log.Flush();
        };
        // native crashes (a driver's access violation, native heap corruption): a FATAL line with the exception code
        NativeCrashLog.Install();
        // Linux, Android, macOS: a SIGSEGV/SIGILL/SIGBUS leaves a record next to the log, logged by the next start
        if (Log.FilePath is { } logFile)
        {
            NativeCrashRecord.Open(Path.GetDirectoryName(logFile)!);
        }

        if (Environment.GetEnvironmentVariable(EnvVars.DebugNativeCrash) is { Length: > 0 } crashKind)
        {
            if (OperatingSystem.IsWindows())
            {
                NativeCrashLog.CrashForTest(crashKind);
            }
            else
            {
                NativeCrashRecord.CrashForTest(crashKind);
            }
        }
    }

    /// <summary>
    /// --launch-app=&lt;title id&gt; or --launch-uri=&lt;uri&gt; (with boot-shell; "run" of a system application adds
    /// --launch-app): once the shell is up, it is asked to start that application or open that URI the way another
    /// application asks it (sceAppMgrLaunchAppByName / sceAppMgrLaunchAppByUri: shell event 6), and the shell itself
    /// answers. The 3.74 shell (0x812782CC) opens the title's LiveArea for every request and keeps the request, starting
    /// the application at once with sceAppMgrLaunchAppByName2ndStage, only when it carries flag 0x20000 (what Music's
    /// "Start [Content Manager]" passes); without it, and for "psgm:play?titleid=", it cancels the request and leaves the
    /// LiveArea open on the gate. --launch-flags= the request's flags (--launch-app: 0x20000, --launch-uri: 0),
    /// --launch-after= at least that many frames first; --launch-repeat=N asks again N times, each time once the
    /// application's processes ended (a title that closes itself to be tapped again).
    /// A system application needs the shell running: its libshellsvc connects to the shell's IPC server at start, and
    /// without one Settings, Store, Camera, Music, Content Manager and the PSN sign-up called through a NULL service
    /// pointer or exited.
    /// </summary>
    static void StartShellLaunch(Emulator emu, string[] options)
    {
        string? app = Opt(options, "--launch-app"), uri = Opt(options, "--launch-uri");
        if (string.IsNullOrEmpty(app) && string.IsNullOrEmpty(uri))
        {
            return;
        }

        int flags = Opt(options, "--launch-flags") is { } lfs ? Convert.ToInt32(lfs, lfs.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16 : 10)
            : string.IsNullOrEmpty(uri) ? LaunchAtOnceFlag : 0;
        long after = long.TryParse(Opt(options, "--launch-after"), out var la) && la > 0 ? la : 0;
        int repeat = string.IsNullOrEmpty(app) || !int.TryParse(Opt(options, "--launch-repeat"), out int lr) || lr < 0 ? 0 : lr;
        var t = new Thread(() =>
        {
            static long Frames() => VitaSharp.Core.Hle.Modules.Display.FramesPresented;
            if (WaitShellReady(emu, after) is not { } shell)
            {
                return;
            }

            if (!string.IsNullOrEmpty(uri))
            {
                shell.Vita.RequestLaunchByUri(shell, uri, flags);
                return;
            }
            // a PSM title too: the process that starts is its runtime, with the title as its launch parameter
            string? dir = VitaSharp.Core.Io.FirmwareLayout.FindStartableTitle(guest => shell.Vfs.Resolve(guest), app!);

            if (dir == null)
            {
                Log.Warn($"--launch-app={app}: not installed");
                return;
            }

            for (int launch = 0; launch <= repeat && emu.Running; launch++)
            {
                if (launch > 0)
                {
                    // the title's processes ended (it closed itself): the request again, as a second tap on its bubble
                    WaitTitleProcesses(emu, app!, present: true);
                    WaitTitleProcesses(emu, app!, present: false);
                    long next = Frames() + ShellLaunchDelayFrames;
                    while (emu.Running && Frames() < next)
                    {
                        Thread.Sleep(50);
                    }

                    Log.Info($"--launch-repeat: {app} ended, asking the shell again ({launch} of {repeat})");
                }

                shell.Vita.RequestLaunchByName(shell, app!, dir, flags, null);
            }
        })
        {
            IsBackground = true,
            Name = "shell launch"
        };
        t.Start();
    }

    /// <summary>--import-music and --import-videos (with boot-shell; the launcher's "Add to Music" and "Add to Videos"): once
    /// the shell is up, the files the Music or Videos app does not list are added by the firmware
    /// (<see cref="VitaSharp.Core.Package.MusicImport"/>, <see cref="VitaSharp.Core.Package.VideoImport"/>).</summary>
    static void StartMediaImport(Emulator emu, string[] options)
    {
        bool music = options.Contains(VitaSharp.Core.Package.MusicImport.Option);
        bool videos = options.Contains(VitaSharp.Core.Package.VideoImport.Option);
        if (!music && !videos)
        {
            return;
        }

        var thread = new Thread(() =>
        {
            if (WaitShellReady(emu, 0) is { } shell)
            {
                if (music)
                {
                    VitaSharp.Core.Package.MusicImport.StartWhenShellReady(() => emu.Running,
                        () => emu.Vita.Processes.Count(p => !p.IsShell && !p.IsKernelProcess),
                        () => VitaSharp.Core.Package.MusicImport.Start(shell));
                }

                if (videos)
                {
                    VitaSharp.Core.Package.VideoImport.Run(shell);
                }
            }
        })
        {
            IsBackground = true,
            Name = "media import"
        };
        thread.Start();
    }

    /// <summary>Waits until the shell takes requests (its home screen is built, and a moment more), at least
    /// <paramref name="after"/> frames in; null when the emulator stops first.</summary>
    static Emulator? WaitShellReady(Emulator emu, long after)
    {
        static long Frames() => VitaSharp.Core.Hle.Modules.Display.FramesPresented;
        while (emu.Running && !emu.Vita.WaitShellUp(50) && Frames() < ShellUpFallbackFrames)
        {
        }

        long ready = Frames() + ShellLaunchDelayFrames;
        while (emu.Running && Frames() < Math.Max(ready, after))
        {
            Thread.Sleep(50);
        }

        return emu.Running ? emu.Vita.Shell : null;
    }

    /// <summary>Waits until a process of title <paramref name="titleId"/> (its application's or the title the kernel
    /// knows it by) runs (<paramref name="present"/>) or until none does, or the emulator stops.</summary>
    static void WaitTitleProcesses(Emulator emu, string titleId, bool present)
    {
        while (emu.Running)
        {
            bool running = emu.Vita.Processes.Any(p => p.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase)
                || p.ProcessTitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase));
            if (running == present)
            {
                return;
            }

            Thread.Sleep(50);
        }
    }

    /// <summary>sceAppMgrLaunchAppByName flag the shell starts the requested application for, instead of only opening
    /// its LiveArea.</summary>
    const int LaunchAtOnceFlag = 0x20000;
    /// <summary>Frames between the shell being up and the request (its first home/lock screen frames settle).</summary>
    const long ShellLaunchDelayFrames = 30;
    /// <summary>A shell that never starts a background service still gets the request after this many frames.</summary>
    const long ShellUpFallbackFrames = 1800;

    /// <summary>The executable to boot: --self, else the one a --load-state state was saved in (a program a LoadExec
    /// started, booted directly: Jak1.self of the Jak and Daxter Collection), else eboot.bin.</summary>
    internal static string BootSelf(string[] options)
    {
        if (Opt(options, "--self") is { } self)
        {
            return self;
        }

        if (Opt(options, "--load-state") is { } ls)
        {
            int at = ls.LastIndexOf('@');
            if (at > 1 && long.TryParse(ls[(at + 1)..].TrimStart('f'), out _))
            {
                ls = ls[..at];
            }

            string exe = VitaSharp.Core.SaveState.SaveStates.BootExecutable(ls);
            if (!exe.Equals("eboot.bin", StringComparison.OrdinalIgnoreCase))
            {
                Log.Info($"--load-state: the state was saved in app0:{exe}: booting it");
            }

            return exe;
        }
        return "eboot.bin";
    }

    /// <summary>A renderer made after a LoadExec or a state load keeps counting the guest's presents (frame_N.png,
    /// --dump-from, --trace-draws and --gpu-dump-at use the run's frame numbers, not ones that restart at 0).</summary>
    static VulkanRenderer NewRenderer(VulkanRendererOptions ro)
    {
        ro.FirstPresent = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
        return new VulkanRenderer(ro);
    }

    /// <summary>The Vita shows an application's sce_sys/pic0.png (an indexed PNG) while its process loads: handed to the
    /// renderer, which shows it until the guest's first present (VulkanRenderer.BootSplash.cs).</summary>
    /// <summary>Loads the title, or with --boot-state=FILE brings up the program of that save state from the state alone
    /// (<see cref="VitaSharp.Core.SaveState.SaveStates.BootFromState"/>: no file of the game, its update or the
    /// plugins is read; the re-run of a capture on a computer without them).</summary>
    static void LoadTitleOrState(Emulator emu, string appPath, string[] options)
    {
        if (Opt(options, "--boot-state") is { } state)
        {
            VitaSharp.Core.SaveState.SaveStates.BootFromState(emu, state);
            return;
        }

        emu.LoadTitle(appPath, BootSelf(options));
    }

    /// <summary>Starts the title, or loads the --boot-state state into the program it brought up (its threads, objects
    /// and HLE state); false when that load failed (logged).</summary>
    static bool StartTitleOrState(Emulator emu, string[] options)
    {
        if (Opt(options, "--boot-state") is not { } state)
        {
            emu.Start();
            return true;
        }

        try
        {
            VitaSharp.Core.SaveState.SaveStates.Load(emu, state);
            return true;
        }
        catch (VitaSharp.Core.SaveState.SnapshotException failure)
        {
            Log.Error($"--boot-state={state}: the state did not load: {failure.Message}");
            return false;
        }
    }

    static void ShowBootSplash(VulkanRenderer r, Emulator emu)
    {
        var path = VitaSharp.Core.Io.Vfs.ResolveCaseInsensitive(emu.AppPath, "sce_sys/pic0.png");
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using var decoded = SkiaSharp.SKBitmap.Decode(path);
            if (decoded == null)
            {
                return;
            }

            using var rgba = decoded.Copy(SkiaSharp.SKColorType.Rgba8888);
            if (rgba == null)
            {
                return;
            }

            r.SetBootSplash(rgba.Bytes, rgba.Width, rgba.Height);
            // the F8 capture says when the picture covers the guest's frames (context.txt "window:", finding boot-picture)
            string app = emu.Title.Length > 0 ? $"{emu.TitleId} '{emu.Title}'" : emu.TitleId;
            VitaSharp.Core.Capture.CaptureContext.BootPicture = new(app, () => r.BootSplashSecondsOverFrames);
        }
        catch (Exception e)
        {
            Log.Warn($"Boot picture {path}: {e.Message}");
        }
    }

    static VulkanRenderer NewHeadlessRenderer(VulkanRendererOptions ro, Diagnostics diag)
    {
        var r = NewRenderer(ro);
        r.AnomalyDetected += diag.OnAnomaly;
        return r;
    }

    /// <summary>
    /// --dump-frames[=dir] (PNG of every --dump-every'th present from --dump-from; the folder's old PNGs are deleted),
    /// --trace-draws=frame and --no-inspect, for a headless run and a window alike. Returns the dump folder, or null.
    /// </summary>
    internal static string? ApplyFrameDumpOptions(string[] options, VulkanRendererOptions ro)
    {
        var dumpOpt = options.FirstOrDefault(o => o.StartsWith("--dump-frames"));
        ro.DumpEvery = int.TryParse(Opt(options, "--dump-every"), out var de) ? de : 60;
        ro.DumpFrom = long.TryParse(Opt(options, "--dump-from"), out var dfr) ? dfr : 0;
        ro.TraceDrawsFrame = long.TryParse(Opt(options, "--trace-draws"), out var tdf) ? tdf : -1;
        if (dumpOpt == null)
        {
            return null;
        }

        var dir = dumpOpt.Contains('=') ? dumpOpt[(dumpOpt.IndexOf('=') + 1)..] : Path.Combine(Program.DataRoot, "frames");
        if (Directory.Exists(dir))
        {
            foreach (var f in Directory.GetFiles(dir, "*.png"))
            {
                File.Delete(f);
            }
        }

        ro.DumpFramesDir = dir;
        ro.InspectTextures = !options.Contains("--no-inspect");
        return dir;
    }

    static int RunHeadless(Emulator emu, string appPath, string[] options, VulkanRendererOptions ro, ManualResetEventSlim fatal)
    {
        var diag = new Diagnostics(emu, () => emu.Gpu.Backend as VulkanRenderer, options);
        string? dumpDir = null;
        List<(long Frame, byte[] Rgba)>? thumbs = null;
        if (options.Any(o => o.StartsWith("--dump-frames")) || options.Contains("--vulkan") || Opt(options, "--trace-draws") != null)
        {
            dumpDir = ApplyFrameDumpOptions(options, ro);
            if (dumpDir != null)
            {
                ro.Thumbnails = thumbs = new();
            }

            emu.Gpu.Backend = NewHeadlessRenderer(ro, diag);
        }
        // turbo: no vblank/audio pacing, guest time jumps one frame per frame (automated tests)
        VitaSharp.Core.Util.GuestClock.Turbo = options.Contains("--turbo");
        if (int.TryParse(Opt(options, "--cores"), out var cores)) // 0 = unlimited (old behaviour), also for the shell's core
        {
            VitaSharp.Core.Kernel.Scheduler.Cores = cores;
            if (cores <= 0)
            {
                VitaSharp.Core.Kernel.Scheduler.SystemCores = 0;
            }
        }
        if (long.TryParse(Opt(options, "--jit-threshold"), out var jitT))
        {
            VitaSharp.Core.Cpu.Jit.HotInstructions = jitT; // executed instructions before a block is compiled
        }

        if (int.TryParse(Opt(options, "--bt-depth"), out var btd))
        {
            VitaSharp.Core.Kernel.GuestThread.BacktraceDepth = btd;
        }

        if (int.TryParse(Opt(options, "--frame-sleep"), out var fsl))
        {
            VitaSharp.Core.Hle.Modules.Display.FrameSleepMs = fsl;
        }

        if (double.TryParse(Opt(options, "--speed"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var speed) && speed > 0)
        {
            VitaSharp.Core.Util.GuestClock.Speed = speed;
        }

        if (Opt(options, "--input") is { } script)
        {
            var si = new ScriptedInput(script);
            emu.Host.Input = si;
            emu.Host.Motion = si;
        }
        // --nav=<file>: screen-driven navigation script (NavScript), shots in --nav-out (default <dump dir>/nav)
        NavScript? nav = Opt(options, "--nav") is { } navFile
            ? new NavScript(navFile, options.Contains("--nav-live"), Opt(options, "--nav-out") ?? Path.Combine(dumpDir ?? Program.DataRoot, "nav"), ro)
            : null;
        if (nav != null)
        {
            emu.Host.Input = nav;
        }

        if (options.Contains("--audio"))
        {
            emu.Host.Audio = OpenAlAudio.TryCreate(Opt(options, "--audio-device")); // real audio device, as in the window mode
        }

        if (Opt(options, "--audio-dump") is { } adump)
        {
            VitaSharp.Core.Util.AudioDump.Enable(adump); // per-port WAVs of what the guest output
        }
        // headless: cameras only on request (an unset side stays grey)
        if (CameraSpec.FromOptions(Opt(options, "--camera"), Opt(options, "--camera-front"), Opt(options, "--camera-back")) is var (hf, hb) && (hf != null || hb != null))
        {
            emu.Host.Camera = FlashCapCamera.CreateForVita(hf ?? "none", hb ?? "none");
        }

        // headless: the microphone only on request (unset: no microphone, silence)
        if (Opt(options, "--microphone") is { } microphone)
        {
            emu.Host.Microphone = CreateMicrophone(microphone);
        }

        emu.Host.Location = CreateLocation(Opt(options, "--location"));

        emu.BacktraceHle = Opt(options, "--bt");
        if (TraceOpt(options, "--trace-hle-only") is { } tho)
        {
            emu.TraceHleOnly = tho.Split('+');
        }

        if (TraceOpt(options, "--trace-hle-threads") is { } tht)
        {
            emu.TraceHleThreads = tht.Split('+');
        }

        if (TraceOpt(options, "--trace-hle-frames") is { } thf)
        {
            var p = thf.Split(':');
            emu.TraceHleFrames = (long.Parse(p[0]), long.Parse(p[1]));
            if (p.Length > 2)
            {
                emu.TraceHleExclude = p[2] == "all" ? [] : p[2].Split('+');
            }
        }
        if (Opt(options, "--probe-frames") is { } pf)
        {
            var q = pf.Split(':');
            ProbeFrom = long.Parse(q[0]);
            ProbeTo = long.Parse(q[1]);
            ProbeAll = true;
        }
        if (Opt(options, "--probe") is { } probes)
        {
            InstallProbes(probes);
        }
#if LOCKSTEP
        Lockstep.Install();
#endif
        if (Opt(options, "--poke") is { } poke)
        {
            InstallPokes(poke);
        }

        if (Opt(options, "--watch") is { } watch)
        {
            InstallWatch(watch);
        }

        if (Opt(options, "--watch-read") is { } watchRead)
        {
            InstallReadWatch(watchRead);
        }

        if (Opt(options, "--dump-mem") is { } dm)
        {
            StartMemoryDumps(dm, Path.Combine(Program.DataRoot, "memdump"));
        }

        if (Opt(options, "--peek") is { } pk)
        {
            StartPeeks(pk);
        }

        using var watchdog = new Watchdog(emu, () => emu.Gpu.Backend as VulkanRenderer);
        StartScheduledCaptures(options, diag);
        StartDebugModeToggles(options);
        GpuDumpControl.StartScheduled(emu, () => emu.Gpu.Backend as VulkanRenderer, options);
        new SaveStateControl(emu, ro, () => NewHeadlessRenderer(ro, diag), null).StartScheduled(options);
        // "Gravar tudo" in a headless run: --capture-at=A:B, --capture-preroll, and the re-run's --capture-playback
        using var capture = new SessionCaptureControl(emu, ro, () => emu.Gpu.Backend as VulkanRenderer, options, s => Log.Info($"[capture] {s}"), null);
        capture.StartScheduled(options);
        var playback = SessionCaptureControl.Playback.Install(emu, ro, () => emu.Gpu.Backend as VulkanRenderer, options);
        if (playback != null && emu.Gpu.Backend == null)
        {
            emu.Gpu.Backend = NewHeadlessRenderer(ro, diag); // the re-run records its frames
        }

        var wall = Stopwatch.StartNew();
        try
        {
            LoadTitleOrState(emu, appPath, options);
        }
        catch (TitleLicenseMissingException noLicense)
        {
            ReportLicenseMissing(noLicense);
            return TitleLicense.ExitCode;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            ReportLoadFailure(appPath, failure);
            return TitleLaunchFailure.ExitCode;
        }

        if (!StartTitleOrState(emu, options))
        {
            return TitleLaunchFailure.ExitCode;
        }

        VitaSharp.Core.Boot.BootProgress.Report(VitaSharp.Core.Boot.BootStep.Ready);
        StartShellLaunch(emu, options);
        StartMediaImport(emu, options);
        if (options.Contains("--start-paused"))
        {
            EmulationPause.Pause("--start-paused");
        }

        var hostKeyScript = emu.Host.Input is ScriptedInput { HasHostKeySteps: true } ps ? ps : null;
        var graphics = new GraphicsHotkeys(emu, ro, () => emu.Gpu.Backend as VulkanRenderer, () => NewHeadlessRenderer(ro, diag), text => Log.Info($"[notice] {text}"));
        int seconds = int.TryParse(Opt(options, "--seconds"), out var sec) ? sec : 30;
        long frameLimit = long.TryParse(Opt(options, "--frames"), out var fl) ? fl : -1;
        // --frames=N stops the guest on the frame that reaches the limit (an internal pause, on the presenting thread),
        // so the run ends with exactly N frames however fast the guest presents or however late the loop below looks
        Action? presentedBefore = VitaSharp.Core.Hle.Modules.Display.Presented;
        if (frameLimit > 0)
        {
            VitaSharp.Core.Hle.Modules.Display.Presented = () =>
            {
                presentedBefore?.Invoke();
                if (VitaSharp.Core.Hle.Modules.Display.FramesPresented >= frameLimit && !EmulationPause.IsPaused)
                {
                    EmulationPause.Pause("--frames limit", @internal: true);
                }
            };
        }

        bool profileHle = options.Contains("--profile-hle");
        Sampler? sampler = options.Contains("--profile") || profileHle || Opt(options, "--profile-from") != null ? new Sampler(emu, long.TryParse(Opt(options, "--profile-from"), out var pfrom) ? pfrom : 0, profileHle) : null;
        if (Opt(options, "--seconds") == null && frameLimit > 0)
        {
            seconds = 1800; // frames decide; seconds is a safety timeout
        }

        if (Opt(options, "--seconds") == null && nav != null)
        {
            seconds = 3600; // the script decides (quit)
        }

        long fpsFrames = 0;
        double fpsAt = 0;
        var allocMarks = new List<AllocMark>();
        // the game ended by itself (sceKernelExitProcess, exit()) with no shell to take the screen back: the run is over
        var processExited = new ManualResetEventSlim(); // not disposed: a late exit may still set it
        emu.ProcessExited += status =>
        {
            Log.Info($"Headless: the game exited (0x{status:X}): the run ends");
            processExited.Set();
        };
        emu.Vita.Power.PoweredOff += () =>
        {
            Log.Info("Headless: the system turned off: the run ends");
            processExited.Set();
        };
        emu.Vita.Power.Rebooted += () =>
        {
            Log.Info("Headless: the system rebooted: the run boots it again");
            s_rebootRequested = true;
            processExited.Set();
        };
        while (!fatal.Wait(50) && !processExited.IsSet && nav?.Quit != true && playback?.Done != true && (frameLimit <= 0 || VitaSharp.Core.Hle.Modules.Display.FramesPresented < frameLimit) && wall.Elapsed.TotalSeconds < seconds)
        {
            // scripted pause / F10 key steps (key@f300:P, key@f300+5:P): the guest polls no input while paused, so here
            if (hostKeyScript != null)
            {
                RunScriptedHostKeys(hostKeyScript, diag, graphics: graphics);
            }

            double now = wall.Elapsed.TotalSeconds;
            if (now - fpsAt >= 5) // periodic frame rate, so boot and gameplay can be told apart
            {
                long f = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
                Log.Info($"FPS frame {f}: {(f - fpsFrames) / (now - fpsAt):F1} frames/s");
                LogAllocWindow(allocMarks, f);
                if (SessionReport.ThreadMarkFrame < 0 && f >= SessionReport.ThreadMarkFrom)
                {
                    SessionReport.MarkThreadCpu(f);
                    SessionReport.MarkAllocations(emu, f);
                }

                fpsFrames = f;
                fpsAt = now;
            }
            if (emu.ExecRequest != null)
            {
                try
                {
                    emu.PerformExec(emu.Gpu.Backend != null ? () => NewHeadlessRenderer(ro, diag) : null);
                }
                catch (Exception e)
                {
                    Log.Error($"LoadExec failed: {e}");
                    break;
                }
            }
        }
        VitaSharp.Core.Hle.Modules.Display.Presented = presentedBefore;
        capture.Capture.StopAndWait(); // a recording still running at the end (its GPU dump needs the worker)
        GpuDumpControl.StopAtExit();
        diag.WaitIdle();
        sampler?.Report();
        PrintStats(emu);
        long frames = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
        LogSteadyAllocations(allocMarks, frames);
        emu.Stop();
        EmulationPause.Resume("run finished");
        Log.Info($"Run finished: {frames} frames in {wall.Elapsed.TotalSeconds:F1} s ({frames / Math.Max(wall.Elapsed.TotalSeconds, 0.001):F1} frames/s)");
        if (_flicker is { } flick)
        {
            ReportFlicker(flick, _flickerThreshold, Opt(options, "--findings-out") ?? dumpDir);
        }

        if (dumpDir != null && thumbs != null)
        {
            WriteContactSheet(dumpDir, thumbs);
        }

        return 0;
    }

    /// <summary>--flicker-check: the picture of renderer present <paramref name="present"/> as the findings see it (no
    /// guest flip number: the presentation-order rules need the recording's, so they stay out).</summary>
    static PresentInfo FlickerFrame(long present) => new()
    {
        Present = present,
        Flip = -1,
        PresentNs = System.Diagnostics.Stopwatch.GetTimestamp() * (1_000_000_000L / System.Diagnostics.Stopwatch.Frequency),
    };

    /// <summary>--flicker-check at the end of the run: one FLICKER line per picture finding, the summary (the flashes
    /// and the presents they are in) and, with <paramref name="outDir"/>, findings.txt.</summary>
    internal static string ReportFlicker(FrameFindings findings, double threshold, string? outDir)
    {
        List<CaptureAnalyzer.Finding> all = findings.Findings(threshold);
        var flashes = new List<long>();
        int problems = 0;
        foreach (CaptureAnalyzer.Finding finding in all)
        {
            if (finding.Info)
            {
                continue;
            }

            problems++;
            Log.Warn($"FLICKER [{finding.Kind}] present {finding.Present}: {finding.Detail}");
            if (finding.Kind == "flash")
            {
                flashes.Add(finding.Present);
            }
        }

        string summary = FormattableString.Invariant($"FLICKER {findings.Count} frames: {flashes.Count} flash(es), {problems} picture finding(s) (threshold {threshold}, grid 4x4)")
            + (flashes.Count > 0 ? ": presents " + string.Join(" ", flashes.Take(40)) : "");
        Log.Info(summary);
        if (outDir != null)
        {
            Directory.CreateDirectory(outDir);
            (long first, long last) = findings.Presents;
            var items = new List<CaptureVerify.Item>();
            foreach (CaptureAnalyzer.Finding finding in all)
            {
                if (!finding.Info)
                {
                    items.Add(CaptureVerify.ToItem(finding));
                }
            }

            string path = Path.Combine(outDir, CaptureVerify.FindingsFileName);
            CaptureVerify.WriteFindings(path, first, last, items);
            Log.Info($"FLICKER findings: {path}");
        }

        return summary;
    }

    readonly record struct AllocMark(long Frame, long Bytes, int Gen0, int Gen1, int Gen2);

    static AllocMark TakeAllocMark(long frame) =>
        new(frame, GC.GetTotalAllocatedBytes(), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));

    /// <summary>ALLOC line: managed allocations since the previous periodic mark (allocation rate per stretch of the run).</summary>
    static void LogAllocWindow(List<AllocMark> marks, long frame)
    {
        var m = TakeAllocMark(frame);
        if (marks.Count > 0 && marks[^1] is var p && m.Frame > p.Frame)
        {
            Log.Info($"ALLOC frames {p.Frame}-{m.Frame}: {(m.Bytes - p.Bytes) / 1024.0 / (m.Frame - p.Frame):F1} KB/frame, GC +{m.Gen0 - p.Gen0}/+{m.Gen1 - p.Gen1}/+{m.Gen2 - p.Gen2}, working set {Environment.WorkingSet / 1048576.0:F0} MB");
        }

        marks.Add(m);
    }

    /// <summary>PERF line for the second half of the run (boot excluded): the steady-state allocation rate.</summary>
    static void LogSteadyAllocations(List<AllocMark> marks, long frames)
    {
        int i = marks.FindIndex(m => m.Frame >= frames / 2);
        if (i < 0)
        {
            return;
        }

        var p = marks[i];
        var m = TakeAllocMark(frames);
        if (m.Frame <= p.Frame)
        {
            return;
        }

        Log.Info($"PERF steady allocated (frames {p.Frame}-{m.Frame}): {(m.Bytes - p.Bytes) / 1024.0 / (m.Frame - p.Frame):F1} KB/frame, GC gen0 +{m.Gen0 - p.Gen0} gen1 +{m.Gen1 - p.Gen1} gen2 +{m.Gen2 - p.Gen2}");
    }

    /// <summary>Dumped frames as contact sheets (5 per row, 240x136 each, 30 per sheet: sheet.png, sheet_2.png, ...)
    /// with the frame number burnt in.</summary>
    internal static void WriteContactSheet(string dir, List<(long Frame, byte[] Rgba)> thumbs)
    {
        Directory.CreateDirectory(dir); // no PNG written (--dump-from past the run's last frame): the folder may not exist
        foreach (var old in Directory.GetFiles(dir, "sheet*.png"))
        {
            File.Delete(old);
        }

        var all = thumbs.OrderBy(t => t.Frame).ToList();
        for (int i = 0; i < all.Count; i += 30)
        {
            WriteSheet(Path.Combine(dir, i == 0 ? "sheet.png" : $"sheet_{i / 30 + 1}.png"), all.GetRange(i, Math.Min(30, all.Count - i)));
        }

        WriteFrameMetrics(dir, all);
    }

    /// <summary>
    /// Automatic checks on every dumped frame, so problems are found without reading the images: mean luminance,
    /// fraction of saturated white / black pixels (blown-out or black output), and runs of identical frames (a
    /// hang or a stuck screen). Written to metrics.csv; the findings go to the log as METRICS lines (also returned).
    /// </summary>
    internal static string[] WriteFrameMetrics(string dir, List<(long Frame, byte[] Rgba)> all)
    {
        var sb = new System.Text.StringBuilder("frame,mean,white,black,hash\n");
        var over = new List<long>();
        var black = new List<long>();
        var flicker = new List<long>();
        var magenta = new List<long>();
        long frozenStart = -1, frozenLen = 0, longestFrozen = 0, longestFrozenStart = -1;
        ulong prevHash = 0;
        float prevMean = -1;
        bool prevBlack = false;
        foreach (var (frame, px) in all)
        {
            long sum = 0;
            int white = 0, dark = 0, pink = 0, n = px.Length / 4;
            ulong hash = 14695981039346656037;
            for (int i = 0; i < px.Length; i += 4)
            {
                int r = px[i], g = px[i + 1], b = px[i + 2];
                int lum = (r * 54 + g * 183 + b * 19) >> 8;
                sum += lum;
                if (r > 235 && g > 235 && b > 235)
                {
                    white++;
                }

                if (r < 10 && g < 10 && b < 10)
                {
                    dark++;
                }

                if (r > 200 && b > 200 && g < 80)
                {
                    pink++; // magenta: the classic missing/garbage texture colour
                }

                hash = (hash ^ (ulong)((r >> 2) | (g >> 2) << 8 | (b >> 2) << 16)) * 1099511628211;
            }
            float mean = sum / (255f * n), fw = white / (float)n, fb = dark / (float)n;
            sb.Append(FormattableString.Invariant($"{frame},{mean:F3},{fw:F3},{fb:F3},{hash:X16}\n")); // a CSV: never the decimal comma of pt-BR
            if (fw > 0.35f || mean > 0.85f)
            {
                over.Add(frame);
            }

            if (fb > 0.97f)
            {
                black.Add(frame);
            }

            if (pink / (float)n > 0.05f)
            {
                magenta.Add(frame);
            }
            // exposure/brightness flicker: a big swing between consecutive dumps that is not a fade through black
            bool isBlack = fb > 0.97f;
            if (prevMean >= 0 && !isBlack && !prevBlack && MathF.Abs(mean - prevMean) > 0.35f)
            {
                flicker.Add(frame);
            }

            prevMean = mean;
            prevBlack = isBlack;
            if (hash == prevHash)
            {
                if (frozenLen == 0)
                {
                    frozenStart = frame;
                }

                frozenLen++;
                if (frozenLen > longestFrozen)
                {
                    longestFrozen = frozenLen;
                    longestFrozenStart = frozenStart;
                }
            }
            else
            {
                frozenLen = 0;
            }

            prevHash = hash;
        }
        File.WriteAllText(Path.Combine(dir, "metrics.csv"), sb.ToString());
        static string Range(List<long> l) => l.Count == 0 ? "none" : $"{l.Count} frames ({l[0]}..{l[^1]})";
        string[] findings =
        [
            $"METRICS blown-out (>35% saturated white or mean >0.85): {Range(over)}",
            $"METRICS black (>97% black): {Range(black)}",
            $"METRICS flicker (brightness swing >0.35 between dumps): {Range(flicker)}",
            $"METRICS magenta (>5% magenta pixels, missing textures): {Range(magenta)}",
            $"METRICS frozen: {(longestFrozen >= 2 ? $"longest run of identical dumps {longestFrozen + 1} from frame {longestFrozenStart}" : "none")}",
        ];
        foreach (string finding in findings)
        {
            Log.Info(finding);
        }

        return findings;
    }

    static void WriteSheet(string path, List<(long Frame, byte[] Rgba)> list)
    {
        const int tw = 240, th = 136, cols = 5;
        int rows = (list.Count + cols - 1) / cols, w = cols * tw, h = rows * th;
        var sheet = new byte[w * h * 4];
        for (int i = 0; i < list.Count; i++)
        {
            int ox = (i % cols) * tw, oy = (i / cols) * th;
            for (int y = 0; y < th; y++)
            {
                Buffer.BlockCopy(list[i].Rgba, y * tw * 4, sheet, ((oy + y) * w + ox) * 4, tw * 4);
            }

            DrawNumber(sheet, w, ox + 3, oy + 3, list[i].Frame);
        }
        Png.Write(path, sheet, w, h);
        Log.Info($"Contact sheet: {path} (frames {list[0].Frame}-{list[^1].Frame})");
    }

    /// <summary>Tiny 3x5 digit font, scaled 2x, yellow on black.</summary>
    static void DrawNumber(byte[] img, int stride, int x, int y, long value)
    {
        string[] font = ["111101101101111", "010110010010111", "111001111100111", "111001111001111", "101101111001001",
                         "111100111001111", "111100111101111", "111001001001001", "111101111101111", "111101111001111"];
        string s = value.ToString();
        for (int py = -1; py < 11; py++)
        {
            for (int px = -1; px < s.Length * 8; px++)
            {
                Set(x + px, y + py, 0, 0, 0);
            }
        }

        for (int c = 0; c < s.Length; c++)
        {
            for (int r = 0; r < 5; r++)
            {
                for (int k = 0; k < 3; k++)
                {
                    if (font[s[c] - '0'][r * 3 + k] == '1')
                    {
                        for (int dy = 0; dy < 2; dy++)
                        {
                            for (int dx = 0; dx < 2; dx++)
                            {
                                Set(x + c * 8 + k * 2 + dx, y + r * 2 + dy, 255, 230, 0);
                            }
                        }
                    }
                }
            }
        }

        void Set(int px, int py, byte r, byte g, byte b)
        {
            int o = (py * stride + px) * 4;
            if (px < 0 || py < 0 || px >= stride || o + 3 >= img.Length)
            {
                return;
            }

            img[o] = r;
            img[o + 1] = g;
            img[o + 2] = b;
            img[o + 3] = 255;
        }
    }

    /// <summary>Maximum number of watch hits logged (env VITASHARP_WATCH_MAX, default 4000).</summary>
    static readonly int WatchMax = int.TryParse(Environment.GetEnvironmentVariable(EnvVars.WatchMax), out var wm) ? wm : 4000;

    /// <summary>--watch=ADDR:LEN[:FROM:TO] logs every CPU store into the range (optionally only in a frame window).</summary>
    static unsafe void InstallWatch(string spec)
    {
        var p = spec.Split(':');
        uint len = Convert.ToUInt32(p[1], 16);
        long from = p.Length > 3 ? long.Parse(p[2]) : 0, to = p.Length > 3 ? long.Parse(p[3]) : long.MaxValue;
        int hits = 0;
        ResolveWatchAddress(p[0], from, addr => VitaSharp.Core.Cpu.WriteWatch.Set(addr, len));
        VitaSharp.Core.Cpu.WriteWatch.OnHit = (a, size, v) =>
        {
            long f = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
            if (f < from || f >= to || Interlocked.Increment(ref hits) > WatchMax)
            {
                return;
            }

            var t = VitaSharp.Core.Kernel.GuestThread.Current;
            if (t == null)
            {
                // a write by the emulator itself on a host thread (the GPU worker signalling a notification)
                Log.Info($"WATCH f{f} [host:{Thread.CurrentThread.Name}] {a:X8} <- {v:X} size {size} t={VitaSharp.Core.Util.GuestClock.Microseconds}");
                return;
            }

            var s = t.Core.State;
            float fv = size == 4 ? BitConverter.UInt32BitsToSingle((uint)v) : float.NaN;
            Log.Info($"WATCH f{f} [{t.Name}] {a:X8} <- {v:X} ({fv}) size {size} t={VitaSharp.Core.Util.GuestClock.Microseconds} blockEnd={s->R[15]:X8} lr={s->R[14]:X8} {t.Backtrace(s)}");
        };
    }

    /// <summary>"ADDR" or "@BASE,OFF1,...,OFFn": a pointer chain (deref BASE, add OFF1, deref, ..., add OFFn) resolved once
    /// the frame window starts, so watches can follow heap objects reached from a global.</summary>
    static void ResolveWatchAddress(string spec, long fromFrame, Action<uint> apply)
    {
        if (!spec.StartsWith('@'))
        {
            apply(Convert.ToUInt32(spec, 16));
            return;
        }
        var parts = spec[1..].Split(',').Select(s => Convert.ToUInt32(s, 16)).ToArray();
        new Thread(() =>
        {
            while (VitaSharp.Core.Hle.Modules.Display.FramesPresented < Math.Max(fromFrame - 5, 1))
            {
                Thread.Sleep(5);
            }

            uint a;
            while (true)
            {
                // retry until every pointer in the chain exists (objects created later, e.g. at level load)
                a = parts[0];
                bool ok = true;
                for (int i = 1; i < parts.Length && ok; i++)
                {
                    uint ptr = VitaSharp.Core.Memory.GuestMemory.R32(a);
                    ok = ptr != 0;
                    a = ptr + parts[i];
                }
                if (ok)
                {
                    break;
                }

                Thread.Sleep(5);
            }
            Log.Info($"Watch {spec} resolved to 0x{a:X8}");
            apply(a);
        })
        {
            IsBackground = true
        }.Start();
    }

    /// <summary>--poke=ADDR:HEXVALUE@fN,...: writes a 32-bit value into guest memory when frame N is presented (experiments).</summary>
    internal static void InstallPokes(string spec)
    {
        var pokes = spec.Split(',').Select(p => { var a = p.Split(':', '@'); return (Addr: Convert.ToUInt32(a[0], 16), Value: Convert.ToUInt32(a[1], 16), Frame: long.Parse(a[2].TrimStart('f'))); }).OrderBy(p => p.Frame).ToList();
        new Thread(() =>
        {
            foreach (var p in pokes)
            {
                while (VitaSharp.Core.Hle.Modules.Display.FramesPresented < p.Frame)
                {
                    Thread.Sleep(2);
                }

                VitaSharp.Core.Memory.GuestMemory.W32(p.Addr, p.Value);
                Log.Info($"POKE f{p.Frame} {p.Addr:X8} <- {p.Value:X8}");
            }
        })
        {
            IsBackground = true
        }.Start();
    }

    /// <summary>--watch-read=ADDR:LEN[:FROM:TO] logs every 32/64-bit CPU load from the range.</summary>
    static unsafe void InstallReadWatch(string spec)
    {
        var p = spec.Split(':');
        uint addr = Convert.ToUInt32(p[0], 16), len = Convert.ToUInt32(p[1], 16);
        long from = p.Length > 3 ? long.Parse(p[2]) : 0, to = p.Length > 3 ? long.Parse(p[3]) : long.MaxValue;
        int hits = 0;
        VitaSharp.Core.Cpu.WriteWatch.OnRead = (a, size) =>
        {
            long f = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
            if (f < from || f >= to || Interlocked.Increment(ref hits) > WatchMax)
            {
                return;
            }

            var t = VitaSharp.Core.Kernel.GuestThread.Current;
            if (t == null)
            {
                return;
            }

            var s = t.Core.State;
            Log.Info($"RWATCH f{f} [{t.Name}] {a:X8} = {VitaSharp.Core.Memory.GuestMemory.R32(a):X8} size {size} blockEnd={s->R[15]:X8} lr={s->R[14]:X8} {t.Backtrace(s)}");
        };
        VitaSharp.Core.Cpu.WriteWatch.SetRead(addr, len);
    }

    /// <summary>--dump-mem=F1,F2,... writes every allocated guest block to memdump/mem_F.bin when frame F is presented
    /// (records of [u32 address][u32 size][bytes]); compare two dumps with the memdiff command.</summary>
    /// <summary>--peek=ADDR:LEN@F[,ADDR:LEN@F...] logs a hex dump of guest memory when frame F is presented.</summary>
    internal static void StartPeeks(string spec)
    {
        var items = spec.Split(',').Select(s => { var a = s.Split(':', '@'); return (Addr: Convert.ToUInt32(a[0], 16), Len: Convert.ToInt32(a[1], 16), Frame: long.Parse(a[2])); }).ToList();
        new Thread(() =>
        {
            while (items.Count > 0)
            {
                long f = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
                foreach (var it in items.Where(i => f >= i.Frame).ToList())
                {
                    var sb = new System.Text.StringBuilder($"PEEK f{f} 0x{it.Addr:X8}:");
                    for (int o = 0; o < it.Len; o += 4)
                    {
                        sb.Append(o % 32 == 0 ? $"\n  +{o:X3}: " : " ").Append(VitaSharp.Core.Memory.GuestMemory.R32(it.Addr + (uint)o).ToString("X8"));
                    }

                    Log.Info(sb.ToString());
                    items.Remove(it);
                }
                Thread.Sleep(5);
            }
        })
        {
            IsBackground = true,
            Name = "peek"
        }.Start();
    }

    internal static void StartMemoryDumps(string spec, string dir)
    {
        var frames = new SortedSet<long>(spec.Split(',').Select(long.Parse));
        Directory.CreateDirectory(dir);
        new Thread(() =>
        {
            while (frames.Count > 0)
            {
                long f = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
                if (f >= frames.Min)
                {
                    frames.Remove(frames.Min);
                    var path = Path.Combine(dir, $"mem_{f}.bin");
                    using var w = new BinaryWriter(File.Create(path));
                    foreach (var b in VitaSharp.Core.Memory.GuestMemory.Instance!.Blocks().Where(b => b.Region == VitaSharp.Core.Memory.MemoryRegion.User))
                    {
                        w.Write(b.Address);
                        w.Write(b.Size);
                        w.Write(VitaSharp.Core.Memory.GuestMemory.ReadSpan(b.Address, (int)b.Size));
                    }
                    Log.Info($"Memory dump {path}");
                }
                Thread.Sleep(2);
            }
        })
        {
            IsBackground = true,
            Name = "memdump"
        }.Start();
    }

    /// <summary>--probe=ADDR[?rC][:WORDS@rN],... logs (only when rC != 0) registers (and optionally memory at a register) when a block starts at ADDR.</summary>
    static long ProbeFrom, ProbeTo = long.MaxValue;
    static bool ProbeAll;

    static unsafe void InstallProbes(string spec)
    {
        var probes = new Dictionary<uint, (int Reg, int Words, int When)>();
        foreach (var p in spec.Split(','))
        {
            var parts = p.Split(':');
            int reg = -1, words = 0, when = -1;
            if (parts[0].Split('?') is [var a, var c])
            {
                parts[0] = a;
                when = int.Parse(c.TrimStart('r'));
            }
            if (parts.Length > 1 && parts[1].Split('@') is [var w, var r])
            {
                words = int.Parse(w);
                reg = int.Parse(r.TrimStart('r'));
            }
            probes[Convert.ToUInt32(parts[0], 16) & ~1u] = (reg, words, when);
        }
        var hits = new Dictionary<uint, int>();
        VitaSharp.Core.Cpu.CpuCore.Probes = probes.Keys.ToHashSet();
        VitaSharp.Core.Cpu.CpuCore.ProbeHit = (core, s) =>
        {
            uint pc = s->R[15];
            if (probes[pc].When is >= 0 and var wr && s->R[wr] == 0)
            {
                return;
            }

            long frame = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
            if (frame < ProbeFrom || frame >= ProbeTo)
            {
                return;
            }

            lock (hits)
            {
                hits[pc] = hits.GetValueOrDefault(pc) + 1;
                int n = hits[pc];
                if (!ProbeAll && n > 8 && n % 300 != 0)
                {
                    return;
                }
            }
            var sb = new System.Text.StringBuilder($"PROBE f{VitaSharp.Core.Hle.Modules.Display.FramesPresented} {pc:X8} #{hits[pc]} cyc={core.BlockCycles} ins={core.InstructionsExecuted} t={VitaSharp.Core.Util.GuestClock.Microseconds}:");
            for (int i = 0; i < 15; i++)
            {
                sb.Append($" r{i}={s->R[i]:X}");
            }

            var (reg, words, _) = probes[pc];
            if (reg >= 0)
            {
                sb.Append($"\n   [r{reg}]:");
                for (int i = 0; i < words; i++)
                {
                    sb.Append($" {VitaSharp.Core.Memory.GuestMemory.R32(s->R[reg] + (uint)i * 4):X8}");
                }
            }
            Log.Info(sb.ToString());
        };
    }

    static void PrintStats(Emulator emu)
    {
        foreach (var l in SessionReport.Lines(emu))
        {
            Log.Info(l);
        }
    }
}

