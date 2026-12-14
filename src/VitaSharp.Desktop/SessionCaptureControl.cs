using System.Globalization;
using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Desktop;

/// <summary>
/// "Gravar tudo" on the desktop (docs/notes/session-capture.md): F8 starts and stops a session capture into
/// &lt;data&gt;/captures/&lt;TITLEID&gt;_&lt;date&gt;_tudo/ (+ .zip). The pre-roll is armed by --capture-preroll[=SECONDS]
/// (launcher Configuracoes > Avancado > "Pre-gravacao") or VITASHARP_CAPTURE_PREROLL; the detailed log is on while the
/// capture records or keeps its pre-roll (<see cref="DebugMode.CaptureStarted"/>). --capture-at=A:B records guest
/// frames A..B (tests). The re-run side: <c>rerun DIR</c> and --capture-playback.
/// </summary>
sealed class SessionCaptureControl : IDisposable
{
    public const double DefaultPreRoll = 10;
    public static string Root => Path.Combine(Program.DataRoot, "captures");

    readonly double? _explicitPreRoll;
    public SessionCapture Capture { get; }

    public SessionCaptureControl(Emulator emu, VulkanRendererOptions ro, Func<VulkanRenderer?> renderer, string[] options, Action<string>? status,
        Func<string>? hostInfo, SessionCaptureOptions? overrides = null)
    {
        var o = overrides ?? new SessionCaptureOptions { Root = Root, SetPresentTap = null! };
        o.SetPresentTap = tap => ro.PresentTap = tap;
        o.Platform = "desktop";
        o.DumpHeader = () => GpuDumpControl.BuildHeader(emu, renderer(), options, hostInfo?.Invoke());
        o.Threads = () => Watchdog.DescribeState(emu, renderer(), 16);
        o.LogFile = () => Log.FilePath;
        // shaders.tsv: the GLSL of each program checked by a compiler of its own, made at the first capture
        o.CompileShader = (glsl, vertex) => SpirvCheck().CompileError(glsl, vertex);
        o.Status = status;
        o.RunOptions = options;
        o.Info = () =>
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"build: {Diagnostics.BuildVersion()}");
            sb.AppendLine($"runtime: .NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription} {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} logical CPUs");
            sb.AppendLine($"cpu: {Core.Cpu.Jit.Describe()}, {Core.Cpu.CpuCore.InstructionsPerSecond / 1_000_000} MHz pacing (0 = unpaced)");
            sb.AppendLine($"debug-mode: {(DebugMode.Enabled ? "on" : "off")}");
            sb.AppendLine($"phone-profile: {PhoneProfile.Describe(Environment.GetEnvironmentVariable)}");
            if (hostInfo?.Invoke() is { Length: > 0 } h)
            {
                sb.AppendLine($"host: {h}");
            }

            if (renderer() is { } r)
            {
                foreach (var line in r.DescribeForDiagnostics().Split('\n'))
                {
                    sb.AppendLine($"renderer: {line.TrimEnd('\r')}");
                }
            }

            return sb.ToString();
        };
        // the longest recording (default 60 s; 0 = no limit): --capture-max=SECONDS or VITASHARP_CAPTURE_MAX_SECONDS
        if ((Runner.Opt(options, "--capture-max") ?? Environment.GetEnvironmentVariable(EnvVars.CaptureMaxSeconds)) is { } max
            && double.TryParse(max, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxS))
        {
            o.MaxSeconds = Math.Max(0, maxS);
        }

        Capture = new SessionCapture(emu, o);
        // the file contents kept of what the game reads (default 0: hashes only): --capture-files-mb=MB, over VITASHARP_CAPTURE_FILES_MB
        // (which the core reads when the capture is made)
        if (Runner.Opt(options, "--capture-files-mb") is { } filesMb && long.TryParse(filesMb, NumberStyles.Integer, CultureInfo.InvariantCulture, out long megabytes))
        {
            o.MaxFileBytes = Math.Max(0, megabytes) << 20;
        }

        // the bytes of the title's save data too (by default only their hashes): --capture-savedata, VITASHARP_CAPTURE_SAVEDATA=1
        if (options.Contains("--capture-savedata"))
        {
            o.KeepSaveData = true;
        }

        // what the microphone captured too (by default only its format and pace): --capture-mic-audio, VITASHARP_CAPTURE_MIC_AUDIO=1
        if (options.Contains("--capture-mic-audio"))
        {
            o.KeepMicrophoneAudio = true;
        }

        // the location source keeps answering while armed or recording (by default it is withheld: the position is
        // where the player is): --capture-location, VITASHARP_CAPTURE_LOCATION=1
        if (options.Contains("--capture-location"))
        {
            o.KeepLocation = true;
        }

        // a re-run's own recording has no pre-roll
        _explicitPreRoll = overrides != null ? 0 : ExplicitPreRoll(options, Environment.GetEnvironmentVariable(EnvVars.CapturePreRoll));
        UpdatePreRoll();
