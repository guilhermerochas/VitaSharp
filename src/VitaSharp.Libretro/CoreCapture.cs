using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Localization;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Libretro;

/// <summary>
/// "Gravar tudo" in the core: the desktop's F8 session capture (<see cref="SessionCapture"/>, docs/notes/session-capture.md)
/// into &lt;data&gt;/captures/, with the same files. The option "Record everything" works as F8: on starts a recording, off stops
/// and saves it, and one that reaches its limit (<see cref="SessionCaptureOptions.MaxSeconds"/>) stops by itself and turns the
/// option off. The frontend's F8 is its own screenshot, so the key is F12 (no default key of RetroArch): it toggles the same way,
/// and the option follows it. The pre-roll is the option "Pre-recording" (10 s, as the desktop's) or VITASHARP_CAPTURE_PREROLL.
/// What the capture says goes to the frontend's screen, where it was saved included.
/// </summary>
internal sealed class CoreCapture : IDisposable
{
    /// <summary>RETROK_F12: no hotkey of RetroArch's defaults (F8 is its screenshot).</summary>
    public const uint Key = 293;

    /// <summary>The folder of the captures in the data folder, as the desktop's.</summary>
    public const string FolderName = "captures";

    /// <summary>The desktop's pre-roll when it is turned on (SessionCaptureControl.DefaultPreRoll).</summary>
    internal const double DefaultPreRoll = 10;

    /// <summary>The longest a game's end waits for a running recording to be saved.</summary>
    private const int EndWaitMs = 120_000;

    /// <summary>The key was pressed (the frontend's keyboard callback); taken on the frontend's thread.</summary>
    private static volatile bool s_keyPressed;

    private readonly ConcurrentQueue<string> _messages = new();
    private readonly double? _environmentPreRoll;
    private string _lastTrigger = "";

    /// <summary>The recording started (1) or stopped (0) since the last <see cref="Update"/>; -1: no change.</summary>
    private int _recordingChange = -1;

