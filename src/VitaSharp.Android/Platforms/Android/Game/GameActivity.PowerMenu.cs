using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using VitaSharp.Core.Kernel;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;

namespace VitaSharp.Android.Game;

/// <summary>
/// The system's power menu over the game (Core Kernel/SystemPowerMenu.cs: POWER held 2 s with a game booted without
/// the firmware's shell, where the system opens the menu the shell opens): "Standby" and "Power Off" in a card at the
/// center, the highlighted one marked. The controller drives it through the system; a touch on a choice chooses it, as
/// the console's touch screen does on the shell's menu.
/// </summary>
public sealed partial class GameActivity
{
    private LinearLayout? _powerMenu;
    private readonly Dictionary<PowerMenuItem, TextView> _powerMenuRows = new();

    /// <summary>Adds the (hidden) power menu card to <paramref name="root"/>.</summary>
    private void AddPowerMenu(FrameLayout root)
    {
        _powerMenu = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        _powerMenu.SetPadding(Dp(12), Dp(12), Dp(12), Dp(12));
        var card = new GradientDrawable();
        card.SetColor(Color.ParseColor("#F01B1F27"));
        card.SetCornerRadius(Dp(12));
        _powerMenu.Background = card;
        foreach (PowerMenuItem item in new[] { PowerMenuItem.Standby, PowerMenuItem.PowerOff })
        {
            var row = new TextView(this) { TextSize = 18 };
            row.SetTextColor(Color.ParseColor("#E8ECF2"));
            row.SetPadding(Dp(18), Dp(12), Dp(18), Dp(12));
            PowerMenuItem chosen = item;
            row.Click += (_, _) => _session?.TouchPowerMenu(chosen);
            _powerMenuRows[item] = row;
            _powerMenu.AddView(row, new LinearLayout.LayoutParams(Dp(260), ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(4) });
        }

        root.AddView(_powerMenu, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));
    }

    /// <summary>Shows, moves or hides the menu (UI thread).</summary>
    private void ShowPowerMenu(bool open, PowerMenuItem selected)
    {
        if (_powerMenu == null)
        {
            return;
        }

        foreach ((PowerMenuItem item, TextView row) in _powerMenuRows)
        {
            var background = new GradientDrawable();
            background.SetColor(item == selected ? Color.ParseColor("#3D8BFD") : Color.ParseColor("#2A303B"));
            background.SetCornerRadius(Dp(8));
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