#if VITASHARP_DEVELOPER
        // developer builds, VITASHARP_AUTO_CAPTURE: captures that start by themselves (not in a re-run's own recording)
        if (overrides == null)
        {
            Core.Util.Developer.AutoCapture.Attach(Capture);
        }
#endif
    }

    /// <summary>The pre-roll set explicitly: --capture-preroll (the default 10 s), --capture-preroll=SECONDS, or else
    /// <paramref name="env"/> (VITASHARP_CAPTURE_PREROLL); a negative value is 0, null when none is given.</summary>
    internal static double? ExplicitPreRoll(string[] options, string? env)
    {
        string? spec = options.FirstOrDefault(x => x == "--capture-preroll" || x.StartsWith("--capture-preroll="))
            is { } opt ? (opt.Contains('=') ? opt[(opt.IndexOf('=') + 1)..] : DefaultPreRoll.ToString(CultureInfo.InvariantCulture))
            : env;
        if (spec != null && double.TryParse(spec, NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
        {
            return Math.Max(0, s);
        }

        return null;
    }

    /// <summary>The pre-roll in effect: the one set (the launcher's "Pre-gravacao", --capture-preroll,
    /// VITASHARP_CAPTURE_PREROLL), none otherwise. The detailed log no longer arms it: it is itself switched on by the
    /// capture.</summary>
    internal static double PreRollFor(double? explicitPreRoll) => explicitPreRoll ?? 0;

    /// <summary>Arms the pre-roll that was set (none when it was not).</summary>
    public void UpdatePreRoll() => Capture.SetPreRoll(PreRollFor(_explicitPreRoll));

    /// <summary>The longest a guest waits at the scheduled start frame for the recording to begin (a safety bound: the
    /// start normally takes milliseconds; it never decides what is recorded).</summary>
    const int ScheduledStartWaitMs = 60_000;

    Action? _presentedBefore;
    Action? _scheduledPresented;

    /// <summary>--capture-at=START:STOP (guest frames, or VITASHARP_CAPTURE_AT): a recording over those frames. Both ends
    /// are taken on the presenting guest thread (<see cref="Core.Hle.Modules.Display.Presented"/>) and the guest waits
    /// at START until the recording records, so it covers exactly those guest frames however late the host's threads
    /// run (a host thread polling the frame count started it late on a loaded machine, past STOP: an empty recording).</summary>
    public void StartScheduled(string[] options)
    {
        string? spec = Runner.Opt(options, "--capture-at") ?? Environment.GetEnvironmentVariable(EnvVars.CaptureAt);
        if (spec == null)
        {
            return;
        }

        var p = spec.Split(':');
        if (p.Length != 2 || !long.TryParse(p[0].TrimStart('f'), out long a) || !long.TryParse(p[1].TrimStart('f'), out long b) || b <= a)
        {
            Log.Warn($"--capture-at={spec} not recognised (use START:STOP guest frames)");
            return;
        }
        int phase = 0; // 0: before START, 1: recording, 2: stopped (only the presenting thread changes it)
        Action? before = Core.Hle.Modules.Display.Presented;
        _presentedBefore = before;
        _scheduledPresented = () =>
        {
            before?.Invoke();
            long frame = Core.Hle.Modules.Display.FramesPresented;
            if (phase == 0 && frame >= a)
            {
                phase = 1;
                if (!Capture.Start("--capture-at", limit: false) || !Capture.WaitUntilRecording(ScheduledStartWaitMs))
                {
                    Log.Warn($"--capture-at: the recording did not begin at guest frame {frame}");
                }
            }
            else if (phase == 1 && frame >= b)
            {
                phase = 2;
                // a start still taking its save state keeps the stop and does it when it completes
                if (!Capture.Stop("--capture-at"))
                {
                    Log.Warn($"--capture-at: no recording to stop at guest frame {frame}");
                }
            }
        };
        Core.Hle.Modules.Display.Presented = _scheduledPresented;
    }

    readonly object _spirvLock = new();
    ShaderCompiler? _spirv;

    /// <summary>The shaders.tsv compiler (<see cref="ShaderCompiler.ForChecks"/>), made at the first capture.</summary>
    ShaderCompiler SpirvCheck()
    {
        lock (_spirvLock)
        {
            return _spirv ??= ShaderCompiler.ForChecks();
        }
    }

    public void Dispose()
    {
        if (_scheduledPresented != null && Core.Hle.Modules.Display.Presented == _scheduledPresented)
        {
            Core.Hle.Modules.Display.Presented = _presentedBefore;
        }

#if VITASHARP_DEVELOPER
        Core.Util.Developer.AutoCapture.Detach();
#endif
        Capture.StopAndWait();
        Capture.Dispose();
        lock (_spirvLock)
        {
            _spirv?.Dispose();
            _spirv = null;
        }
    }

    // ------------------------------------------------------------------ re-run

    /// <summary>
    /// <c>rerun DIR [--from=preroll|start|markN] [--window] [--boot=title] [--seconds=N] [options]</c>: brings up the capture's
    /// program from its state alone (no file of the game or the plugins; --boot=title: boots the installed game and
    /// loads the state into it) with the capture's options, loads its state (the pre-roll's by default), plays the recorded input back by guest clock and
    /// records the re-run as a capture of its own (no state, no GPU dump unless --rerun-gpu-dump) into
    /// DIR/reruns/, then analyzes it. Headless unless --window.
    /// </summary>
    public static int Rerun(string dir, string[] extra)
    {
        dir = Path.GetFullPath(dir);
        var session = ReadSession(Path.Combine(dir, "session.txt"));
        if (session.Count == 0)
        {
            Console.Error.WriteLine($"{dir}: no session.txt (not a Gravar tudo capture)");
            return 1;
        }
        string from = Runner.Opt(extra, "--from") ?? (File.Exists(Path.Combine(dir, "state_preroll.vss")) ? "preroll" : "start");
        if (!CaptureStates.IsValid(from))
        {
            Console.Error.WriteLine($"--from={from}: preroll, start or markN (the player's N-th mark, state_mark_N.vss)");
            return 1;
        }

        string state = Path.Combine(dir, CaptureStates.FileName(from));
        if (!File.Exists(state))
        {
            Console.Error.WriteLine($"{state} not found: this capture has no {from} save state");
            return 1;
        }
        string titleId = session.GetValueOrDefault("title-id", "");
        // the program comes from the state itself (its memory holds the game's modules and the plugins), so the re-run
        // needs neither the game nor the plugins of the computer that recorded it, and gives the same result whether
        // they are installed here or not; --boot=title boots the installed game instead and loads the state into it.
        // A path recorded in the capture is never opened: the title is looked up in this data folder.
        bool fromState = !extra.Contains("--boot=title") && SaveStates.CanBootFromState(state);
        string app;
        if (fromState)
        {
            string guest = session.GetValueOrDefault("app-guest-path", "") is { Length: > 0 } g && g.Contains(':') ? g : Core.Io.FirmwareLayout.Applications.Guest(titleId);
            app = Path.GetFullPath(Core.Io.FirmwareLayout.GuestToHost(Program.FsRoot, guest));
        }
        else
        {
            try
            {
                app = Program.ResolveApp(titleId);
            }
            catch (DirectoryNotFoundException)
            {
                Console.Error.WriteLine($"game {titleId} is not installed in {Program.DataRoot} and the capture's state cannot boot without it (saved by an earlier build)");
                return 1;
            }
        }

        string[] drop = ["--capture", "--load-state", "--boot-state", "--boot=", "--save-state", "--gpu-dump-at", "--diag-at", "--input=", "--nav", "--seconds", "--frames", "--fullscreen", "--headless", "--start-paused", "--debug-mode-at"];
        var original = session.GetValueOrDefault("options", "").Split('\t', StringSplitOptions.RemoveEmptyEntries).Where(o => !drop.Any(o.StartsWith));
        bool window = extra.Contains("--window");
        var opts = original
            .Concat(extra.Where(e => e != "--window" && !e.StartsWith("--from=") && !e.StartsWith("--boot=")))
            .Append(fromState ? $"--boot-state={state}" : $"--load-state={state}")
            .Append($"--capture-playback={dir}@{from}")
            .ToList();
        if (!window)
        {
            opts.Add("--headless");
            opts.Add("--vulkan");
            if (!extra.Any(e => e.StartsWith("--seconds=")))
            {
                opts.Add("--seconds=3600");
            }
        }
        Console.WriteLine($"re-run of {Path.GetFileName(dir)} from {Path.GetFileName(state)}: run {app} {string.Join(' ', opts)}");
        return Runner.Run(app, opts.ToArray());
    }

    static Dictionary<string, string> ReadSession(string path)
    {
        var d = new Dictionary<string, string>();
        if (!File.Exists(path))
        {
            return d;
        }

        foreach (var line in File.ReadLines(path))
        {
            int c = line.IndexOf(": ", StringComparison.Ordinal);
            if (c > 0 && !line.StartsWith(' '))
            {
                d.TryAdd(line[..c], line[(c + 2)..]);
            }
        }
        return d;
    }

    /// <summary>--capture-playback=DIR@preroll|start: the recorded input replaces the host's from the moment the
    /// state is loaded; the re-run is recorded into DIR/reruns/ and the run ends 2 s after the last recorded event.</summary>
    public sealed class Playback
    {
        public InputPlayback Input { get; }
        readonly long _fromUs;
        readonly string _dir;
        public volatile bool Done;

        Playback(string dir, InputPlayback input, long fromUs)
        {
            _dir = dir;
            Input = input;
            _fromUs = fromUs;
        }

        public static Playback? Install(Emulator emu, VulkanRendererOptions ro, Func<VulkanRenderer?> renderer, string[] options)
        {
            if (Runner.Opt(options, "--capture-playback") is not { } spec)
            {
                return null;
            }

            int at = spec.LastIndexOf('@');
            string dir = at > 1 ? spec[..at] : spec, from = at > 1 ? spec[(at + 1)..] : "preroll";
            var session = ReadSession(Path.Combine(dir, "session.txt"));
            string key = CaptureStates.IsValid(from) ? CaptureStates.SessionKey(from) : "preroll-state";
            var line = session.GetValueOrDefault(key, "");
            var parts = line.Split(' ');
            int gi = Array.IndexOf(parts, "guest-us");
            if (gi < 0 || gi + 1 >= parts.Length || !long.TryParse(parts[gi + 1], out long fromUs))
            {
                Log.Warn($"--capture-playback: {key} not found in {dir}/session.txt");
                return null;
            }
            var input = InputPlayback.Load(Path.Combine(dir, "input.tsv"));
            // what the recording read from the title's mounts goes back over them: the game reads the same bytes without being installed
            string filesDir = Path.Combine(dir, "reruns", ".files");
            try
            {
                if (Directory.Exists(filesDir))
                {
                    Directory.Delete(filesDir, true);
                }
            }
            catch (IOException)
            {
            }

            CapturedFiles? files = CapturedFiles.Materialize(dir, filesDir);
            CapturedFiles.Active = files;
            CaptureHooks.Files = files;
            // the audio the recording's decoders and NGS voices consumed: put back or checked frame by frame
            CapturedAudioInputs? audioInputs = CapturedAudioInputs.Load(dir, fromUs);
            CaptureHooks.AudioInputs = audioInputs;
            Log.Info(files != null
                ? $"[capture] re-run: {files.Files} files and {files.Reads} reads of the recording put back over the title's mounts ({files.MissingContents} reads without their contents: over the recording's limit)"
                : "[capture] re-run: the capture has no files/ (recorded by an earlier build): the game's files are this data folder's");
            emu.Host.Input = input;
            emu.Host.Motion = input;
            CaptureHooks.Random = input;
            var pb = new Playback(dir, input, fromUs);
            var root = Path.Combine(dir, "reruns");
            var control = new SessionCaptureControl(emu, ro, renderer, options.Where(o => !o.StartsWith("--capture-preroll")).ToArray(), null, null,
                new SessionCaptureOptions { Root = root, SetPresentTap = null!, StartState = false, GpuDump = options.Contains("--rerun-gpu-dump"), Zip = false, Files = false, KeepCallTrace = true, StopHint = "re-run" });
            // every HLE call from the state on: the trace starts while the load still holds the game
            // (only this emulator's loads: the events are the process's, and a trace begun for another one never ended)
            SaveStates.Restored += restored =>
            {
                if (ReferenceEquals(restored, emu))
                {
                    HleCallTrace.Begin();
                }
            };
            SaveStates.Loaded += loadedEmulator =>
            {
                if (!ReferenceEquals(loadedEmulator, emu))
                {
                    return;
                }

                long firstFlip = SaveStates.FramesPresentedAtLastLoad;
                input.Activate(fromUs);
                control.Capture.Start("re-run", limit: false);
                new Thread(() =>
                {
                    while (GuestClock.Microseconds < input.LastUs + 2_000_000 && emu.Running)
                    {
                        Thread.Sleep(20);
                    }

                    for (int i = 0; i < 400 && !control.Capture.Stop("re-run end"); i++)
                    {
                        Thread.Sleep(25);
                    }

                    control.Capture.Idle.Wait(180000);
                    string cmp;
                    try
                    {
                        cmp = control.Capture.Dir is { } rd ? CaptureAnalyzer.Compare(pb._dir, rd, rerunFirstFlip: firstFlip) : "no re-run capture";
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException)
                    {
                        // A broken or partial frames file must not take the process down before the PERF summary.
                        cmp = $"compare: failed ({ex.Message})";
                    }
                    if (audioInputs != null)
                    {
                        cmp += "\n" + audioInputs.Describe();
                    }

                    if (files != null)
                    {
                        cmp += files.ReadsOutside == 0
                            ? $"\nfiles: every read of the title's files was one the recording made"
                            : $"\nfiles: {files.ReadsOutside} reads the recording did not make (the log names the first of each file): the re-run diverged there";
                        if (files.FirmwareMismatches > 0)
                        {
                            cmp += $"\nfirmware: {files.FirmwareMismatches} of the {files.FirmwareModules} firmware modules the recording loaded differ from this computer's (the log names them): the re-run ran another firmware's code from there";
                        }

                        if (files.ReadsWithoutBytes > 0)
                        {
                            cmp += $"\nfiles: {files.ReadsWithoutBytes} reads could not be put back, the recording kept their hashes only (the log names the first of each file; record with --capture-files-mb=MB to keep the bytes): the re-run read zeros there";
                        }
                    }

                    Log.Info($"[capture] re-run recorded: {control.Capture.Dir} (report.txt there; compare.txt against the original); {cmp}");
                    Console.WriteLine($"re-run capture: {control.Capture.Dir}");
                    Console.WriteLine(cmp);
                    pb.Done = true;
                })
                {
                    IsBackground = true,
                    Name = "rerun-end"
                }.Start();
            };
            Log.Info($"[capture] re-run of {dir} from the {from} state (guest time {fromUs / 1e6:F3} s): {input.Events} recorded events");
            return pb;
        }
    }
}
