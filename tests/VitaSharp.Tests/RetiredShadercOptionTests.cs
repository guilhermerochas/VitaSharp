using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Desktop.Launcher.Ui;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Tests;

/// <summary>
/// "Fast shader compilation" chose how shaderc compiled; nothing is compiled any more. The option is on no screen and the
/// launcher does not pass it, while a command line with <c>--shaderc-opt</c>, an environment with the compiler's two keys
/// and the settings files that have it still work, with every other setting kept.
/// </summary>
[Collection(LauncherCollection.Name)]
public sealed partial class RetiredShadercOptionTests : IDisposable
{
    private const string OldKey = "FastShaderCompile";

    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-shadercopt-").FullName;
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly SynchronizationContext? _savedContext = SynchronizationContext.Current;
    private readonly LanguageScope _language = new();

    public void Dispose()
    {
        SynchronizationContext.SetSynchronizationContext(_savedContext);
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        _language.Dispose();
        TempFolder.DeleteQuietly(_root);
    }

    /// <summary>The game starts and the renderer uses the modules it uses without the option, which nothing reads.</summary>
    [SoftwareVulkanTheory]
    [InlineData("--shaderc-opt=perf")]
    [InlineData("--shaderc-opt=zero")]
    [InlineData("--shaderc-opt=anything")]
    public void TheOldShadercOptionIsAcceptedAndIgnored(string option)
    {
        string output = RunGame(option);
        Assert.Equal("Zero", BuiltinLevel().Match(output).Groups[1].Value);
        Assert.DoesNotContain("has no effect", output, StringComparison.Ordinal);
    }

    /// <summary>The keys of an old script or config/env.txt: the same.</summary>
    [SoftwareVulkanFact]
    public void TheOldKeysOfTheCompilerAreAcceptedAndIgnored()
    {
        string output = RunGame(new Dictionary<string, string> { ["VITASHARP_SHADERC_OPT"] = "perf", ["VITASHARP_SHADERC_WARM"] = "0" });
        Assert.Equal("Zero", BuiltinLevel().Match(output).Groups[1].Value);
        Assert.DoesNotContain("has no effect", output, StringComparison.Ordinal);
    }

