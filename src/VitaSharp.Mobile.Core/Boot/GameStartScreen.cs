using System.Globalization;
using VitaSharp.Core.Boot;
using VitaSharp.Core.Input;
using VitaSharp.Core.Localization;

namespace VitaSharp.Mobile.Core.Boot;

/// <summary>
/// The Android game screen's loading screen from the tap to the game's first frame: the boot steps of
/// <see cref="LoadingScreen"/> (the desktop launcher's loading window shows the same model) and then, once they are over
/// (<see cref="BootStep.Ready"/>: the game's threads run), the game's own start until it shows its first frame. On the
/// Vita the system keeps the application's start-up picture on screen until then (the desktop's game window does the
/// same with its boot splash); before, the Android screen went at <see cref="BootStep.Ready"/> and left a black screen
/// for as long as the game loaded (Dead Space on the phone: 14 s), which looked like a hang.
/// <para>
/// While the game starts, the screen says for how long and what the emulator sees it do, from the counters of the
/// "waiting for input" detector (<see cref="InputWaitMonitor.Counters"/>, the source of the log's <c>[input-wait]</c>
/// LOADING/BUSY lines, with its thresholds, <see cref="InputWaitDetector.LoadBytesPerSecond"/> and the others): files
/// read, ARM code translated, shaders compiled, or none of these (the game computes, or hangs: the F8 capture tells).
/// Platform-neutral and fed by the caller (<see cref="Sample"/>: frames shown, counters, seconds), so a test drives it
/// without a device, a renderer or a host clock.
/// </para>
/// </summary>
public sealed class GameStartScreen
{
    /// <summary>The activity rates are taken over at least this much time between two samples.</summary>
    public const double ActivityWindowSeconds = 1.0;

    /// <summary>The separator of the activities (a middle dot between spaces; the sources stay ASCII).</summary>
    private static readonly string s_middleDot = " " + (char)0xB7 + " ";

    private ActivityCounters _atReady;
    private ActivityCounters _windowStart;
    private double _windowStartSeconds;
    private bool _haveSample;

    public GameStartScreen(LoadingScreen screen)
    {
        Screen = screen;
        screen.Changed += () => Changed?.Invoke();
    }

    /// <summary>The boot steps' model (title, picture, steps, the two waits with "Cancelar", a failure).</summary>
    public LoadingScreen Screen { get; }

    /// <summary>The boot steps are over and the game starts: the screen waits for its first frame.</summary>
    public bool Starting { get; private set; }

    /// <summary>Seconds since the boot steps ended (the last <see cref="Sample"/>).</summary>
    public double StartingSeconds { get; private set; }

    /// <summary>What the game does now (<see cref="ScreenActivity.Loading"/> or <see cref="ScreenActivity.Busy"/>);
    /// <see cref="ScreenActivity.Unknown"/> until a window of samples is in.</summary>
    public ScreenActivity Activity { get; private set; }

    /// <summary>The activities seen in the last window (files, code, shaders), for the text.</summary>
    public bool ReadsFiles { get; private set; }

    public bool TranslatesCode { get; private set; }

    public bool CompilesShaders { get; private set; }

    /// <summary>What the game did since the boot steps ended: bytes read, code blocks translated, shaders compiled.</summary>
    public ActivityCounters SinceReady { get; private set; }

    /// <summary>The screen is over: the game's first frame is on screen, or its process ended.</summary>
    public bool IsDone => Screen.IsDone;

    public bool IsFailed => Screen.IsFailed;

    /// <summary>"Cancelar" is offered (one of the two waits of the boot steps runs).</summary>
    public bool CanCancel => !Starting && Screen.CanCancel;

    /// <summary>The bar's fraction; null runs the bar without an end (the game's start has no known total).</summary>
    public double? Fraction => Starting && !IsDone && !IsFailed ? null : Screen.Fraction;

    /// <summary>Raised after every change (on the thread that made it).</summary>
    public event Action? Changed;

    /// <summary>The main line: the boot step (<see cref="LoadingScreen.StepText"/>), then "Iniciando o jogo (12 s)".</summary>
    public string StepText => Starting && !IsFailed
        ? Loc.Format("LoadingStartingElapsed", ((int)StartingSeconds).ToString(Loc.Culture))
        : Screen.StepText;

    /// <summary>The line under it while the game starts: what it does now and what it did so far; null otherwise.</summary>
    public string? ActivityText
    {
        get
        {
            if (!Starting || IsFailed || IsDone || !_haveSample)
            {
                return null;
            }

            string totals = Loc.Format("LoadingActivityTotals",
                (SinceReady.FileBytes / (1024.0 * 1024.0)).ToString("F1", Loc.Culture),
                SinceReady.CodeBlocks.ToString("N0", Loc.Culture),
                SinceReady.ShaderCompiles.ToString("N0", Loc.Culture));
            string? now = Activity switch
            {
                ScreenActivity.Loading => string.Join(s_middleDot, NowParts()),
                ScreenActivity.Busy => Loc.Get("LoadingActivityBusy"),
                _ => null,
            };
            return now == null ? totals : now + "\n" + totals;
        }
    }

