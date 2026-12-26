using Android.Content.Res;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using VitaSharp.Android.Services;
using VitaSharp.Core.Boot;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Input;
using VitaSharp.Mobile.Core.Boot;
using VitaSharp.Mobile.Core.Library;
using AppColors = VitaSharp.Mobile.Core.Ui.AppColors;
using AView = Android.Views.View;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;
using ProgressBar = Android.Widget.ProgressBar;

namespace VitaSharp.Android.Game;

/// <summary>
/// The loading screen over the game from the tap on (the desktop launcher's loading window, the same
/// <see cref="LoadingScreen"/> model): the game's start-up picture (sce_sys/pic0.png, what the Vita shows while a
/// process loads), its icon and name, the current step with its bar and, during "Carregando o cache de shaders" and
/// "Pre-compilando codigo ARM", "Cancelar" (the game starts right away; the rest goes on in the background). After the
/// boot steps it stays until the game's first frame is on screen, saying for how long the game starts and what the
/// emulator sees it do (<see cref="GameStartScreen"/>: files, code, shaders; the source of the log's [input-wait]
/// lines), so a long start never looks like a hang. It goes then, or when its start failed. In the app's palette,
/// fonts and corners (Mobile.Core AppColors, the pause menu's building blocks).
/// </summary>
public sealed partial class GameActivity
{
    /// <summary>How often the screen looks at the game's start (frames, counters) after the boot steps.</summary>
    const int StartingPollMs = 250;

    GameStartScreen? _loadingScreen;
    FrameLayout? _loadingView;
    TextView? _loadingStep;
    TextView? _loadingActivity;
    ProgressBar? _loadingBar;
    AView? _loadingCancel;
    System.Diagnostics.Stopwatch? _startingClock;
    bool _startingRetained;

    /// <summary>Builds the screen (shown at once) and follows the boot steps and the two waits; called from OnCreate.</summary>
    void AddLoadingScreen(FrameLayout root, GameEntry game)
    {
        string picture = VitaSharp.Core.Io.Vfs.ResolveCaseInsensitive(game.AppDir, "sce_sys/pic0.png");
        // the resolution the game starts with: its own choice, else the global one (Ajustes)
        var effective = VitaSharp.Mobile.Core.Settings.EffectiveSettings.Resolve(AppServices.Prefs, AppServices.GameSettingsFor(game.TitleId));
        string detail = LoadingScreen.ResolutionDetail(effective.ResScaleValue);
        var model = new LoadingScreen(game.Title, game.IconPath, File.Exists(picture) ? picture : null, detail);
        var screen = _loadingScreen = new GameStartScreen(model);
        var view = _loadingView = new FrameLayout(this) { Clickable = true };
        view.SetBackgroundColor(Color.ParseColor(AppColors.Background));
        if (model.BackgroundPath is { } path && BitmapFactory.DecodeFile(path) is { } bitmap)
        {
            var background = new ImageView(this);
            background.SetImageBitmap(bitmap);
            background.SetScaleType(ImageView.ScaleType.CenterCrop!);
            background.Alpha = AppColors.PictureOpacity;
            view.AddView(background, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        }

        // the pause menu's panel: the same fill, outline and corners
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetGravity(GravityFlags.CenterHorizontal);
        card.SetPadding(Dp(28), Dp(22), Dp(28), Dp(18));
        card.Background = Rounded(CPanel, 22, CPanelBorder);

        if (model.IconPath is { } icon && File.Exists(icon) && BitmapFactory.DecodeFile(icon) is { } iconBitmap)
        {
            var image = new ImageView(this);
            var rounded = AndroidX.Core.Graphics.Drawable.RoundedBitmapDrawableFactory.Create(Resources!, iconBitmap)!;
            rounded.CornerRadius = Dp(18);
            image.SetImageDrawable(rounded);
            image.SetScaleType(ImageView.ScaleType.CenterCrop!);
            card.AddView(image, new LinearLayout.LayoutParams(Dp(84), Dp(84)) { Gravity = GravityFlags.CenterHorizontal, BottomMargin = Dp(12) });
        }

        var title = Text(model.Title, 18, Sora, CText);
        title.Gravity = GravityFlags.Center;
        title.SetMaxLines(2);
        card.AddView(title, new LinearLayout.LayoutParams(Dp(300), ViewGroup.LayoutParams.WrapContent));

        if (model.Detail is { } detailText)
        {
            var detailView = Text(detailText, 12, Inter, CMuted);
            detailView.Gravity = GravityFlags.Center;
            card.AddView(detailView, new LinearLayout.LayoutParams(Dp(300), ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(4) });
        }

        _loadingStep = Text("", 14, InterMedium, CTextSoft);
        _loadingStep.Gravity = GravityFlags.Center;
        card.AddView(_loadingStep, new LinearLayout.LayoutParams(Dp(300), ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(12) });

        // the MAUI pages' ProgressBar style (Ui/Theme.cs): the accent on the palette's track
        _loadingBar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000 };
        _loadingBar.ProgressTintList = ColorStateList.ValueOf(CAccent);
        _loadingBar.IndeterminateTintList = ColorStateList.ValueOf(CAccent);
        _loadingBar.ProgressBackgroundTintList = ColorStateList.ValueOf(CTrack);
        card.AddView(_loadingBar, new LinearLayout.LayoutParams(Dp(280), Dp(10)) { TopMargin = Dp(10), Gravity = GravityFlags.CenterHorizontal });

        _loadingActivity = Text("", 12, Inter, CMuted);
        _loadingActivity.Gravity = GravityFlags.Center;
        card.AddView(_loadingActivity, new LinearLayout.LayoutParams(Dp(300), ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(8) });

        // the pause menu's secondary button: the surface with its outline, the accent outline under the focus
        var cancel = Text(LoadingScreen.CancelText, 14, InterMedium, CText);
        cancel.Gravity = GravityFlags.Center;
        cancel.SetPadding(Dp(22), Dp(10), Dp(22), Dp(10));
        cancel.Background = Focusable(CSurface, 16, CBorderStrong);
        MakeButton(cancel, CancelLoadingWait);
        _loadingCancel = cancel;
        card.AddView(cancel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { Gravity = GravityFlags.CenterHorizontal, TopMargin = Dp(12) });

        view.AddView(card, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));
        root.AddView(view, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        screen.Changed += UpdateLoadingScreen;
        BootProgress.Reported += OnBootStepReported;
        ShaderCacheLoad.Reported += OnShaderCacheLoadReported;
        CodePrecompileLog.Reported += OnCodePrecompileReported;
        UpdateLoadingScreen();
    }

