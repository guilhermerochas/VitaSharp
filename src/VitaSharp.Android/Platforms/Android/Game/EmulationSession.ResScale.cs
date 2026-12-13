using System.Globalization;
using VitaSharp.Android.Services;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Localization;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Android.Game;

/// <summary>The pause menu's "Resolucao interna": the desktop's F1 (Desktop/GraphicsHotkeys.cs) on the phone.</summary>
public sealed partial class EmulationSession
{
    LiveResScale? _liveResScale;
    string? _resScaleTitle;

    LiveResScale LiveScale => _liveResScale ??= new LiveResScale(SettingsChoices.ResScaleOf(_renderer?.InternalScale ?? _rendererOptions.ResScale),
        SwapResScale, SaveResScale, OnResScaleRefused);

    /// <summary>The internal resolution now ("" = native, "0.75", "0.5", "2", "3" or "4"), or the one being applied.</summary>
    public string ResScaleValue => LiveScale.Value;

    /// <summary>Changes the game's internal resolution while it runs; saved for the title once in use, as
    /// <see cref="SetMsaa"/> saves its mode. Refused, it stays as it was and the player is told (CaptureStatus);
    /// <paramref name="settled"/> runs when the value shown is final.</summary>
    public void SetResScale(string value, Action settled)
    {
        LiveScale.Set(value).ContinueWith(_ => settled(), TaskScheduler.Default);
    }

    /// <summary>A task: the renderer replaced between two scenes by one of scale <paramref name="to"/>.</summary>
    string? SwapResScale(string from, string to)
    {
        float before = _rendererOptions.ResScale;
        lock (_surfaceLock)
        {
            // native is 1, not 0 (which leaves the choice to VITASHARP_RES_SCALE)
            _rendererOptions.ResScale = to.Length > 0 ? float.Parse(to, CultureInfo.InvariantCulture) : 1;
            if (_renderer == null)
            {
                return null; // the game has not started: its renderer is made with this scale
            }
        }

        string? title = _emu.Gpu.Backend?.TitleId;
        _resScaleTitle = title ?? _resScaleTitle;
        string change = $"Internal resolution {Factor(from)} -> {Factor(to)}";
        string? why = SaveStates.ReplaceBackendBetweenScenes(_emu, () =>
        {
            lock (_surfaceLock)
            {
                return _renderer = NewRenderer();
            }
        });
        if (why != null)
        {
            _rendererOptions.ResScale = before;
            Log.Warn($"{change} not applied: {why}");
            return why;
        }

        if (title == null && _resScaleTitle is { } reopened)
        {
            _emu.Gpu.Backend?.BeginTitle(reopened); // after a failed change there was no renderer to take the title's caches from
        }

        Log.Info($"{change} (menu) at guest frame {Display.FramesPresented}");
        return null;
    }

    static string Factor(string value) => (value.Length > 0 ? value : "1") + "x";

    void SaveResScale(string value)
    {
        try
        {
            var settings = GameSettings.Load(AppServices.Data.GameSettingsFile(_game.TitleId));
            settings.ResScale = value;
            AppServices.SaveGameSettings(_game.TitleId, settings);
        }
        catch (Exception e)
        {
            Log.Warn($"Internal resolution setting: {e.Message}");
        }
    }

    void OnResScaleRefused(string? why)
    {
        if (!_disposed)
        {
            CaptureStatus?.Invoke(why != null ? Loc.Format("GameResCannot", why) : Loc.Get("GameResFailed"));
        }
    }
}
