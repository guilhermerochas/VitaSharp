using Silk.NET.SDL;
using VitaSharp.Desktop.Input;

namespace VitaSharp.Tests;

/// <summary>
/// CI (Linux, run 51485184772): SdlLightBarTests and LauncherNarrowWindowTests found the simulated controllers of an
/// earlier test ("Simulated With Light", "Simulated Without Light") in their own backend's list. SDL's joystick
/// subsystem is process wide and counts its users: a backend that stops quits it, but while another user still holds it
/// open the simulated controllers that backend attached stayed attached. A backend detaches its own simulated
/// controllers when it stops, whoever else keeps SDL open. Same code on Windows, Linux and macOS; one "SDL input" thread
/// at a time (the holder below is this test thread, which makes no SDL call while a backend runs).
/// </summary>
[Collection("launcher")]
public sealed class SdlVirtualPadLeakTests
{
    /// <summary>SDL_INIT_JOYSTICK | SDL_INIT_GAMECONTROLLER, the subsystems the backend opens.</summary>
    private const uint JoystickAndController = 0x200 | 0x2000;

    [Fact]
    public void ASimulatedControllerLeavesWithItsBackendWhileSdlStaysOpen()
    {
        // SDL2 is required, as for the other simulated-controller tests (README: SDL2 on Linux and macOS)
        var sdl = Sdl.GetApi();

        // another user of SDL's joystick subsystem in this process (another backend, a tool) keeps it open
        Assert.Equal(0, sdl.InitSubSystem(JoystickAndController));
        try
        {
            using (var first = new SdlGamepads(null))
            {
                Assert.True(first.Available, first.Error);
                Assert.NotNull(first.AttachVirtual("Simulated Left Behind"));
                first.Flush();
                Assert.Single(first.Devices);
            }

            using var second = new SdlGamepads(null);
            Assert.True(second.Available, second.Error);
            second.Flush();
            Assert.Empty(second.Devices);
        }
        finally
        {
            sdl.QuitSubSystem(JoystickAndController);
        }
    }
}
