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
/// The list at the left of the settings holds only sections of the settings: the Vita system has its own page, opened
/// from the main menu, not from that list. Avalonia's headless platform with a scratch data folder (never the user's).
/// </summary>
[Collection("launcher")]
public sealed class LauncherSettingsSectionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-sections-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly LanguageScope _language = new();

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        TempFolder.DeleteQuietly(_root);
        _language.Dispose();
    }

    private static void Pump()
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private MainWindow Launcher()
    {
        string data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "launcher.json"), "{ \"CheckUpdates\": false }");
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
        MainWindow main = new(LauncherSettings.Load()) { Width = 1280, Height = 800 };
        main.Show();
        Pump();
        return main;
    }

    [Fact]
    public void TheSettingsListHoldsOnlyTheSettingsSections()
    {
        MainWindow main = Launcher();
        try
        {
            main.Navigate(MainWindow.PageSettings);
            Pump();

            var layout = (Grid)main.SettingsPageForTests!.Content!;
            StackPanel list = layout.Children.OfType<DockPanel>().Single().Children.OfType<StackPanel>().Single();
            string?[] entries = list.Children.Select(entry => entry.GetVisualDescendants().OfType<TextBlock>().Single().Text).ToArray();

            string?[] expected =
            [
                S.SectionGeneral, S.SectionGraphics, S.Controls, S.SectionEmulation, S.SectionAudio, S.SectionNetwork, S.SectionAdvanced,
            ];
            Assert.Equal(expected, entries);
        }
        finally
        {
            main.Close();
        }
    }

    [Fact]
    public void TheMainMenuStillOpensTheVitaSystemPage()
    {
        MainWindow main = Launcher();
        try
        {
            main.Navigate(MainWindow.PageSettings);
            Pump();
            Assert.Empty(main.GetVisualDescendants().OfType<FirmwarePanel>());

            Button menu = main.GetVisualDescendants().OfType<Button>().First(
                button => button.Content is Border { Height: 42, Child: Grid row } && row.Children.OfType<TextBlock>().Any(text => text.Text == S.VitaSystem));
            menu.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();

            Assert.Single(main.GetVisualDescendants().OfType<FirmwarePanel>());
        }
        finally
        {
            main.Close();
        }
    }
}
