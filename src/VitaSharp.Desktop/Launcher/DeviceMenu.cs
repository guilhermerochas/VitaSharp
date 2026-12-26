using Avalonia.Controls;
using Avalonia.Threading;
using VitaSharp.Desktop.Launcher.Ui;

namespace VitaSharp.Desktop.Launcher;

/// <summary>What a device menu offers now: its labels, the one chosen, and what picking one does.</summary>
internal sealed record DeviceChoices(IReadOnlyList<string> Labels, int Selected, Action<int> Pick);

/// <summary>
/// A dropdown whose items are devices (<see cref="DeviceList{T}"/>): while it is on screen it takes each new list when it
/// comes. Filling it is not a choice of the player's: nothing is picked or written by it. A menu that is open is left as
/// it is until it closes.
/// </summary>
internal sealed class DeviceMenu
{
    private readonly Func<DeviceChoices> _choices;
    private DeviceChoices _shown;
    private bool _filling;
    private bool _late;

    private DeviceMenu(Kit kit, Func<DeviceChoices> choices, double width)
    {
        _choices = choices;
        _shown = choices();
        Box = kit.Dropdown(_shown.Labels, _shown.Selected, index =>
        {
            if (!_filling)
            {
                _shown.Pick(index);
            }
        }, width);
        Box.DropDownClosed += (_, _) =>
        {
            if (_late)
            {
                // once the pick that closed it is done
                Dispatcher.UIThread.Post(Fill);
            }
        };
    }

    public ComboBox Box { get; }

    /// <param name="kit">The page's kit.</param>
    /// <param name="devices">The list the choices are made from.</param>
    /// <param name="choices">The choices as the list and the settings are when it is called.</param>
    /// <param name="width">The least width.</param>
    public static DeviceMenu Of<T>(Kit kit, DeviceList<T> devices, Func<DeviceChoices> choices, double width)
    {
        var menu = new DeviceMenu(kit, choices, width);
        // only while on screen: a page that left is not kept by a list still on its way
        menu.Box.AttachedToVisualTree += (_, _) =>
        {
            devices.Changed += menu.Fill;
            menu.Fill();
        };
        menu.Box.DetachedFromVisualTree += (_, _) => devices.Changed -= menu.Fill;
        return menu;
    }

    /// <summary>Shows the choices as they are now, with the setting's own selected.</summary>
    public void Fill()
    {
        _late = Box.IsDropDownOpen;
        if (_late)
        {
            return;
        }

        DeviceChoices now = _choices();
        _filling = true;
        try
        {
            if (!now.Labels.SequenceEqual(_shown.Labels))
            {
                Box.ItemsSource = now.Labels;
            }

            Box.SelectedIndex = now.Selected;
            _shown = now;
        }
        finally
        {
            _filling = false;
        }
    }
}
