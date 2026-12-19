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
    /// <summary>The front-end's loop calls it. <paramref name="foreground"/> is the process in front (null = none), and
    /// while <paramref name="paused"/> every light has its own colour.</summary>
    public void Update(Emulator? foreground, bool paused)
    {
    }

    /// <summary>The F8 capture's line: the colour asked for each port and whether the port's controller has a light.</summary>
    public static string CaptureLine(Emulator emulator)
    {
        return "controller light bars: not sent";
    }
}
