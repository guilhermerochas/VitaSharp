using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using VitaSharp.Core.Kernel;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;

namespace VitaSharp.Android.Game;

/// <summary>
/// The system's power menu over the game (Core Kernel/SystemPowerMenu.cs: POWER held 2 s with a game booted without
/// the firmware's shell, where the system opens the menu the shell opens): "Cancel" and "Power Off" (red) side by side
/// at the center, the highlighted one outlined. The controller drives it through the system; a touch on a choice chooses it, as
/// the console's touch screen does on the shell's menu.
/// </summary>
public sealed partial class GameActivity
{
    private LinearLayout? _powerMenu;
    private readonly Dictionary<PowerMenuItem, TextView> _powerMenuRows = new();

    /// <summary>Adds the (hidden) power menu card to <paramref name="root"/>.</summary>
    private void AddPowerMenu(FrameLayout root)
    {
        _powerMenu = new LinearLayout(this) { Orientation = Orientation.Horizontal, Visibility = ViewStates.Gone };
        _powerMenu.SetPadding(Dp(12), Dp(12), Dp(12), Dp(12));
        var card = new GradientDrawable();
        card.SetColor(Color.ParseColor("#F01B1F27"));
        card.SetCornerRadius(Dp(12));
        _powerMenu.Background = card;
        foreach (PowerMenuItem item in new[] { PowerMenuItem.Cancel, PowerMenuItem.PowerOff })
        {
            var row = new TextView(this) { TextSize = 18, Gravity = GravityFlags.Center };
            row.SetTextColor(Color.ParseColor("#E8ECF2"));
            row.SetPadding(Dp(18), Dp(12), Dp(18), Dp(12));
            if (item == PowerMenuItem.PowerOff)
            {
                row.SetCompoundDrawablesWithIntrinsicBounds(global::Android.Resource.Drawable.IcLockPowerOff, 0, 0, 0);
            }

            PowerMenuItem chosen = item;
            row.Click += (_, _) => _session?.TouchPowerMenu(chosen);
            _powerMenuRows[item] = row;
            _powerMenu.AddView(row, new LinearLayout.LayoutParams(Dp(220), ViewGroup.LayoutParams.MatchParent) { LeftMargin = Dp(8), RightMargin = Dp(8) });
        }

        root.AddView(_powerMenu, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));
    }

    /// <summary>Shows, moves or hides the menu (UI thread).</summary>
    private void ShowPowerMenu(bool open, PowerMenuItem? selected)
    {
        if (_powerMenu == null)
        {
            return;
        }

        foreach ((PowerMenuItem item, TextView row) in _powerMenuRows)
        {
            var background = new GradientDrawable();
            background.SetColor(item == PowerMenuItem.PowerOff ? Color.ParseColor("#C62828") : Color.ParseColor("#2A303B"));
            background.SetCornerRadius(Dp(8));
            if (item == selected)
            {
                background.SetStroke(Dp(3), Color.ParseColor("#FFFFFF"));
            }

            row.Background = background;
            row.Text = _session?.PowerMenuText(item) ?? string.Empty; // the system's language, as the shell's menu
        }

        _powerMenu.Visibility = open ? ViewStates.Visible : ViewStates.Gone;
        if (open)
        {
            _powerMenu.BringToFront();
        }
    }
}
