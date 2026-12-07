using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Diagnostics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;
using S = VitaSharp.Desktop.Launcher.Ui.Strings;

namespace VitaSharp.Tests;

/// <summary>
/// A game's page in the launcher: "Desinstalar" is a button of its own at the top (it was the only item of a "..."
/// menu), with the same confirmation; and the page's "GPU" dropdown is there. Avalonia's headless platform with a
/// scratch data folder (never the user's); the confirmation is answered by the test.
/// </summary>
[Collection("launcher")]
public sealed class LauncherGamePageUninstallTests : IDisposable
{
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromMinutes(5);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-uninstallbtn-" + Guid.NewGuid().ToString("N"));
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

    private static void Pump()
    {
        for (int i = 0; i < 6; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private LauncherSettings PrepareData()
    {
        string data = Path.Combine(_root, "data");
        string game = Path.Combine(data, "fs", "ux0", "app", "PCSB00000");
        Directory.CreateDirectory(Path.Combine(game, "sce_sys"));
        File.WriteAllBytes(Path.Combine(game, "eboot.bin"), new byte[64]);
        DesktopLogicTests.WriteSfo(Path.Combine(game, "sce_sys", "param.sfo"), ("APP_VER", "01.00"), ("CATEGORY", "gd"), ("TITLE", "Game 00"), ("TITLE_ID", "PCSB00000"));
        File.WriteAllText(Path.Combine(data, "launcher.json"), "{ \"CheckUpdates\": false }");
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
        // the page's GPU dropdown lists these instead of this PC's devices
        LauncherGpuDevices.SetForTests([new GpuDeviceSummary("Test GPU", GpuDeviceKind.Discrete, GpuDeviceSummary.Vulkan13)]);
        return LauncherSettings.Load();
    }

    /// <summary>The buttons on the page whose text is <paramref name="text"/>.</summary>
    private static List<Button> ButtonsWithText(Window main, string text) =>
        main.GetVisualDescendants().OfType<Button>()
            .Where(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text))
            .ToList();

    [Fact]
    public void Uninstall_is_a_button_of_its_own_on_the_game_page_and_asks_before_removing_the_game()
    {
        LauncherSettings settings = PrepareData();
        MainWindow main = new(settings) { Width = 1440, Height = 900 };
        main.Show();
        try
        {
            Pump();
            GameEntry game = main.Games.Single();
            main.Navigate(MainWindow.PageGame, game);
            Pump();

            Button uninstall = Assert.Single(ButtonsWithText(main, S.Uninstall));
            Assert.True(uninstall.IsEnabled);
            Assert.Null(uninstall.Flyout);
            Assert.True(uninstall.IsEffectivelyVisible);
            // the page's "GPU" row is there too
            Assert.Contains(main.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == S.GpuDevice);

            // "no" in the confirmation keeps the game
            var asked = new List<string>();
            main.ConfirmForTests = message =>
            {
                asked.Add(message);
                return false;
            };
            uninstall.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Assert.Single(asked);
            Assert.Contains(main.Games, g => g.TitleId == game.TitleId);

            // "yes" removes it
            main.ConfirmForTests = message =>
            {
                asked.Add(message);
                return true;
            };
            // the uninstall awaits a deletion on the thread pool: its continuations come back to the UI thread through
            // Avalonia's context (as in ListDeleteKeepsPositionTests); the limit only guards against a hang
            SynchronizationContext? saved = SynchronizationContext.Current;
            AvaloniaSynchronizationContext.InstallIfNeeded();
            try
            {
                uninstall.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var guard = Stopwatch.StartNew();
                while (main.Games.Any(g => g.TitleId == game.TitleId) && guard.Elapsed < s_hangGuard)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(5);
                }
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(saved);
            }

            Assert.Equal(2, asked.Count);
            Assert.DoesNotContain(main.Games, g => g.TitleId == game.TitleId);
        }
        finally
        {
            main.Close();
        }
    }
}
