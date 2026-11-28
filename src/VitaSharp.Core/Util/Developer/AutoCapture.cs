#if VITASHARP_DEVELOPER
using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Input;

namespace VitaSharp.Core.Util.Developer;

/// <summary>
/// Developer builds only: "Gravar tudo" captures that start by themselves (VITASHARP_AUTO_CAPTURE=1, or a list of
/// kinds: <c>music,black,noframe</c>) when the run shows one of the problems players report: stopped music, a black
/// screen, or no frame at all (<see cref="AutoCaptureRules"/>). Each kind records at most once per session: the
/// pre-roll (armed here, 10 s, when nothing armed it) holds the seconds before the problem, the recording goes on
/// <see cref="PostRollSeconds"/> after it, and the start reason ("auto: &lt;cause&gt;") goes into the log
/// (<c>[autocapture]</c>), input.tsv and report.txt ("auto capture:" line). Shared by the desktop and Android front
/// ends (<see cref="Attach"/> with their <see cref="SessionCapture"/>).
/// <para>Cost: off (the default), one static readonly test per presented frame in a developer build and nothing in a
/// normal build (the type is not compiled). On: the input-wait detector runs (it reads the debug copy of each
/// presented frame), plus <see cref="AutoCaptureRules.IsBlack"/> on that copy and a 4 Hz tick; no allocation per
/// frame (AutoCaptureCostTests).</para>
/// </summary>
public static class AutoCapture
{
    /// <summary>The kinds VITASHARP_AUTO_CAPTURE asks for (none when unset or 0).</summary>
    public static readonly bool Enabled = Parse(Environment.GetEnvironmentVariable(EnvVars.AutoCapture), out s_kinds);
    private static readonly bool[] s_kinds;

    /// <summary>Seconds recorded after the problem, before the capture stops by itself.</summary>
    public static double PostRollSeconds = 5;
    /// <summary>The pre-roll armed when nothing armed one.</summary>
    public const double PreRollSeconds = 10;
    private const int TickMs = 250;

    private static readonly object s_lock = new();
    private static AutoCaptureRules? s_rules;
    private static SessionCapture? s_capture;
    private static Thread? s_thread;
    private static volatile string? s_pending;
    private static volatile bool s_stop;
    private static AutoCapturePort[] s_ports = new AutoCapturePort[16];
    private static long s_framesSeen, s_blackFrames;

    /// <summary>Whether <see cref="OnFrame"/> runs: the automatic captures, or a bench matrix boot counting black frames
    /// (<see cref="Observe"/>).</summary>
    public static volatile bool Observing = Enabled;

    /// <summary>Frames <see cref="OnFrame"/> saw, and the black ones among them (the bench matrix's "black" column).</summary>
    public static long FramesSeen => Interlocked.Read(ref s_framesSeen);
    public static long BlackFramesSeen => Interlocked.Read(ref s_blackFrames);

    /// <summary>Counts the frames and the black ones without capturing (a bench matrix boot; the input-wait detector
    /// must run too: <see cref="InputWaitMonitor.Retain"/>).</summary>
    public static void Observe() => Observing = true;

    /// <summary>Reads VITASHARP_AUTO_CAPTURE: "1"/"on"/"all" = every kind, else a comma-separated list of music, black,
    /// noframe. False (no kind) when unset, empty or "0".</summary>
    internal static bool Parse(string? value, out bool[] kinds)
    {
        kinds = new bool[3];
        if (string.IsNullOrWhiteSpace(value) || value == "0" || value.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool any = false;
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "1":
                case "on":
                case "all":
                    Array.Fill(kinds, true);
                    any = true;
                    break;
                case "music":
                    kinds[(int)AutoCaptureKind.MusicStopped] = true;
                    any = true;
                    break;
                case "black":
                    kinds[(int)AutoCaptureKind.BlackScreen] = true;
                    any = true;
                    break;
                case "noframe":
                    kinds[(int)AutoCaptureKind.NoFrame] = true;
                    any = true;
                    break;
                default:
                    Log.Warn($"{EnvVars.AutoCapture}: unknown kind '{part}' (music, black, noframe, 1)");
                    break;
            }
        }

