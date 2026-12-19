using System.Globalization;
using System.Text;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;

namespace VitaSharp.Core.Host;

/// <summary>The light bars of the host's controllers (sceCtrlSetLightBar on a PS TV). A controller is named by a number
/// that stays its own while it is connected, whatever port it is on.</summary>
public interface IControllerLightBar
{
    /// <summary>The controller on <paramref name="port"/> (1-4) when it has a light, else -1.</summary>
    int ControllerWithLight(int port);

    /// <summary>Gives a controller's light a colour.</summary>
    void SetLightBar(int controller, byte red, byte green, byte blue);

    /// <summary>Gives a controller's light back the colour it has without a program asking for one.</summary>
    void RestoreLightBar(int controller);
}

/// <summary>
/// Shows the colours the program in front asked for on the host's controllers. As SceDs3 (FW 3.74) on a PS TV: each
/// process has its own colour for each port, shown on a DualShock 4 while the process is in front; without one the light
/// has the port's own colour. Only a change reaches a controller.
/// </summary>
public sealed class ControllerLightBars(IControllerLightBar host)
{
    private const int Ports = 4, None = -1;

    /// <summary>The controllers showing a colour a program asked for (None = free), and that colour (0xRRGGBB).</summary>
    private readonly int[] _controllers = [None, None, None, None];
    private readonly int[] _colours = new int[Ports];

    private Emulator? _foreground;
    private Ctrl? _ctrl;

    /// <summary>The front-end's loop calls it. <paramref name="foreground"/> is the process in front (null = none), and
    /// while <paramref name="paused"/> every light has its own colour.</summary>
    public void Update(Emulator? foreground, bool paused)
    {
        if (!ReferenceEquals(foreground, _foreground))
        {
            _foreground = foreground;
            _ctrl = foreground?.Options.Model == ConsoleModel.PsTv ? foreground.Hle.Modules.OfType<Ctrl>().FirstOrDefault() : null;
        }

        Span<int> controllers = stackalloc int[Ports];
        Span<int> colours = stackalloc int[Ports];
        for (int i = 0; i < Ports; i++)
        {
            colours[i] = paused ? None : _ctrl?.LightBarColour(i + 1) ?? None;
            controllers[i] = colours[i] == None ? None : host.ControllerWithLight(i + 1);
        }

        for (int i = 0; i < Ports; i++)
        {
            if (_controllers[i] != None && !controllers.Contains(_controllers[i]))
            {
                host.RestoreLightBar(_controllers[i]);
                _controllers[i] = None;
            }
        }

        for (int i = 0; i < Ports; i++)
        {
            if (controllers[i] != None)
            {
                Show(controllers[i], colours[i]);
            }
        }
    }

    private void Show(int controller, int colour)
    {
        int entry = Array.IndexOf(_controllers, controller);
        if (entry >= 0 && _colours[entry] == colour)
        {
            return;
        }

        if (entry < 0)
        {
            // at most four controllers are shown a colour, and the ones no longer shown were taken out before
            entry = Array.IndexOf(_controllers, None);
        }

        _controllers[entry] = controller;
        _colours[entry] = colour;
        host.SetLightBar(controller, (byte)(colour >> 16), (byte)(colour >> 8), (byte)colour);
    }

    /// <summary>The F8 capture's line: the colour asked for each port and whether the port's controller has a light.</summary>
    public static string CaptureLine(Emulator emulator)
    {
        if (emulator.Options.Model != ConsoleModel.PsTv)
        {
            return "controller light bars: none (handheld)";
        }

        Ctrl? ctrl = emulator.Hle.Modules.OfType<Ctrl>().FirstOrDefault();
        var line = new StringBuilder("controller light bars:");
        for (int port = 1; port <= Ports; port++)
        {
            int colour = ctrl?.LightBarColour(port) ?? None;
            bool light = emulator.Host.LightBar is { } bars && bars.ControllerWithLight(port) != None;
            line.Append(CultureInfo.InvariantCulture, $"{(port == 1 ? "" : ",")} port {port} ");
            if (colour == None)
            {
                line.Append("own colour");
            }
            else
            {
                line.Append(CultureInfo.InvariantCulture, $"{colour:x6}");
            }

            line.Append(light ? " (light)" : " (no light)");
        }

        return line.ToString();
    }
}
