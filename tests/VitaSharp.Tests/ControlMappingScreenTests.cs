using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Input;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Tests;

/// <summary>
/// The button-mapping screen (Settings > Controls) on Avalonia's headless platform, with a scratch data folder (never
/// the user's): every control of the handheld can be picked on the picture of the console and in the list, the list
/// is driven by the keyboard and by a controller and picks the same binding as a click on the picture, the rear touch
/// area is the whole rear panel, and the F8 capture names the mapping in use.
/// </summary>
[Collection("launcher")]
public sealed class ControlMappingScreenTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-mapping-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string PrepareData()
    {
        string data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
        return data;
    }

    /// <summary>The controls a PS Vita handheld has: everything but the PS TV's DualShock extras (L2, R2, L3, R3), the
    /// virtual motion, the AR cards' host keys and the emulator's own hotkeys. A new physical control added to
    /// <see cref="VitaControl"/> lands here and must be drawn.</summary>
    private static IEnumerable<VitaControl> HandheldControls()
    {
        foreach (VitaControl control in VitaControls.All)
        {
            bool psTvOnly = control is VitaControl.L2 or VitaControl.R2 or VitaControl.L3 or VitaControl.R3;
            bool motion = control is >= VitaControl.TiltForward and <= VitaControl.MotionRecenter;
            bool arCards = control is >= VitaControl.ArZoomIn and <= VitaControl.ArPanel;
            if (!psTvOnly && !motion && !arCards && !VitaControls.IsHotkey(control))
            {
                yield return control;
            }
        }
    }

    /// <summary>The controls on the console's top edge, seen from the front and from the back alike.</summary>
    private static bool OnTopEdge(VitaControl control)
        => control is VitaControl.L or VitaControl.R or VitaControl.Power or VitaControl.VolumeUp or VitaControl.VolumeDown;

    /// <summary>
    /// (a) Every control of the handheld has a clickable region on the picture that selects that very control, and a
    /// row in the list. The top-edge buttons (L, R, POWER, volume) are on both faces. Before: POWER and the volume
    /// buttons had no region at all, and a stick answered only with its "up" direction.
    /// </summary>
    [Fact]
    public void EveryHandheldControlHasARegionOnThePictureAndARowInTheList()
    {
        string data = PrepareData();
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        var missing = new List<string>();
        foreach (VitaControl control in HandheldControls())
        {
            int faces = 0;
            foreach (VitaLayoutSide side in new[] { VitaLayoutSide.Front, VitaLayoutSide.Back })
            {
                if (VitaLayoutView.RegionCenter(control, side, psTv: false) is not { } point)
                {
                    continue;
                }

                (VitaControl Control, Point Normalised)? hit = VitaLayoutView.HitTest(point, side, psTv: false);
                if (hit?.Control == control)
                {
                    faces++;
                }
                else
                {
                    missing.Add($"{control} on the {side}: the click selects {hit?.Control.ToString() ?? "nothing"}");
                }
            }

            int expected = OnTopEdge(control) ? 2 : 1;
            if (faces < expected)
            {
                missing.Add($"{control}: clickable on {faces} face(s), expected {expected}");
            }

            if (!panel.ListedControls.Contains(control))
            {
                missing.Add($"{control}: no row in the list");
            }
        }

        Assert.True(missing.Count == 0, string.Join("\n", missing));
    }

    /// <summary>Neighbour of (a): the PS TV model makes the stick clicks clickable on the stick's centre; the handheld
    /// keeps the centre for the stick's directions (it has no stick click).</summary>
    [Fact]
    public void TheStickCentreIsTheStickClickOnlyOnThePsTv()
    {
        LauncherApp.SetupHeadless();
        Point? left = VitaLayoutView.RegionCenter(VitaControl.L3, VitaLayoutSide.Front, psTv: true);
        Point? right = VitaLayoutView.RegionCenter(VitaControl.R3, VitaLayoutSide.Front, psTv: true);
        Assert.NotNull(left);
        Assert.NotNull(right);
        Assert.Equal(VitaControl.L3, VitaLayoutView.HitTest(left.Value, VitaLayoutSide.Front, psTv: true)?.Control);
        Assert.Equal(VitaControl.R3, VitaLayoutView.HitTest(right.Value, VitaLayoutSide.Front, psTv: true)?.Control);
        VitaControl? handheld = VitaLayoutView.HitTest(left.Value, VitaLayoutSide.Front, psTv: false)?.Control;
        Assert.True(handheld is >= VitaControl.LStickUp and <= VitaControl.LStickRight, $"handheld centre: {handheld}");
        Assert.Null(VitaLayoutView.RegionCenter(VitaControl.L3, VitaLayoutSide.Front, psTv: false));
    }

    /// <summary>
    /// (b) The list driven by the keyboard (arrows, Enter) and by a controller (D-pad, South) and a click on the
    /// picture pick the same control and record into the same binding. Before: the arrows and the controller did not
    /// move through the list.
    /// </summary>
    [Theory]
    [InlineData(VitaControl.Circle, VitaLayoutSide.Front)]
    [InlineData(VitaControl.LStickDown, VitaLayoutSide.Front)]
    [InlineData(VitaControl.Power, VitaLayoutSide.Front)]
    [InlineData(VitaControl.TouchBack, VitaLayoutSide.Back)]
    public void TheListAndThePicturePickTheSameBinding(VitaControl control, VitaLayoutSide side)
    {
        string data = PrepareData();
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        var window = new Window { Content = panel, Width = 1280, Height = 800 };
        window.Show();
        try
        {
            Assert.True(panel.SelectDevice(ControllerProfile.KeyboardId));

            // the picture: a click on the control's region waits for its new key
            panel.Layout.Side = side;
            Point? region = VitaLayoutView.RegionCenter(control, side, psTv: false);
            Assert.True(region.HasValue, $"{control} is not drawn on the {side}");
            panel.Layout.ClickAt(region.Value);
            Assert.Equal(control, panel.SelectedControl);
            Assert.Equal(control, panel.ListeningControl);
            Press(window, Key.F7, PhysicalKey.F7);
            Assert.Null(panel.ListeningControl);
            Assert.Equal([InputBinding.OfKey("F7")], panel.KeyboardBindings(control));

            // the keyboard: arrows to the control's row, Enter waits for its new key
            Press(window, Key.Escape, PhysicalKey.Escape);
            for (int step = 0; step < VitaControls.Count && panel.SelectedControl != VitaControl.Up; step++)
            {
                Press(window, Key.Up, PhysicalKey.ArrowUp);
            }

            for (int step = 0; step < VitaControls.Count && panel.SelectedControl != control; step++)
            {
                Press(window, Key.Down, PhysicalKey.ArrowDown);
            }

            Assert.True(panel.SelectedControl == control, $"the arrow keys never reached {control} (selected: {panel.SelectedControl})");
            Press(window, Key.Enter, PhysicalKey.Enter);
            Assert.Equal(control, panel.ListeningControl);
            Press(window, Key.F8, PhysicalKey.F8);
            Assert.Null(panel.ListeningControl);
            Assert.Equal([InputBinding.OfKey("F8")], panel.KeyboardBindings(control));

            // a controller: the D-pad moves away and back, South waits for the new input, East cancels
            panel.PadNavigate(PadButton.DpadDown);
            Assert.NotEqual(control, panel.SelectedControl);
            panel.PadNavigate(PadButton.DpadUp);
            Assert.Equal(control, panel.SelectedControl);
            panel.PadNavigate(PadButton.South);
            Assert.Equal(control, panel.ListeningControl);
            panel.PadNavigate(PadButton.East);
            Assert.Null(panel.ListeningControl);
            Assert.Equal([InputBinding.OfKey("F8")], panel.KeyboardBindings(control));
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Neighbour of (b): pressing a controller's buttons to watch them light up never starts a recording; South
    /// records only while the D-pad is moving through the list.</summary>
    [Fact]
    public void TheControllersButtonsAloneDoNotStartARecording()
    {
        string data = PrepareData();
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        Assert.True(panel.SelectDevice(ControllerProfile.KeyboardId));
        panel.PadNavigate(PadButton.South);
        Assert.Null(panel.ListeningControl);
        panel.PadNavigate(PadButton.DpadDown);
        VitaControl? selected = panel.SelectedControl;
        panel.PadNavigate(PadButton.South);
        Assert.Equal(selected, panel.ListeningControl);
    }

    /// <summary>Neighbour of (b): the PS TV's extras do not record on the handheld model, and the touch areas and the
    /// top edge do not record on the PS TV.</summary>
    [Fact]
    public void ARowTheModelLacksDoesNotRecord()
    {
        string data = PrepareData();
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        var window = new Window { Content = panel, Width = 1280, Height = 800 };
        window.Show();
        try
        {
            Assert.True(panel.SelectDevice(ControllerProfile.KeyboardId));
            Assert.Contains(VitaControl.L2, panel.ListedControls);
            for (int step = 0; step < VitaControls.Count && panel.SelectedControl != VitaControl.L2; step++)
            {
                Press(window, Key.Down, PhysicalKey.ArrowDown);
            }

            Assert.Equal(VitaControl.L2, panel.SelectedControl);
            Press(window, Key.Enter, PhysicalKey.Enter);
            Assert.Null(panel.ListeningControl);

            panel.ChooseModel(true);
            Press(window, Key.Enter, PhysicalKey.Enter);
            Assert.Equal(VitaControl.L2, panel.ListeningControl);
            Press(window, Key.Escape, PhysicalKey.Escape);

            panel.Layout.ClickAt(VitaLayoutView.RegionCenter(VitaControl.Power, panel.Layout.Side, psTv: true)!.Value);
            Assert.Equal(VitaControl.Power, panel.SelectedControl);
            Assert.Null(panel.ListeningControl);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Neighbour of (b): Delete clears the selected row's binding in the chosen column, Escape while
    /// recording keeps the old one.</summary>
    [Fact]
    public void DeleteClearsTheSelectedBindingAndEscapeKeepsIt()
    {
        string data = PrepareData();
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        var window = new Window { Content = panel, Width = 1280, Height = 800 };
        window.Show();
        try
        {
            Assert.True(panel.SelectDevice(ControllerProfile.KeyboardId));
            panel.Layout.Side = VitaLayoutSide.Front;
            Point? square = VitaLayoutView.RegionCenter(VitaControl.Square, VitaLayoutSide.Front, psTv: false);
            Assert.True(square.HasValue, "Square is not drawn");
            panel.Layout.ClickAt(square.Value);
            Assert.Equal(VitaControl.Square, panel.ListeningControl);
            Press(window, Key.Escape, PhysicalKey.Escape);
            Assert.Null(panel.ListeningControl);
            Assert.Equal([InputBinding.OfKey("Z")], panel.KeyboardBindings(VitaControl.Square));

            Assert.Equal(VitaControl.Square, panel.SelectedControl);
            Press(window, Key.Delete, PhysicalKey.Delete);
            Assert.Empty(panel.KeyboardBindings(VitaControl.Square));
            Assert.Equal([InputBinding.OfKey("V")], panel.KeyboardBindings(VitaControl.Triangle));
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// (c) The rear touch area is the whole rear panel: a click on either finger grip selects TouchBack (the grips are
    /// relief on the panel, the real pad covers them). Before: the pad was a small rectangle and the grips were
    /// outside it.
    /// </summary>
    [Fact]
    public void AClickOnARearGripSelectsTheRearTouchPad()
    {
        LauncherApp.SetupHeadless();
        foreach (bool left in new[] { true, false })
        {
            Point grip = VitaLayoutView.RearGripCenter(left);
            (VitaControl Control, Point Normalised)? hit = VitaLayoutView.HitTest(grip, VitaLayoutSide.Back, psTv: false);
            Assert.True(hit?.Control == VitaControl.TouchBack, $"{(left ? "left" : "right")} grip selects {hit?.Control.ToString() ?? "nothing"}");
            Assert.InRange(hit!.Value.Normalised.X, 0, 1);
            Assert.InRange(hit.Value.Normalised.Y, 0, 1);
        }
    }

    /// <summary>Neighbour of (c): the rear touch point keeps the front's orientation (the pad is seen from the back,
    /// so its left half is the front's right half), as the touch point stored in the profile always had.</summary>
    [Fact]
    public void TheRearTouchPointIsInTheFrontsOrientation()
    {
        LauncherApp.SetupHeadless();
        Point leftOfBackView = VitaLayoutView.RearGripCenter(left: true);
        Point rightOfBackView = VitaLayoutView.RearGripCenter(left: false);
        (VitaControl Control, Point Normalised)? fromLeft = VitaLayoutView.HitTest(leftOfBackView, VitaLayoutSide.Back, psTv: false);
        (VitaControl Control, Point Normalised)? fromRight = VitaLayoutView.HitTest(rightOfBackView, VitaLayoutSide.Back, psTv: false);
        Assert.True(fromLeft?.Control == VitaControl.TouchBack && fromRight?.Control == VitaControl.TouchBack, "the grips are not on the rear touch pad");
        Assert.True(fromLeft!.Value.Normalised.X > 0.5 && fromRight!.Value.Normalised.X < 0.5,
            $"left of the back view {fromLeft.Value.Normalised.X:0.00}, right {fromRight.Value.Normalised.X:0.00}");
    }

    /// <summary>(d) The F8 capture's context.txt "input:" line names the mapping in use, the player's own binding
    /// included. Before: the desktop wrote no input line at all.</summary>
    [Fact]
    public void TheCaptureLineListsTheActiveMapping()
    {
        string data = PrepareData();
        var store = InputProfileStore.Load(HostInput.ConfigPath(data));
        ControllerProfile keyboard = DefaultMappings.Keyboard();
        keyboard.Set(VitaControl.Cross, InputBinding.OfKey("B"));
        store.Put(keyboard);
        store.Save();

        using var input = new HostInput(data, controllers: false);
        string line = input.CaptureLine();
        Assert.Contains("keyboard (saved)", line);
        Assert.Contains("Cross=key:B", line);
        Assert.Contains("Circle=key:C", line);
        Assert.DoesNotContain(data, line);
    }

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, PhysicalKey = physical, Source = window });
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = key, PhysicalKey = physical, Source = window });
    }
}