        return any;
    }

    /// <summary>A session's capture: the detectors run until <see cref="Detach"/> (when <see cref="Enabled"/>).</summary>
    public static void Attach(SessionCapture capture)
    {
        if (!Enabled)
        {
            return;
        }

        lock (s_lock)
        {
            DetachLocked();
            var rules = new AutoCaptureRules();
            for (int i = 0; i < s_kinds.Length; i++)
            {
                rules.Enable((AutoCaptureKind)i, s_kinds[i]);
            }

            s_rules = rules;
            s_capture = capture;
            s_pending = null;
            s_stop = false;
            InputWaitMonitor.Retain();
            if (!capture.Armed)
            {
                capture.SetPreRoll(PreRollSeconds);
            }

            s_thread = new Thread(Loop) { IsBackground = true, Name = "auto capture", Priority = ThreadPriority.BelowNormal };
            s_thread.Start();
            Log.Info($"[autocapture] on: {Describe(s_kinds)}; music stopped > {rules.MusicSilenceSeconds:0.#} s, black for {rules.BlackFrames} frames, no frame for {rules.NoFrameSeconds:0.#} s; pre-roll {PreRollSeconds:0} s, post-roll {PostRollSeconds:0} s, once per kind per session");
        }
    }

    /// <summary>The session ends.</summary>
    public static void Detach()
    {
        lock (s_lock)
        {
            DetachLocked();
        }
    }

    private static void DetachLocked()
    {
        if (s_rules == null)
        {
            return;
        }

        s_stop = true;
        s_thread?.Join(2000);
        s_thread = null;
        s_rules = null;
        s_capture = null;
        InputWaitMonitor.Release();
    }

    /// <summary>The GPU worker, for every presented frame the input-wait detector saw (its debug copy).</summary>
    public static void OnFrame(ReadOnlySpan<byte> rgba, int width, int height, ScreenActivity state)
    {
        bool black = AutoCaptureRules.IsBlack(rgba, width, height);
        Interlocked.Increment(ref s_framesSeen);
        if (black)
        {
            Interlocked.Increment(ref s_blackFrames);
        }

        AutoCaptureRules? rules = s_rules;
        if (rules == null)
        {
            return;
        }

        if (rules.OnFrame(Now, black, state) is { } cause)
        {
            // started on the tick thread, never on the GPU worker
            s_pending = cause;
        }
    }

    private static double Now => EmulationPause.ActiveHostTicks / (double)Stopwatch.Frequency;

    private static void Loop()
    {
        while (!s_stop)
        {
            Thread.Sleep(TickMs);
            AutoCaptureRules? rules = s_rules;
            SessionCapture? capture = s_capture;
            if (rules == null || capture == null)
            {
                return;
            }

            string? cause = Interlocked.Exchange(ref s_pending, null);
            double now = Now;
            ActivityCounters counters = InputWaitMonitor.Counters(0);
            long load = counters.FileBytes + counters.FileOpens + counters.ModuleLoads + counters.CodeBlocks;
            cause ??= rules.CheckNoFrame(now, load, InputWaitMonitor.State);
            cause ??= rules.CheckMusic(now, OpenPorts());
            if (cause != null)
            {
                Trigger(capture, cause);
            }
        }
    }

    /// <summary>The open audio ports, into a reused array (no allocation per tick once it is big enough).</summary>
    private static ReadOnlySpan<AutoCapturePort> OpenPorts()
    {
        int n = 0;
        foreach (AudioDiagnostics.PortStats port in AudioDiagnostics.OpenPorts())
        {
            if (n == s_ports.Length)
            {
                Array.Resize(ref s_ports, n * 2);
            }

            s_ports[n++] = new AutoCapturePort(port.Name, port.Outputs, AudioDiagnostics.SecondsSinceOutput(port), port.ExpectedPerSecond);
        }

        return s_ports.AsSpan(0, n);
    }

    private static void Trigger(SessionCapture capture, string cause)
    {
        if (capture.RecordingSeconds > 0 || capture.SavePercent >= 0)
        {
            Log.Info($"[autocapture] {cause}: not recorded (a recording is running or being saved)");
            return;
        }

        string reason = "auto: " + cause;
        if (!capture.Start(reason))
        {
            Log.Info($"[autocapture] {cause}: the capture refused to start");
            return;
        }

        Log.Info(string.Create(CultureInfo.InvariantCulture, $"[autocapture] {cause}: recording (pre-roll {(capture.Armed ? "armed" : "off")}), stops in {PostRollSeconds:0} s"));
        Task.Run(async () =>
        {
            capture.WaitUntilRecording(30000);
            await Task.Delay(TimeSpan.FromSeconds(PostRollSeconds));
            capture.Stop("auto: post-roll done");
        });
    }

    private static string Describe(bool[] kinds)
    {
        var names = new List<string>();
        if (kinds[(int)AutoCaptureKind.MusicStopped])
        {
            names.Add("music");
        }

        if (kinds[(int)AutoCaptureKind.BlackScreen])
        {
            names.Add("black");
        }

        if (kinds[(int)AutoCaptureKind.NoFrame])
        {
            names.Add("noframe");
        }

        return string.Join(",", names);
    }
}
#endif