    /// <param name="emulator">The game's emulator.</param>
    /// <param name="rendererOptions">The renderer's options: their present tap gets the frames.</param>
    /// <param name="dataRoot">The data folder.</param>
    public CoreCapture(Emulator emulator, VulkanRendererOptions rendererOptions, string dataRoot)
    {
        s_keyPressed = false;
        SessionCaptureOptions options = CreateOptions(emulator, rendererOptions, Path.Combine(dataRoot, FolderName), _messages.Enqueue);
        options.RecordingChanged = recording => Volatile.Write(ref _recordingChange, recording ? 1 : 0);
        ConfigureOptions?.Invoke(options);
        Capture = new SessionCapture(emulator, options);
        // a recording the frontend's last run left open (it died with the core inside it): closed in the background
        string capturesRoot = options.Root;
        _ = Task.Run(() => SalvageDeadCaptures(capturesRoot));
        _environmentPreRoll = double.TryParse(Environment.GetEnvironmentVariable(EnvVars.CapturePreRoll), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
            ? Math.Max(0, seconds)
            : null;
        // a choice kept on from a game closed while it recorded does not record the start of this one
        _lastTrigger = CoreOptions.Get(CoreOptions.Capture);
        if (_lastTrigger == "on" && CoreOptions.Set(CoreOptions.Capture, "off"))
        {
            _lastTrigger = "off";
        }

        FollowPreRoll();
    }

    public SessionCapture Capture { get; }

    /// <summary>
    /// Closes the recordings a dead process left open under <paramref name="root"/> (the frontend died with the core
    /// inside it while recording; docs/notes/session-capture.md, "crash-safe capture"): log.txt, crash.txt, report.txt
    /// and the zip from what reached the disk. How many it closed.
    /// </summary>
    internal static int SalvageDeadCaptures(string root)
    {
        try
        {
            return CaptureCrashSalvage.SalvageOrphans(root, "the next game load").Count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the captures folder cannot be read: nothing to close, the game loads as before
            return 0;
        }
    }

    /// <summary>Changes the options of the next games' captures (tests: a short limit on a clock of their own).</summary>
    internal static Action<SessionCaptureOptions>? ConfigureOptions { get; set; }

    /// <summary>The options of the core's capture: the desktop's hooks (notes, threads, GPU dump header, log), from the core.</summary>
    /// <param name="status">What the capture tells the player (any thread).</param>
    internal static SessionCaptureOptions CreateOptions(Emulator emulator, VulkanRendererOptions rendererOptions, string root, Action<string> status)
    {
        return new SessionCaptureOptions
        {
            Root = root,
            Platform = "libretro",
            SetPresentTap = tap => rendererOptions.PresentTap = tap,
            DumpHeader = () => DumpHeader(emulator),
            Threads = () => SessionCapture.DescribeThreads(emulator),
            LogFile = CoreLogFile.FlushedPath,
            // shaders.tsv: the GLSL of each program checked by a compiler of its own, made at the first capture
            CompileShader = (glsl, vertex) => SpirvCheck().CompileError(glsl, vertex),
            Info = () => Info(emulator),
            StopHint = Loc.Get("CoreCaptureStopHint"),
            Status = status,
        };
    }

    /// <summary>The frontend's keyboard: whether the key was the capture's (it goes nowhere else then).</summary>
    public static bool TakeKey(bool down, uint key)
    {
        if (key != Key)
        {
            return false;
        }

        if (down)
        {
            s_keyPressed = true;
        }

        return true;
    }

    /// <summary>Once per retro_run, on the frontend's thread: the key, the option that follows the recording, and the messages of
    /// the capture on the screen.</summary>
    public void Update()
    {
        if (s_keyPressed)
        {
            s_keyPressed = false;
            Capture.Toggle("F12");
        }

        int change = Interlocked.Exchange(ref _recordingChange, -1);
        if (change >= 0)
        {
            // the key started it, or it stopped by itself at its limit: the option says so
            string recording = change == 1 ? "on" : "off";
            if (CoreOptions.Get(CoreOptions.Capture) != recording && CoreOptions.Set(CoreOptions.Capture, recording))
            {
                _lastTrigger = recording;
            }
        }

        while (_messages.TryDequeue(out string? message))
        {
            RetroMessage.Info(message);
        }
    }

    /// <summary>The player changed an option (the frontend's thread): "Record everything" turned on starts a recording, turned
    /// off stops and saves it, as F8 on the desktop; "Pre-recording" arms or disarms the pre-roll.</summary>
    public void FollowOptions()
    {
        string choice = CoreOptions.Get(CoreOptions.Capture);
        if (choice != _lastTrigger)
        {
            _lastTrigger = choice;
            if (choice == "on" && !Capture.IsRecording && !Capture.Start("option") && CoreOptions.Set(CoreOptions.Capture, "off"))
            {
                _lastTrigger = "off"; // refused (the last one is still being saved): nothing records
            }
            else if (choice != "on")
            {
                Capture.Stop("option");
            }
        }

        FollowPreRoll();
    }

    /// <summary>The game ends: a running recording is saved first (the analysis is skipped: the frontend waits).</summary>
    public void Dispose()
    {
        if (Capture.IsRecording || Capture.SavePercent >= 0)
        {
            Capture.Hurry();
        }

        Capture.StopAndWait(EndWaitMs);
        Capture.Dispose();
    }

    /// <summary>The option, or else VITASHARP_CAPTURE_PREROLL: the desktop's 10 s when it is on.</summary>
    private void FollowPreRoll()
    {
        double seconds = CoreOptions.IsOn(CoreOptions.PreRoll) ? DefaultPreRoll : _environmentPreRoll ?? 0;
        Capture.SetPreRoll(seconds);
    }

    private static readonly Lock s_spirvLock = new();
    private static ShaderCompiler? s_spirv;

    private static ShaderCompiler SpirvCheck()
    {
        lock (s_spirvLock)
        {
            return s_spirv ??= ShaderCompiler.ForChecks();
        }
    }

    /// <summary>What the capture's report says of this run.</summary>
    internal static string Info(Emulator emulator)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"build: {SaveStateFile.EmulatorVersion} (libretro core)");
        text.AppendLine(CultureInfo.InvariantCulture, $"runtime: .NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription} {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} logical CPUs");
        text.AppendLine(CultureInfo.InvariantCulture, $"cpu: {Core.Cpu.Jit.Describe()}, {Core.Cpu.CpuCore.InstructionsPerSecond / 1_000_000} MHz pacing (0 = unpaced)");
        text.AppendLine(CultureInfo.InvariantCulture, $"debug-mode: {(DebugMode.Enabled ? "on" : "off")}");
        text.AppendLine(CultureInfo.InvariantCulture, $"frontend: internal resolution {RetroCore.InternalResolution}x");
        text.AppendLine(CultureInfo.InvariantCulture, $"touchpad: {CoreTouchpad.Describe()}");
        foreach (string line in CoreLibraries.CaptureLines())
        {
            text.AppendLine(line);
        }

        if (emulator.Gpu.Backend is VulkanRenderer renderer)
        {
            foreach (string line in renderer.DescribeForDiagnostics().Split('\n'))
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"renderer: {line.TrimEnd('\r')}");
            }
        }
        else
        {
            text.AppendLine("renderer: none (the CPU's framebuffers are shown)");
        }

        return text.ToString();
    }

    private static GpuDumpHeader DumpHeader(Emulator emulator)
    {
        var header = new GpuDumpHeader();
        header["title-id"] = emulator.TitleId;
        header["title"] = emulator.Title;
        header["app-path"] = emulator.AppPath;
        header["build"] = SaveStateFile.EmulatorVersion;
        int plus = SaveStateFile.EmulatorVersion.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            header["commit"] = new string([.. SaveStateFile.EmulatorVersion[(plus + 1)..].TakeWhile(char.IsLetterOrDigit)]);
        }

        header["created"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        header["os"] = $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}, .NET {Environment.Version}";
        header["frontend"] = "libretro";
        header["cpu"] = Core.Cpu.Jit.Describe();
        if (emulator.Gpu.Backend is VulkanRenderer renderer)
        {
            header["gpu"] = renderer.DeviceName;
            int index = 0;
            foreach (string line in renderer.DescribeForDiagnostics().Split('\n'))
            {
                header[string.Create(CultureInfo.InvariantCulture, $"renderer.{index++}")] = line.TrimEnd('\r');
            }
        }

        header["resolution"] = string.Create(CultureInfo.InvariantCulture, $"{RetroCore.InternalResolution}x");
        header["debug-mode"] = DebugMode.Enabled ? "on" : "off";
        return header;
    }
}