    void RemoveLoadingScreen()
    {
        BootProgress.Reported -= OnBootStepReported;
        ShaderCacheLoad.Reported -= OnShaderCacheLoadReported;
        CodePrecompileLog.Reported -= OnCodePrecompileReported;
        ReleaseStartingCounters();
    }

    /// <summary>The start failed: the screen keeps the game's picture and shows the reason with the log's place (the
    /// error dialog over it says the same and goes back to the screens), as the desktop's loading window does.</summary>
    void FailLoadingScreen(string message) => _loadingScreen?.Fail(message, VitaSharp.Core.Util.Log.FilePath ?? System.IO.Path.Combine(AppServices.Data.Logs, "last.log"));

    // the events come on the thread that runs the step: the screen changes on the UI thread
    void OnBootStepReported(BootStep step) => RunOnUiThread(() => OnBootStep(step));

    void OnShaderCacheLoadReported(ShaderCacheLoadProgress progress) => RunOnUiThread(() => _loadingScreen?.OnShaderCache(progress));

    void OnCodePrecompileReported(CodePrecompileProgress progress) => RunOnUiThread(() => _loadingScreen?.OnCodePrecompile(progress));

    void OnBootStep(BootStep step)
    {
        if (_loadingScreen is not { } screen)
        {
            return;
        }

        if (step == BootStep.Ready && !screen.Starting && !screen.IsDone && !screen.IsFailed)
        {
            // the counters of the "waiting for input" detector run while the screen looks at them (InputWaitMonitor)
            InputWaitMonitor.Retain();
            _startingRetained = true;
            _startingClock = System.Diagnostics.Stopwatch.StartNew();
            screen.OnStep(step, StartingCounters());
            _loadingView?.PostDelayed(PollStarting, StartingPollMs);
            return;
        }

        screen.OnStep(step, default);
    }

    static ActivityCounters StartingCounters() => InputWaitMonitor.Counters(VitaSharp.Renderer.Vulkan.TranslatedShaders.Count);

    /// <summary>The game starts: its first frame ends the screen; until then, the time and what it does.</summary>
    void PollStarting()
    {
        if (_loadingScreen is not { } screen || !screen.Starting || screen.IsDone || screen.IsFailed)
        {
            ReleaseStartingCounters();
            return;
        }

        if (_session is { } session && session.Ended)
        {
            screen.End();
        }
        else
        {
            long frames = _session?.Frames ?? 0;
            screen.Sample(frames, StartingCounters(), _startingClock?.Elapsed.TotalSeconds ?? 0);
        }

        if (screen.IsDone || screen.IsFailed)
        {
            ReleaseStartingCounters();
            return;
        }

        _loadingView?.PostDelayed(PollStarting, StartingPollMs);
    }

    void ReleaseStartingCounters()
    {
        if (_startingRetained)
        {
            _startingRetained = false;
            InputWaitMonitor.Release();
        }
    }

    /// <summary>"Cancelar": the wait that runs stops; the game starts right away.</summary>
    void CancelLoadingWait()
    {
        switch (_loadingScreen?.Cancel())
        {
            case BootStep.ShaderCache:
                ShaderCacheLoad.Cancel();
                break;
            case BootStep.CodePrecompile:
                CodePrecompileLog.Cancel();
                break;
            default:
                break;
        }
    }

    void UpdateLoadingScreen()
    {
        if (_loadingScreen is not { } screen || _loadingView == null || _loadingStep == null || _loadingBar == null || _loadingCancel == null || _loadingActivity == null)
        {
            return;
        }

        _loadingView.Visibility = screen.IsDone ? ViewStates.Gone : ViewStates.Visible;
        UpdatePointerCapture(); // the game takes the controller's touch pad once the screen is gone
        _loadingStep.Text = screen.FailureLogText is { } log ? screen.StepText + "\n" + log : screen.StepText;
        _loadingBar.Visibility = screen.IsFailed ? ViewStates.Gone : ViewStates.Visible;
        _loadingBar.Indeterminate = screen.Fraction == null;
        _loadingBar.Progress = (int)((screen.Fraction ?? 0) * 1000);
        string? activity = screen.ActivityText;
        _loadingActivity.Text = activity ?? "";
        _loadingActivity.Visibility = activity == null ? ViewStates.Gone : ViewStates.Visible;
        _loadingCancel.Visibility = screen.CanCancel ? ViewStates.Visible : ViewStates.Gone;
    }
}
