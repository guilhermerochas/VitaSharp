using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;
using S = VitaSharp.Desktop.Launcher.Ui.Strings;

namespace VitaSharp.Tests;

/// <summary>
/// A launcher page built again in place after a click on it (a game's "Usar o global", a game picked in the trophies'
/// list, a game started from its page, the theme) stays where it was scrolled instead of jumping back to the top, and so
/// does the sidebar when a page is opened; opening another page still starts at the top. Avalonia's headless platform with a scratch data folder (never the user's).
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

    private LauncherSettings PrepareData(int games, bool trophies = false)
    {
        string data = Path.Combine(_root, "data");
        for (int i = 0; i < games; i++)
        {
            string id = $"PCSB{i:D5}";
            string game = Path.Combine(data, "fs", "ux0", "app", id);
            Directory.CreateDirectory(Path.Combine(game, "sce_sys"));
            File.WriteAllBytes(Path.Combine(game, "eboot.bin"), new byte[64]);
            DesktopLogicTests.WriteSfo(Path.Combine(game, "sce_sys", "param.sfo"), ("APP_VER", "01.00"), ("CATEGORY", "gd"), ("TITLE", $"Game {i:D2}"), ("TITLE_ID", id));
            if (trophies)
            {
                // a minimal trophy set (the texts only): the game is listed on the trophies' page
                string set = Path.Combine(game, "sce_sys", "trophy", $"NPWR{i:D5}_00");
                Directory.CreateDirectory(set);
                File.WriteAllBytes(Path.Combine(set, "TROPHY.TRP"), NpLocalTests.BuildTrp(("TROPCONF.SFM", NpLocalTests.Sfm("Conf", "x")),
                    ("TROP.SFM", NpLocalTests.Sfm($"Game {i:D2}", "First"))));
            }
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

    /// <summary>A game picked in the trophies' list (scrolled down) shows its trophies and the list stays where it was.
    /// Before: the page was built again with a new list at the top.</summary>
    [Fact]
    public void PickingAGameInTheTrophiesListKeepsTheListScrolled()
    {
        const int Games = 30;
        LauncherSettings settings = PrepareData(Games, trophies: true);
        MainWindow main = new(settings) { Width = 1280, Height = 700 };
        main.Show();
        try
        {
            Pump();
            main.Navigate(MainWindow.PageTrophies);
            Pump();
            ScrollViewer list = TrophyList(main, Games);
            double bottom = list.Extent.Height - list.Viewport.Height;
            Assert.True(bottom > 300, $"the trophies' list must scroll (extent {list.Extent.Height}, viewport {list.Viewport.Height})");
            list.Offset = new Vector(0, bottom / 2);
            Pump();
            double before = list.Offset.Y;

            // a game entirely in view near the middle of the list
            var rows = (StackPanel)list.Content!;
            Button pick = rows.Children.OfType<Button>().First(b => b.TranslatePoint(default, list) is { } top && top.Y > list.Viewport.Height / 3 && top.Y + b.Bounds.Height < list.Viewport.Height);
            int index = rows.Children.IndexOf(pick);
            pick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();

            ScrollViewer after = TrophyList(main, Games);
            Assert.NotSame(list, after);
            Assert.True(Math.Abs(after.Offset.Y - before) < 1, $"the trophies' list jumped from {before:0} to {after.Offset.Y:0} (extent {after.Extent.Height}, viewport {after.Viewport.Height})");
            Assert.True(((StackPanel)after.Content!).Children[index].TranslatePoint(default, after) is { Y: >= 0 } shown && shown.Y < after.Viewport.Height,
                "the game picked is no longer in view");
        }
        finally
        {
            main.Close();
        }
    }

    /// <summary>The sidebar built again when a page is opened (it marks the page shown) keeps its scroll position in a
    /// window too low for all of its items. Before: it went back to the top at every page.</summary>
    [Fact]
    public void OpeningAPageKeepsTheSidebarScrolled()
    {
        LauncherSettings settings = PrepareData(1);
        MainWindow main = new(settings) { Width = 1280, Height = 700 };
        main.Show();
        try
        {
            Pump();
            // the sidebar gets less height than its items need (as next to a running game and an install in progress)
            ScrollViewer sidebar = SidebarScroll(main);
            var host = (Control)sidebar.GetVisualParent()!.GetVisualParent()!;
            host.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            host.Height = 300;
            Pump();
            sidebar = SidebarScroll(main);
            double bottom = sidebar.Extent.Height - sidebar.Viewport.Height;
            Assert.True(bottom > 50, $"the sidebar must scroll (extent {sidebar.Extent.Height}, viewport {sidebar.Viewport.Height})");
            sidebar.Offset = new Vector(0, bottom);
            Pump();
            double before = sidebar.Offset.Y;

            main.Navigate(MainWindow.PageSettings);
            Pump();

            ScrollViewer after = SidebarScroll(main);
            Assert.NotSame(sidebar, after);
            Assert.True(Math.Abs(after.Offset.Y - before) < 1, $"the sidebar jumped from {before:0} to {after.Offset.Y:0} (extent {after.Extent.Height}, viewport {after.Viewport.Height})");
        }
        finally
        {
            main.Close();
        }
    }

    /// <summary>The install page with a long queue (failed installs): the x that removes one builds the page again and the
    /// page stays where it was. Before: back to the top at every change of the queue (also at every progress step).</summary>
    [Fact]
    public void RemovingAnInstallFromTheQueueKeepsThePageScrolled()
    {
        LauncherSettings settings = PrepareData(1);
        MainWindow main = new(settings) { Width = 1280, Height = 700 };
        main.Show();
        // the queue awaits on the UI thread, as in the app: without the UI context its steps would run on the pool
        SynchronizationContext? saved = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
        try
        {
            Pump();
            main.Navigate(MainWindow.PageInstall);
            for (int i = 0; i < 16; i++)
            {
                // a package that does not exist: the install fails at once and stays in the queue with its x
                main.EnqueueVpk(Path.Combine(_root, $"missing-{i:D2}.vpk"));
            }

            WaitFor(() => main.JobsForTests.All(j => j.State is JobState.Failed or JobState.Cancelled or JobState.Done), "the installs did not end");
            // the page is drawn again by a timer after the last change: wait for the rows it draws, not for a time
            WaitFor(() => ShowsFinishedQueue(main, 16), "the install page did not show the finished queue");
            ScrollViewer page = InstallScroll(main);
            double bottom = page.Extent.Height - page.Viewport.Height;
            Assert.True(bottom > 300, $"the install page must scroll (extent {page.Extent.Height}, viewport {page.Viewport.Height})");
            page.Offset = new Vector(0, bottom / 2);
            Pump();
            double before = page.Offset.Y;

            // the x of a queue entry entirely in view
            Button remove = page.GetVisualDescendants().OfType<Button>()
                .First(b => ToolTip.GetTip(b) as string == S.RemoveFromQueue && b.TranslatePoint(default, page) is { } top && top.Y > 0 && top.Y + b.Bounds.Height < page.Viewport.Height);
            int queued = main.JobsForTests.Count;
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitFor(() => !ReferenceEquals(InstallScroll(main), page), "the install page was not built again");

            Assert.Equal(queued - 1, main.JobsForTests.Count);
            ScrollViewer after = InstallScroll(main);
            double expected = Math.Min(before, after.Extent.Height - after.Viewport.Height);
            Assert.True(Math.Abs(after.Offset.Y - expected) < 1, $"the install page jumped from {before:0} to {after.Offset.Y:0} (extent {after.Extent.Height}, viewport {after.Viewport.Height})");
        }
        finally
        {
            main.Close();
            SynchronizationContext.SetSynchronizationContext(saved);
        }
    }

    /// <summary>The Vita system page built again in place (F5, the way back from the Vita system after adding songs or
    /// videos) stays where it was. Before: back to the top.</summary>
    [Fact]
    public void RefreshingTheSystemPageKeepsItScrolled()
    {
        LauncherSettings settings = PrepareData(1);
        MainWindow main = new(settings) { Width = 1280, Height = 620 };
        main.Show();
        try
        {
            Pump();
            main.Navigate(MainWindow.PageSystem);
            Pump();
            ScrollViewer page = main.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is StackPanel && s.GetVisualDescendants().OfType<TrophyImportPanel>().Any());
            double bottom = page.Extent.Height - page.Viewport.Height;
            Assert.True(bottom > 200, $"the system page must scroll (extent {page.Extent.Height}, viewport {page.Viewport.Height})");
            page.Offset = new Vector(0, bottom);
            Pump();
            double before = page.Offset.Y;

            main.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F5, Source = main });
            Pump();

            ScrollViewer after = main.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is StackPanel && s.GetVisualDescendants().OfType<TrophyImportPanel>().Any());
            Assert.NotSame(page, after);
            double expected = Math.Min(before, after.Extent.Height - after.Viewport.Height);
            Assert.True(Math.Abs(after.Offset.Y - expected) < 1, $"the system page jumped from {before:0} to {after.Offset.Y:0} (extent {after.Extent.Height}, viewport {after.Viewport.Height})");
        }
        finally
        {
            main.Close();
        }
    }

    /// <summary>The install page's scroller: the one around the queue's title.</summary>
    private static ScrollViewer InstallScroll(MainWindow main)
        => main.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == S.Queue));

    /// <summary>True when the install page shows <paramref name="count"/> entries, all of them ended.</summary>
    private static bool ShowsFinishedQueue(MainWindow main, int count)
    {
        ScrollViewer page = InstallScroll(main);
        int removable = page.GetVisualDescendants().OfType<Button>().Count(b => ToolTip.GetTip(b) as string == S.RemoveFromQueue);
        return removable == count && !page.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == S.Waiting);
    }

    /// <summary>Runs the UI thread until <paramref name="done"/> (the install queue works on the thread pool and redraws
    /// the page after a short delay); the limit only guards against a hang.</summary>
    private static void WaitFor(Func<bool> done, string what)
    {
        var guard = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && guard.Elapsed < TimeSpan.FromMinutes(2))
        {
            // without the app's loop a due timer (the queue's redraw) is only looked at after a job has run
            Dispatcher.UIThread.Post(static () => { }, DispatcherPriority.Background);
            Pump();
            Thread.Sleep(20);
        }

        Assert.True(done(), what);
        Pump();
    }

    /// <summary>The trophies' list of games: the scroller around a stack with one entry per game.</summary>
    private static ScrollViewer TrophyList(MainWindow main, int games)
        => main.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is StackPanel panel && panel.Children.Count == games);

    /// <summary>The sidebar's scroller: the one around the navigation items (six pages and a divider).</summary>
    private static ScrollViewer SidebarScroll(MainWindow main)
        => main.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is StackPanel panel && panel.Children.Count == 7
            && panel.Children.OfType<Button>().Count() == 6);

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
