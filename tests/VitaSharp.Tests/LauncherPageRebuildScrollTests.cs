using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;
using S = VitaSharp.Desktop.Launcher.Ui.Strings;

namespace VitaSharp.Tests;

/// <summary>
/// A launcher page built again in place after a click on it (a game's "Usar o global", a game started from its page,
/// the theme) stays where it was scrolled instead of jumping back to the top; opening another page still starts at the
/// top. Avalonia's headless platform with a scratch data folder (never the user's).
/// </summary>
[Collection("launcher")]
public sealed class LauncherPageRebuildScrollTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-pagescroll-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        TempFolder.DeleteQuietly(_root);
    }

    private static void Pump()
    {
        for (int i = 0; i < 6; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private LauncherSettings PrepareData(int games)
    {
        string data = Path.Combine(_root, "data");
        for (int i = 0; i < games; i++)
        {
            string id = $"PCSB{i:D5}";
            string game = Path.Combine(data, "fs", "ux0", "app", id);
            Directory.CreateDirectory(Path.Combine(game, "sce_sys"));
            File.WriteAllBytes(Path.Combine(game, "eboot.bin"), new byte[64]);
            DesktopLogicTests.WriteSfo(Path.Combine(game, "sce_sys", "param.sfo"), ("APP_VER", "01.00"), ("CATEGORY", "gd"), ("TITLE", $"Game {i:D2}"), ("TITLE_ID", id));
        }

        File.WriteAllText(Path.Combine(data, "launcher.json"), "{ \"CheckUpdates\": false }");
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
        var settings = LauncherSettings.Load();
        settings.View = LauncherSettings.ViewGrid;
        return settings;
    }

    /// <summary>"Usar o global" in the game's own settings (at the bottom of its page) builds the page again: the page
    /// stays at the bottom. Before: it went back to the top.</summary>
    [Fact]
    public void UseGlobalOnAGamePageKeepsThePageScrolled()
    {
        LauncherSettings settings = PrepareData(1);
        settings.Games["PCSB00000"] = new GameOptions { FrameRate = "60" };
        MainWindow main = new(settings) { Width = 1280, Height = 520 };
        main.Show();
        try
        {
            Pump();
            main.Navigate(MainWindow.PageGame, main.Games[0]);
            Pump();
            ScrollViewer scroll = main.PageScrollForTests!;
            double bottom = scroll.Extent.Height - scroll.Viewport.Height;
            Assert.True(bottom > 200, $"the game page must scroll (extent {scroll.Extent.Height}, viewport {scroll.Viewport.Height})");
            scroll.Offset = new Vector(0, bottom);
            Pump();
            double before = scroll.Offset.Y;

            Button useGlobal = main.GetVisualDescendants().OfType<Button>().First(b => b.Content is TextBlock { Text: var t } && t == S.UseGlobal);
            useGlobal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();

            Assert.False(settings.Games.ContainsKey("PCSB00000"));
            ScrollViewer after = main.PageScrollForTests!;
            Assert.NotSame(scroll, after);
            double expected = Math.Min(before, after.Extent.Height - after.Viewport.Height);
            Assert.True(Math.Abs(after.Offset.Y - expected) < 1, $"the page jumped from {before:0} to {after.Offset.Y:0} (extent {after.Extent.Height}, viewport {after.Viewport.Height})");
        }
        finally
        {
            main.Close();
        }
    }

    /// <summary>Neighbour: opening another page and coming back by the sidebar starts at the top, as before.</summary>
    [Fact]
    public void OpeningAnotherPageStillStartsAtTheTop()
    {
        LauncherSettings settings = PrepareData(48);
        MainWindow main = new(settings) { Width = 1440, Height = 900 };
        main.Show();
        try
        {
            Pump();
            main.PageScrollForTests!.Offset = new Vector(0, 600);
            Pump();
            main.Navigate(MainWindow.PageCaptures);
            Pump();
            main.Navigate(MainWindow.PageLibrary);
            Pump();
            Assert.Equal(0, main.PageScrollForTests!.Offset.Y);
        }
        finally
        {
            main.Close();
        }
    }
}
