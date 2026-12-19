using System.Collections.Concurrent;
using VitaSharp.Core.Host;
using VitaSharp.Desktop.Input;

namespace VitaSharp.Tests;

/// <summary>The light bar of a controller through SDL, on controllers SDL simulates (TestDataIsolation: no controller
/// of the computer is opened): a light is found, takes a colour, and has its player's colour again when asked and when the game closes; a
/// controller without a light is left alone, with no error.</summary>
[Collection("launcher")]
public sealed class SdlLightBarTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-light-" + Guid.NewGuid().ToString("N"));
    private readonly SdlGamepads _pads;

    public SdlLightBarTests()
    {
        Directory.CreateDirectory(_root);
        _pads = new SdlGamepads(null);
    }

    public void Dispose()
    {
        _pads.Dispose();
        TempFolder.DeleteQuietly(_root);
    }

    [Fact]
    public void AControllersLightTakesTheColourAndGetsItsOwnBack()
    {
        var colours = new ConcurrentQueue<(byte Red, byte Green, byte Blue)>();
        Assert.NotNull(_pads.AttachVirtual("Simulated With Light", light: (red, green, blue) => colours.Enqueue((red, green, blue))));
        _pads.Flush();
        using var input = new HostInput(_root, controllers: true, pads: _pads);
        IControllerLightBar lights = input;
        int controller = lights.ControllerWithLight(1);
        Assert.NotEqual(-1, controller);
        Assert.Equal(-1, lights.ControllerWithLight(2));

        colours.Clear();
        lights.RestoreLightBar(controller); // nothing was changed yet
        _pads.Flush();
        Assert.Empty(colours);

        lights.SetLightBar(controller, 0xFF, 0x80, 0x10);
        lights.RestoreLightBar(controller);
        lights.SetLightBar(controller, 1, 2, 0x30);
        _pads.Flush();
        (byte Red, byte Green, byte Blue)[] seen = [.. colours];
        Assert.Equal(3, seen.Length);
        Assert.Equal(((byte)0xFF, (byte)0x80, (byte)0x10), seen[0]);
        Assert.Contains(seen[1], SdlGamepads.PlayerLights);
        Assert.Equal(((byte)1, (byte)2, (byte)0x30), seen[2]);

        colours.Clear();
        _pads.Dispose(); // the game closes
        Assert.Equal([seen[1]], colours.ToArray());
    }

    [Fact]
    public void AControllerWithoutALightIsLeftAlone()
    {
        Assert.NotNull(_pads.AttachVirtual("Simulated Without Light"));
        _pads.Flush();
        using var input = new HostInput(_root, controllers: true, pads: _pads);
        Assert.Single(_pads.Devices);
        Assert.Equal(-1, ((IControllerLightBar)input).ControllerWithLight(1));

        int controller = _pads.Devices[0].InstanceId;
        _pads.SetLight(controller, 1, 2, 3);
        _pads.RestoreLight(controller);
        _pads.Flush();
        Assert.True(_pads.TryGetState(controller, new VitaSharp.Core.Input.PadSnapshot()));
    }
}
