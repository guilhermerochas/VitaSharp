using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Tests;

/// <summary>
/// The cover of a game card in the launcher's grid: the game's icon is drawn on top of every other layer of the cover,
/// so the dark shade that appears on mouse over (and the fade at the bottom of the cover) never lies over the icon and
/// cuts it. The icon sticks out of the cover by a few pixels, which is where the shade used to stop.
/// </summary>
[Collection("launcher")]
public sealed class LauncherCardIconTests : IDisposable
{
    private const double CoverHeight = 150;
    private const double IconSize = 64;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-cardicon-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly LanguageScope _language = new();

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        _language.Dispose();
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

    private static void Pump()
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private void AddGame(string data, string titleId, string title)
    {
        string game = Path.Combine(data, "fs", "ux0", "app", titleId);
        Directory.CreateDirectory(Path.Combine(game, "sce_sys"));
        File.WriteAllBytes(Path.Combine(game, "eboot.bin"), new byte[64]);
        DesktopLogicTests.WriteSfo(Path.Combine(game, "sce_sys", "param.sfo"), ("APP_VER", "01.00"), ("CATEGORY", "gd"),
            ("TITLE", title), ("TITLE_ID", titleId));
    }

    [Fact]
    public void TheIconOfEveryCardIsTheTopLayerOfItsCover()
    {
        string data = Path.Combine(_root, "data");
        AddGame(data, "PCSB00123", "First Game");
        AddGame(data, "PCSB00124", "Second Game");
        File.WriteAllText(Path.Combine(data, "launcher.json"), "{ \"CheckUpdates\": false }");
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();

        var settings = LauncherSettings.Load();
        settings.RecreatedHome = true;
        settings.View = LauncherSettings.ViewGrid;
        MainWindow main = new(settings) { Width = 1300, Height = 760 };
        main.Show();
        try
        {
            Pump();
            List<Grid> covers = main.GetVisualDescendants().OfType<Grid>().Where(grid => grid.Height == CoverHeight).ToList();
            Assert.Equal(2, covers.Count);
            foreach (Grid cover in covers)
            {
                Control top = cover.Children[^1];
                Assert.True(top is Border { Width: IconSize, Height: IconSize }, $"top layer of the cover is {top.GetType().Name}, not the icon");
                Assert.Contains(cover.Children, layer => layer is Border { IsVisible: false }); // the mouse-over shade is still there
            }
        }
        finally
        {
            main.Close();
        }
    }

    [Fact]
    public void TheCoverKeepsItsOtherLayers()
    {
        string data = Path.Combine(_root, "data");
        AddGame(data, "PCSB00123", "First Game");
        File.WriteAllText(Path.Combine(data, "launcher.json"), "{ \"CheckUpdates\": false }");
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();

        var settings = LauncherSettings.Load();
        settings.RecreatedHome = true;
        settings.View = LauncherSettings.ViewGrid;
        MainWindow main = new(settings) { Width = 1300, Height = 760 };
        main.Show();
        try
        {
            Pump();
            Grid cover = main.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Height == CoverHeight);
            // picture, fade, icon, region badge, mouse-over shade: five layers, the same ones as before
            Assert.Equal(5, cover.Children.Count);
            Assert.Equal(1, cover.Children.Count(layer => layer is Border { Width: IconSize }));
        }
        finally
        {
            main.Close();
        }
    }
}
