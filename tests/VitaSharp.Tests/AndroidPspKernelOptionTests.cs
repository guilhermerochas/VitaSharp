using System.Runtime.CompilerServices;
using VitaSharp.Core.Compat.Psp;
using VitaSharp.Core.Localization;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Tests;

/// <summary>
/// "Kernel do PSP" of the Android app (Ajustes, <see cref="AppPreferences.PspKernel"/>): the desktop launcher's option
/// with the same default, values, order and texts, kept in the settings file and handed to the emulator. The MAUI
/// screens do not run on the PC, so their sources are checked for the wiring.
/// </summary>
[Collection("language")]
public sealed class AndroidPspKernelOptionTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vitasharp-psp-kernel-option-" + Guid.NewGuid().ToString("N"));

    public AndroidPspKernelOptionTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        Loc.SetLanguage(null);
        Directory.Delete(_folder, true);
    }

    private static string AndroidSource(params string[] parts) => File.ReadAllText(Path.Combine([Root(), "src", "VitaSharp.Android", .. parts]));

    private static string Root([CallerFilePath] string source = "")
    {
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(source)!); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VitaSharp.sln")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("repository root");
    }

    [Fact]
    public void TheDefaultIsTheDesktopsAutomatic()
    {
        Assert.Equal("auto", new AppPreferences().PspKernel);
        Assert.Contains("--psp-kernel=" + new AppPreferences().PspKernel, new LauncherSettings().RunOptions());
    }

    /// <summary>A chosen source reaches the emulator as the desktop's --psp-kernel= does. Automatic is no choice: the
    /// emulator then follows VITASHARP_PSP_KERNEL of env.txt, as before the option existed, else automatic.</summary>
    [Theory]
    [InlineData("firmware", PspKernelSetting.Firmware)]
    [InlineData("reimplementation", PspKernelSetting.Reimplementation)]
    [InlineData("auto", null)]
    [InlineData("", null)]
    [InlineData("other", null)]
    [InlineData(null, null)]
    public void TheChoiceIsTheEmulatorOption(string? value, PspKernelSetting? expected)
    {
        Assert.Equal(expected, PspKernelSettings.Option(value));
        if (expected is { } setting)
        {
            Assert.Contains("--psp-kernel=" + PspKernelChoice.SettingName(setting), new LauncherSettings { PspKernel = value! }.RunOptions());
        }
    }

    [Fact]
    public void ThePickerOffersEveryDesktopSourceInBothLanguages()
    {
        foreach ((string language, string[] labels) in new[]
        {
            (Loc.English, new[] { "Automatic", "Console firmware", "Reimplementation" }),
            (Loc.Portuguese, new[] { "Autom\u00E1tico", "Firmware do console", "Reimplementa\u00E7\u00E3o" }),
        })
        {
            Loc.SetLanguage(language);
            Assert.Equal(Enum.GetValues<PspKernelSetting>().Select(PspKernelChoice.SettingName), PspKernelSettings.Choices.Select(choice => choice.Value));
            Assert.Equal(labels, PspKernelSettings.Choices.Select(choice => choice.Label));
            Assert.Equal(labels, PspKernelSettings.Choices.Select(choice => PspKernelSettings.Label(choice.Value)));
            Assert.Equal(labels[0], PspKernelSettings.Label("other")); // a value this build does not know runs as automatic
        }
    }

    [Fact]
    public void TheChoiceSurvivesTheSettingsFileAndOldFilesAreAutomatic()
    {
        string path = Path.Combine(_folder, "app.json");
        File.WriteAllText(path, "{\"VSync\":false,\"KernelPlugins\":true}"); // a settings file from before this option
        var old = AppPreferences.Load(path);
        Assert.Equal("auto", old.PspKernel);
        Assert.False(old.VSync);
        Assert.True(old.KernelPlugins);

        new AppPreferences { PspKernel = "firmware" }.Save(path);
        Assert.Equal("firmware", AppPreferences.Load(path).PspKernel);
    }

    /// <summary>As the desktop's line: the source in use and why, and with the firmware chosen but its file not there,
    /// that PSP titles do not start.</summary>
    [Fact]
    public void TheRowSaysTheSourceInUseOrWhatIsMissing()
    {
        Loc.SetLanguage(Loc.English);
        string fsRoot = Path.Combine(_folder, "fs");
        Directory.CreateDirectory(fsRoot);
        Assert.StartsWith("In use: Reimplementation (", PspKernelSettings.Status("auto", fsRoot), StringComparison.Ordinal);
        Assert.StartsWith("In use: Reimplementation (", PspKernelSettings.Status("reimplementation", fsRoot), StringComparison.Ordinal);
        Assert.StartsWith("Console firmware chosen, but its file is missing", PspKernelSettings.Status("firmware", fsRoot), StringComparison.Ordinal);

        Directory.CreateDirectory(PspKernelChoice.KeysFolder(fsRoot));
        File.WriteAllBytes(Path.Combine(PspKernelChoice.KeysFolder(fsRoot), PspKernelChoice.PcbcFileName), new byte[0x5CE0]);
        Assert.StartsWith("In use: Console firmware (", PspKernelSettings.Status("auto", fsRoot), StringComparison.Ordinal);
        Assert.StartsWith("In use: Console firmware (", PspKernelSettings.Status("firmware", fsRoot), StringComparison.Ordinal);
        Assert.StartsWith("In use: Reimplementation (", PspKernelSettings.Status("reimplementation", fsRoot), StringComparison.Ordinal);
    }

    [Fact]
    public void TheSettingsScreenHasTheRowAndTheSessionUsesIt()
    {
        string settings = AndroidSource("Pages", "SettingsView.cs");
        Assert.Contains("PspKernelSettings.Choices, v => p.PspKernel = v)", settings, StringComparison.Ordinal);
        string session = AndroidSource("Platforms", "Android", "Game", "EmulationSession.cs");
        Assert.Contains("PspKernel = PspKernelSettings.Option(prefs.PspKernel)", session, StringComparison.Ordinal);
    }
}
