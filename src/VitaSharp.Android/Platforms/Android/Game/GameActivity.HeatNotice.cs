using Android.Views;
using Android.Widget;
using VitaSharp.Android.Services;
using VitaSharp.Core.Localization;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Android.Game;

/// <summary>
/// The message of <see cref="HeatNotice"/> over the running game: a chip under the top row, gone after a few seconds. The
/// game goes on: it takes no focus and no touch (a button there would take the game's own touches); it says where the app's
/// settings turn it off. The view is made when the message is shown, so a game without it has none.
/// </summary>
public sealed partial class GameActivity
{
    const int HeatNoticeMs = 8000;

    // one for the activity: a reboot of the emulated system starts a new session and does not repeat the message
    readonly HeatNotice _heat = new();
    TextView? _heatView;

    void OnHeatNoticeDue() => RunOnUiThread(ShowHeatNotice);

    void ShowHeatNotice()
    {
        if (_root is not { } root || _heatView != null || IsFinishing)
        {
            return;
        }

        // the screens are another process: the player may have changed the settings there while the game was open
        AppServices.ReloadPrefs();
        if (!AppServices.Prefs.HeatNotice)
        {
            return;
        }

        TextView message = Chip(Loc.Get("MHeatMessage") + "\n" + Loc.Get("MHeatMessageOff"), 14);
        message.Gravity = GravityFlags.Center;
        _heatView = message;
        root.AddView(message, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top | GravityFlags.CenterHorizontal)
        {
            TopMargin = Dp(52)
        });
        message.PostDelayed(HideHeatNotice, HeatNoticeMs);
        // the next games stay quiet for a while (HeatNotice.Rested)
        AppServices.Prefs.HeatNoticeShownAt = DateTime.UtcNow;
        AppServices.SavePrefs();
    }

    void HideHeatNotice()
    {
        if (_heatView is { } view)
        {
            _heatView = null;
            _root?.RemoveView(view);
        }
    }
}