    private List<string> NowParts()
    {
        var parts = new List<string>(3);
        if (ReadsFiles)
        {
            parts.Add(Loc.Get("LoadingActivityFiles"));
        }

        if (TranslatesCode)
        {
            parts.Add(Loc.Get("LoadingActivityCode"));
        }

        if (CompilesShaders)
        {
            parts.Add(Loc.Get("LoadingActivityShaders"));
        }

        return parts;
    }

    /// <summary>A <see cref="BootProgress.Reported"/> step: <see cref="BootStep.Ready"/> starts the wait for the first
    /// frame (with <paramref name="counters"/> as they are then); the others go to <see cref="Screen"/>.</summary>
    public void OnStep(BootStep step, in ActivityCounters counters)
    {
        if (step != BootStep.Ready)
        {
            Screen.OnStep(step);
            return;
        }

        if (Starting || IsDone || IsFailed)
        {
            return;
        }

        Starting = true;
        _atReady = counters;
        _windowStart = counters;
        _windowStartSeconds = 0;
        _haveSample = false;
        Activity = ScreenActivity.Unknown;
        Changed?.Invoke();
    }

    /// <summary>
    /// The game screen's periodic look (a few times a second) while the game starts: <paramref name="framesShown"/>
    /// frames on screen since the start (any: the screen goes), the counters now and the seconds since the boot steps
    /// ended.
    /// </summary>
    public void Sample(long framesShown, in ActivityCounters counters, double secondsSinceReady)
    {
        if (!Starting || IsDone || IsFailed)
        {
            return;
        }

        if (framesShown > 0)
        {
            Screen.End();
            return;
        }

        StartingSeconds = secondsSinceReady;
        SinceReady = Minus(counters, _atReady);
        double window = secondsSinceReady - _windowStartSeconds;
        if (window >= ActivityWindowSeconds)
        {
            Classify(Minus(counters, _windowStart), window);
            _windowStart = counters;
            _windowStartSeconds = secondsSinceReady;
            _haveSample = true;
        }

        Changed?.Invoke();
    }

    /// <summary>The game process ended before its first frame: the screen goes (as <see cref="LoadingScreen.End"/>).</summary>
    public void End() => Screen.End();

    /// <summary>A shader cache progress of the boot steps (<see cref="LoadingScreen.OnShaderCache"/>).</summary>
    public void OnShaderCache(VitaSharp.Core.Gpu.ShaderCacheLoadProgress progress) => Screen.OnShaderCache(progress);

    /// <summary>A code precompilation progress of the boot steps (<see cref="LoadingScreen.OnCodePrecompile"/>).</summary>
    public void OnCodePrecompile(VitaSharp.Core.Cpu.CodePrecompileProgress progress) => Screen.OnCodePrecompile(progress);

    /// <summary>"Cancelar" (<see cref="LoadingScreen.Cancel"/>): the wait that runs now; null when none runs.</summary>
    public BootStep? Cancel() => Starting ? null : Screen.Cancel();

    /// <summary>The start failed (<see cref="LoadingScreen.Fail"/>), also while the game starts.</summary>
    public void Fail(string message, string? logPath) => Screen.Fail(message, logPath);

    /// <summary>"Log completo: &lt;path&gt;" under a failure (<see cref="LoadingScreen.FailureLogText"/>).</summary>
    public string? FailureLogText => Screen.FailureLogText;

    private void Classify(in ActivityCounters delta, double seconds)
    {
        ReadsFiles = delta.FileBytes / seconds >= InputWaitDetector.LoadBytesPerSecond
            || delta.FileOpens / seconds >= InputWaitDetector.OpensPerSecond || delta.ModuleLoads > 0;
        TranslatesCode = delta.CodeBlocks / seconds >= InputWaitDetector.CodeBlocksPerSecond;
        CompilesShaders = delta.ShaderCompiles > 0;
        Activity = ReadsFiles || TranslatesCode || CompilesShaders ? ScreenActivity.Loading : ScreenActivity.Busy;
    }

    private static ActivityCounters Minus(in ActivityCounters a, in ActivityCounters b) => new(
        a.CtrlReads - b.CtrlReads, a.FrontTouchReads - b.FrontTouchReads, a.RearTouchReads - b.RearTouchReads,
        a.FileBytes - b.FileBytes, a.FileOpens - b.FileOpens, a.ModuleLoads - b.ModuleLoads,
        a.ShaderCompiles - b.ShaderCompiles, a.CodeBlocks - b.CodeBlocks);
}