    /// <summary>Without the option: the same modules, and no line about it.</summary>
    [SoftwareVulkanFact]
    public void ARunWithoutTheOptionUsesTheSameModules()
    {
        string output = RunGame();
        Assert.Equal("Zero", BuiltinLevel().Match(output).Groups[1].Value);
        Assert.DoesNotContain("--shaderc-opt", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOldLauncherFileLosesOnlyTheOption(bool fast)
    {
        Environment.SetEnvironmentVariable(EnvVars.Data, _root);
        string path = Path.Combine(_root, "launcher.json");
        var settings = new LauncherSettings
        {
            Scale = 2,
            VSync = false,
            CpuMhz = 444,
            ResScale = 3,
            BackgroundShaderCompile = false,
            LoadShaderCacheBeforePlaying = false,
            PrecompileCode = false,
            TrophySound = false,
            Language = "en",
        };
        settings.Games["PCSB00001"] = new GameOptions { ResScale = 1, FrameRate = "60", PrecompileCode = true };
        settings.Save();
        string expected = AddOldKey(path, fast);

        LauncherSettings loaded = settings;
        List<string> warnings = LogCapture.Warnings(() => loaded = LauncherSettings.Load());

        // only a file that asked for the slower compilation asked for something that does not happen any more
        Assert.Equal(!fast, warnings.Exists(line => line.Contains(OldKey, StringComparison.Ordinal)));
        Assert.DoesNotContain(loaded.RunOptions("PCSB00001"), option => option.StartsWith("--shaderc-opt", StringComparison.Ordinal));
        Assert.Equal(settings.RunOptions("PCSB00001"), loaded.RunOptions("PCSB00001"));
        loaded.Save();
        Assert.Equal(expected, File.ReadAllText(path));
        Assert.DoesNotContain(OldKey, expected, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOldAndroidFileLosesOnlyTheOption(bool fast)
    {
        string path = Path.Combine(_root, "app.json");
        new AppPreferences
        {
            VSync = false,
            CpuMhz = 444,
            ResScale = "0.75",
            BackgroundShaderCompile = false,
            LoadShaderCacheBeforePlaying = false,
            PrecompileCode = false,
            OnScreenOpacity = 0.25f,
            Language = "en",
        }.Save(path);
        string expected = AddOldKey(path, fast);

        var loaded = new AppPreferences();
        List<string> warnings = LogCapture.Warnings(() => loaded = AppPreferences.Load(path));

        Assert.Equal(!fast, warnings.Exists(line => line.Contains(OldKey, StringComparison.Ordinal)));
        loaded.Save(path);
        Assert.Equal(expected, File.ReadAllText(path));
        Assert.DoesNotContain(OldKey, expected, StringComparison.Ordinal);
    }

    /// <summary>The launcher's settings without the row, its neighbours in their order.</summary>
    [Theory]
    [InlineData(Loc.English, "Fast shader compilation")]
    [InlineData(Loc.Portuguese, "Compila\u00E7\u00E3o r\u00E1pida de shaders")]
    public void TheLauncherDoesNotShowTheOption(string language, string label)
    {
        Environment.SetEnvironmentVariable(EnvVars.Data, _root);
        LauncherApp.SetupHeadless();
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
        Loc.SetLanguage(language);
        var page = new SettingsPage(new LauncherSettings { Language = language }, static () => { });
        var window = new Window { Content = page, Width = 1100, Height = 800 };
        window.Show();
        page.ShowSection(SettingsPage.SectionGraphics);
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(static text => text.Text ?? "").ToList();
        window.Close();

        string[] rows = [Strings.InternalResolution, Strings.VSync, Strings.AsyncShaders, Strings.LoadShaderCache, Strings.PrecompileCode, Strings.Validation];
        Assert.Equal(rows, texts.Where(text => rows.Contains(text)).Distinct());
        Assert.DoesNotContain(label, texts);
    }

    /// <summary>The Android screen is not built here: its source asks for no such text, and no language has it.</summary>
    [Fact]
    public void TheAndroidSettingsDoNotShowTheOption()
    {
        string source = Path.Combine(TestRepoRoot.Get(), "src");
        string screen = File.ReadAllText(Path.Combine(source, "VitaSharp.Android", "Pages", "SettingsView.cs"));
        Assert.Contains("\"AsyncShaders\"", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("FastShader", screen, StringComparison.Ordinal);
        string[] languages = Directory.GetFiles(Path.Combine(source, "VitaSharp.Core", "Localization"), "Texts*.resx");
        Assert.NotEmpty(languages);
        Assert.All(languages, file => Assert.DoesNotContain("FastShaders", File.ReadAllText(file), StringComparison.Ordinal));
    }

    [GeneratedRegex(@"\[gpu\] shaders: built-in level (\w+)")]
    private static partial Regex BuiltinLevel();

    /// <summary>Adds the option to the settings file, as an older version wrote it; returns the text without it.</summary>
    private static string AddOldKey(string path, bool fast)
    {
        string text = File.ReadAllText(path);
        JsonObject old = JsonNode.Parse(text)!.AsObject();
        old[OldKey] = fast;
        File.WriteAllText(path, old.ToJsonString());
        return text;
    }

    private string RunGame(params string[] options) => RunGame([], options);

    private string RunGame(Dictionary<string, string> environment, params string[] options)
    {
        string app = SyntheticTitle.Install(Path.Combine(_root, "fs"));
        DesktopProcess.Result run = DesktopProcess.Run(_root, ["run", app, "--headless", "--vulkan", "--no-vsync", "--cpu=interp", "--frames=5", .. options], env: environment);
        Assert.True(run.ExitCode == 0, run.Output);
        Assert.Contains("Run finished: ", run.Output, StringComparison.Ordinal);
        return run.Output;
    }
}
