using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VitaSharp.Core.Input;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Input;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Tests;

/// <summary>
/// The button-mapping screen (Settings > Controls) keeps the list where the user left it: a click on a row to map it,
/// the key that ends the recording, Escape and "Clear selected" rebuild the rows, and the list (and, in the narrow
/// layout, the screen around it) must not jump back to the top. Before: every click sent the list to the top.
/// Headless, with a scratch data folder (never the user's).
/// </summary>
[Collection("launcher")]
public sealed class ControllerSettingsScrollTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-mapscroll-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly string? _savedLanguage = Environment.GetEnvironmentVariable(EnvVars.Language);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        Loc.SetLanguage(_savedLanguage);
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

    private string PrepareData(string language)
    {
        // the rows' heights follow the language's texts: both are checked
        Loc.SetLanguage(language);
        string data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
        return data;
    }

    /// <summary>Wide window: the list has its own scroll bar beside the console.</summary>
    [Theory]
    [InlineData(Loc.Portuguese)]
    [InlineData(Loc.English)]
    public void MappingFromTheListKeepsTheListScrolledInTheWideLayout(string language)
    {
        string data = PrepareData(language);
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        var window = new Window { Content = panel, Width = 1280, Height = 800 };
        window.Show();
        try
        {
            Assert.True(panel.SelectDevice(ControllerProfile.KeyboardId));
            Settle(window);
            ScrollViewer list = ListScroll(panel);
            CheckClicksKeepScroll(window, panel, list, outer: null);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Narrow window: the list sits under the console inside the screen's own scroll bar; neither of the two
    /// may move.</summary>
    [Theory]
    [InlineData(Loc.Portuguese)]
    [InlineData(Loc.English)]
    public void MappingFromTheListKeepsBothScrollsInTheNarrowLayout(string language)
    {
        string data = PrepareData(language);
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        var window = new Window { Content = panel, Width = 700, Height = 700 };
        window.Show();
        try
        {
            Assert.True(panel.SelectDevice(ControllerProfile.KeyboardId));
            Settle(window);
            ScrollViewer list = ListScroll(panel);
            ScrollViewer body = panel.GetVisualDescendants().OfType<ScrollViewer>().First(s => !ReferenceEquals(s, list) && s.IsVisualAncestorOf(list));

            // the screen scrolled down to the list
            Point listTop = list.TranslatePoint(default, body.Content as Visual ?? body)!.Value;
            body.Offset = new Vector(0, Math.Min(listTop.Y, body.Extent.Height - body.Viewport.Height));
            Settle(window);
            Assert.True(body.Offset.Y > 50, $"the screen did not scroll (offset {body.Offset.Y}, extent {body.Extent.Height}, viewport {body.Viewport.Height})");
            CheckClicksKeepScroll(window, panel, list, body);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Neighbour: the arrow keys still bring the selected row into view when it leaves the list's view (the
    /// last row, the emulator hotkeys, from the top of the list).</summary>
    [Theory]
    [InlineData(Loc.Portuguese)]
    [InlineData(Loc.English)]
    public void TheArrowKeysStillBringTheSelectedRowIntoView(string language)
    {
        string data = PrepareData(language);
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        var window = new Window { Content = panel, Width = 1280, Height = 800 };
        window.Show();
        try
        {
            Assert.True(panel.SelectDevice(ControllerProfile.KeyboardId));
            Settle(window);
            ScrollViewer list = ListScroll(panel);
            Assert.Equal(0, list.Offset.Y);
            for (int step = 0; step < VitaControls.Count; step++)
            {
                Press(window, Key.Down, PhysicalKey.ArrowDown);
                Settle(window);
            }

            var rows = (StackPanel)list.Content!;
            Control last = rows.Children[^1];
            Assert.True(list.Offset.Y > 100, $"the list did not follow the selection (offset {list.Offset.Y})");
            Assert.True(last.Bounds.Bottom <= list.Offset.Y + list.Viewport.Height + 1, $"the last row ({last.Bounds}) is below the view ({list.Offset.Y:0} + {list.Viewport.Height:0})");

            for (int step = 0; step < VitaControls.Count; step++)
            {
                Press(window, Key.Up, PhysicalKey.ArrowUp);
                Settle(window);
            }

            Assert.True(list.Offset.Y < 50, $"back at the first row the list stayed at {list.Offset.Y:0}");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Scrolls the list to the middle, then clicks a row that is entirely in view (so bringing it into view
    /// moves nothing), records a key, clicks again and cancels with Escape, and clears the row: after each step the
    /// list (and the screen) stay where they were.</summary>
    private static void CheckClicksKeepScroll(Window window, ControllerSettingsPanel panel, ScrollViewer list, ScrollViewer? outer)
    {
        list.Offset = new Vector(0, (list.Extent.Height - list.Viewport.Height) / 2);
        Settle(window);
        double listOffset = list.Offset.Y;
        double outerOffset = outer?.Offset.Y ?? 0;
        Assert.True(listOffset > 100, $"the list did not scroll (offset {listOffset}, extent {list.Extent.Height}, viewport {list.Viewport.Height})");

        void AssertKept(string step)
        {
            Settle(window);
            Assert.True(Math.Abs(list.Offset.Y - listOffset) < 1, $"{step}: the list jumped from {listOffset:0} to {list.Offset.Y:0}");
            if (outer != null)
            {
                Assert.True(Math.Abs(outer.Offset.Y - outerOffset) < 1, $"{step}: the screen jumped from {outerOffset:0} to {outer.Offset.Y:0}");
            }
        }

        Point click = VisibleRowPoint(window, list, outer);
        Click(window, click);
        VitaControl? control = panel.ListeningControl;
        Assert.True(control != null, $"the click at {click} did not start a recording (selected: {panel.SelectedControl}, hit: {HitPath(window, click)})");
        AssertKept("click on a row to map it");

        Press(window, Key.F7, PhysicalKey.F7);
        Assert.Null(panel.ListeningControl);
        Assert.Equal([InputBinding.OfKey("F7")], panel.KeyboardBindings(control.Value));
        AssertKept("the key that ends the recording");

        click = VisibleRowPoint(window, list, outer);
        Click(window, click);
        Assert.True(panel.ListeningControl != null, $"the second click at {click} did not start a recording (hit: {HitPath(window, click)})");
        AssertKept("second click on a row");
        Press(window, Key.Escape, PhysicalKey.Escape);
        Assert.Null(panel.ListeningControl);
        AssertKept("Escape cancels the recording");

        Button clear = panel.GetVisualDescendants().OfType<Button>().First(b => b.Content is string s && s == Loc.Get("CsClearSelected"));
        clear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        AssertKept("Clear selected");
    }

    /// <summary>The list's scroll bar: the one around the rows (far more children than anything else).</summary>
    private static ScrollViewer ListScroll(ControllerSettingsPanel panel)
        => panel.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is StackPanel { Children.Count: > 40 });

    /// <summary>The window point of the name of a row that is entirely inside the list's view (and inside the
    /// screen's view around it, <paramref name="outer"/>), near the middle of what is visible.</summary>
    private static Point VisibleRowPoint(Window window, ScrollViewer list, ScrollViewer? outer)
    {
        var rows = (StackPanel)list.Content!;
        double top = list.Offset.Y;
        double bottom = top + list.Viewport.Height;
        if (outer != null)
        {
            // the part of the list's view that the screen's own scroller shows
            double listInOuter = list.TranslatePoint(default, outer)!.Value.Y;
            top = Math.Max(top, list.Offset.Y - listInOuter);
            bottom = Math.Min(bottom, list.Offset.Y - listInOuter + outer.Viewport.Height);
        }

        double middle = (top + bottom) / 2;
        Control? best = null;
        double bestDistance = double.MaxValue;
        foreach (Control row in rows.Children)
        {
            if (row is not Border || row.Bounds.Top < top + 4 || row.Bounds.Bottom > bottom - 4)
            {
                continue;
            }

            double distance = Math.Abs(row.Bounds.Center.Y - middle);
            if (distance < bestDistance)
            {
                best = row;
                bestDistance = distance;
            }
        }

        Assert.True(best != null, $"no row entirely in view between {top:0} and {bottom:0}");

        // the name of the control (after its 24 px icon): a click on the row waits for a new key in the selected column;
        // a click on a binding could hit the x that removes it
        Point local = new(Math.Min(60, best.Bounds.Width * 0.2), best.Bounds.Height / 2);
        return best.TranslatePoint(local, window)!.Value;
    }

    /// <summary>A left click; a button left pressed by an earlier window of the test run is released first.</summary>
    private static void Click(Window window, Point point)
    {
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    /// <summary>What a click at <paramref name="point"/> reaches, from the element hit up to the panel (for the failure
    /// message).</summary>
    private static string HitPath(Window window, Point point)
    {
        var names = new List<string>();
        for (Visual? visual = window.InputHitTest(point) as Visual; visual != null && names.Count < 8; visual = visual.GetVisualParent())
        {
            names.Add(visual.GetType().Name);
        }

        return names.Count == 0 ? "nothing" : string.Join(" < ", names);
    }

    private static void Settle(Window window)
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, PhysicalKey = physical, Source = window });
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = key, PhysicalKey = physical, Source = window });
    }
}
