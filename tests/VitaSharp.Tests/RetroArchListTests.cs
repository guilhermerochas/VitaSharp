using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using System.Text;
using System.Text.Json.Nodes;
using VitaSharp.Core.Localization;
using VitaSharp.Core.RetroArch;
using VitaSharp.Core.Util;
using VitaSharp.Desktop;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Desktop.Launcher.Ui;
using VitaSharp.LibretroSetup;

namespace VitaSharp.Tests;

/// <summary>
/// RetroArch's list of PS Vita games follows the games installed and removed in VitaSharp, through the launcher's and the
/// command line's own installers, on a made-up RetroArch and a made-up data folder. A RetroArch that does not play those
/// games is not touched.
/// </summary>
[Collection(LauncherCollection.Name)]
public sealed class RetroArchListTests : IDisposable
{
    private const string Title = "Pkg Test";
    private const string Others = """
        {
          "version": "1.5",
          "items": [
            { "path": "/games/other.vpk", "label": "Other", "core_path": "DETECT", "runtime_hours": 3 },
            { "path": "/games/gone/eboot.bin", "label": "Gone", "core_path": "/another/core" }
          ]
        }
        """;

    private static readonly byte[] s_icon = Png(SKColors.Red), s_picture = Png(SKColors.Blue);
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-retroarchlist-").FullName;
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly SynchronizationContext? _savedContext = SynchronizationContext.Current;
    private readonly LanguageScope _language = new();

    public RetroArchListTests()
    {
        Loc.SetLanguage(Loc.English);
        Directory.CreateDirectory(Path.Combine(Data, "fs", "ux0"));
        File.WriteAllText(Path.Combine(Data, "launcher.json"), "{ \"CheckUpdates\": false, \"Language\": \"en\" }");
        Environment.SetEnvironmentVariable(EnvVars.Data, Data);
        // a RetroArch with the core, which plays this data folder's games
        Write("retroarch.cfg", "");
        Write("cores/" + RetroArchGames.Libraries.Core, "");
        Write("info/" + RetroArchGames.CoreInfoFile, "display_name = \"The core\"");
        Write("cores/" + RetroArchGames.CoreInfoFile, "display_name = \"The core\"");
        Write("system/VitaSharp/data-root.txt", Data);
        Write("playlists/Sony - PlayStation Vita.lpl", Others);
    }

    private string Data => Path.Combine(_root, "data");

    private string RetroArch => Path.Combine(_root, "RetroArch");

    private string Playlist => Path.Combine(RetroArch, "playlists", "Sony - PlayStation Vita.lpl");

    private string Thumbnails => Path.Combine(RetroArch, "thumbnails", "Sony - PlayStation Vita");

    private RetroArchSearch Search => new() { Places = [RetroArch] };

    public void Dispose()
    {
        RetroArchLists.Search = null;
        RetroArchLists.Found = false;
        SynchronizationContext.SetSynchronizationContext(_savedContext);
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        _language.Dispose();
        Directory.Delete(_root, true);
    }

    /// <summary>The launcher: a list that was behind when it opened, each kind of package, and "Uninstall".</summary>
    [Theory]
    [InlineData(".pkg", "PCSE00000", Title)]
    [InlineData(".vpk", "VSTS00001", null)]
    [InlineData(".zip", "VSTS00001", null)]
    public void TheLauncherKeepsTheListAsItsGamesAre(string kind, string titleId, string? name)
    {
        InstallBefore("PCSB00001", "Old game");
        MainWindow main = Open();
        try
        {
            Assert.Equal(["Other", "Gone", "Old game"], Labels());
            Assert.True(RetroArchLists.Found);

            string package = Package(kind);
            if (kind == ".pkg")
            {
                main.EnqueuePkg(package, PkgInstallTests.Zrif);
            }
            else
            {
                main.EnqueueVpk(package);
            }

            Finish(() => main.JobsForTests.All(static job => job.State is not (JobState.Waiting or JobState.Running)));
            Assert.Equal(4, Labels().Count);
            JsonObject game = Items()[3];
            Assert.Equal(Eboot(titleId), (string?)game["path"]);
            Assert.Equal(Path.Combine(RetroArch, "cores", RetroArchGames.Libraries.Core), (string?)game["core_path"]);
            Assert.Equal("The core", (string?)game["core_name"]);
            if (name != null)
            {
                Assert.Equal(name, (string?)game["label"]);
                Assert.Equal(s_icon, File.ReadAllBytes(Thumbnail("Named_Boxarts", name)));
                Assert.Equal(s_picture, File.ReadAllBytes(Thumbnail("Named_Snaps", name)));
                File.WriteAllText(Thumbnail("Named_Snaps", name), "the person's");
            }

            main.ConfirmForTests = static _ => true;
            Task removed = main.UninstallForTests(main.Games.Single(entry => entry.TitleId == titleId));
            Finish(() => removed.IsCompleted);
            Assert.False(File.Exists(Eboot(titleId)));
            Assert.Equal(["Other", "Gone", "Old game"], Labels());
            Assert.True(File.Exists(Thumbnail("Named_Boxarts", "Old game")));
            if (name != null)
            {
                Assert.False(File.Exists(Thumbnail("Named_Boxarts", name)));
                Assert.Equal("the person's", File.ReadAllText(Thumbnail("Named_Snaps", name)));
            }

            // what others have in the list is as it was
            JsonArray before = JsonNode.Parse(Others)!["items"]!.AsArray();
            Assert.All(Enumerable.Range(0, 2), index => Assert.True(JsonNode.DeepEquals(before[index], Items()[index])));
        }
        finally
        {
            main.Close();
        }
    }

    [Theory]
    [InlineData(".pkg", "PCSE00000")]
    [InlineData(".vpk", "VSTS00001")]
    public void AnInstallationFromTheCommandLineIsInTheList(string kind, string titleId)
    {
        string[] license = kind == ".pkg" ? [PkgInstallTests.Zrif] : [];
        DesktopProcess.Result result = DesktopProcess.Run(Data, ["install", Package(kind), .. license],
            env: new Dictionary<string, string> { [EnvVars.RetroArch] = RetroArch }, softwareVulkan: false);
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(3, Items().Count);
        Assert.Equal(Eboot(titleId), (string?)Items()[2]["path"]);
    }

    /// <summary>Another program's RetroArch: without the core, with games of its own, or with those of another folder.</summary>
    [Theory]
    [InlineData("core")]
    [InlineData("pointer")]
    [InlineData("other data")]
    [InlineData("no playlists")]
    public void ARetroArchThatDoesNotPlayTheseGamesIsNotTouched(string difference)
    {
        InstallBefore("PCSB00001", "A game");
        switch (difference)
        {
            case "core":
                File.Delete(Path.Combine(RetroArch, "cores", RetroArchGames.Libraries.Core));
                break;
            case "pointer":
                File.Delete(Path.Combine(RetroArch, "system", "VitaSharp", "data-root.txt"));
                break;
            case "other data":
                Write("system/VitaSharp/data-root.txt", Data + "2");
                break;
            default:
                Write("retroarch.cfg", "playlist_directory = \"default\"");
                break;
        }

        string before = Snapshot();
        Open().Close();
        Assert.Equal(before, Snapshot());
        Assert.False(RetroArchLists.Found);
        Assert.Equal("retroarch list: none", RetroArchListKeeper.CaptureLine(Data));
        Assert.DoesNotContain(Strings.RetroArchList, AdvancedSettings(new LauncherSettings()));
    }

    /// <summary>Off in the settings: nothing is written, and the option is still there to turn it on.</summary>
    [Fact]
    public void TheOptionTurnsItOff()
    {
        Assert.True(new LauncherSettings().RetroArchList);
        InstallBefore("PCSB00001", "A game");
        File.WriteAllText(Path.Combine(Data, "launcher.json"), "{ \"CheckUpdates\": false, \"Language\": \"en\", \"RetroArchList\": false }");
        string before = Snapshot();
        Open().Close();
        Assert.Equal(before, Snapshot());
        Assert.Contains("off in the settings", RetroArchListKeeper.CaptureLine(Data), StringComparison.Ordinal);
        Assert.Contains(Strings.RetroArchList, AdvancedSettings(new LauncherSettings()));
    }

    /// <summary>A RetroArch that was open can write the list it had read: the next start puts the games back. A list that is
    /// right is not written again.</summary>
    [Fact]
    public void WhatAnOpenRetroArchUndidIsPutBack()
    {
        InstallBefore("PCSB00001", "A game");
        Assert.True(RetroArchListKeeper.Update(Search, Data, true));
        Assert.Contains("1 games, 1 added, 0 removed", RetroArchListKeeper.CaptureLine(Data), StringComparison.Ordinal);
        File.WriteAllText(Playlist, Others);
        RetroArchListKeeper.Update(Search, Data, true);
        Assert.Equal(["Other", "Gone", "A game"], Labels());

        string before = Snapshot();
        using (new FileStream(Playlist, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            RetroArchListKeeper.Update(Search, Data, true);
        }

        Assert.Equal(before, Snapshot());
        Assert.Contains("1 games, 0 added, 0 removed", RetroArchListKeeper.CaptureLine(Data), StringComparison.Ordinal);
    }

    /// <summary>A failure is in the log, once, and the capture says it without a path.</summary>
    [Fact]
    public void AFailureGoesToTheLog()
    {
        InstallBefore("PCSB00001", "A game");
        File.WriteAllText(Playlist, "/games/a.bin\nA\nDETECT\nDETECT\nDETECT\nx.lpl\n");
        Open().Close();
        string log = Path.Combine(RetroArch, "system", "VitaSharp", "retroarch-setup.log");
        string before = File.ReadAllText(log);
        Assert.Contains(nameof(SetupException), before, StringComparison.Ordinal);
        Assert.StartsWith("/games/a.bin", File.ReadAllText(Playlist), StringComparison.Ordinal);
        Assert.StartsWith("retroarch list: failed: SetupException (last update ", RetroArchListKeeper.CaptureLine(Data), StringComparison.Ordinal);
        RetroArchListKeeper.Update(Search, Data, true);
        Assert.Equal(before, File.ReadAllText(log));
    }

    [Fact]
    public void RetroArchIsFoundOutsideTheUsualPlaces()
    {
        string[] places = ["chosen", "running", "place", "shortcut", "menu", "old", "desktop"];
        string[] folders = places.Select(place => Path.Combine(_root, "Rá", place)).ToArray();
        string menu = Path.Combine(_root, "menu"), program = OperatingSystem.IsWindows() ? "retroarch.exe" : "retroarch";
        Directory.CreateDirectory(Path.Combine(menu, "RetroArch"));
        foreach (string folder in folders)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "retroarch.cfg"), "");
        }

        File.WriteAllBytes(Path.Combine(menu, "RetroArch 1.lnk"), Shortcut(Path.Combine(folders[3], program), unicode: true));
        File.WriteAllBytes(Path.Combine(menu, "RetroArch", "RetroArch.lnk"), Shortcut(Path.Combine(folders[4], program), unicode: true));
        File.WriteAllBytes(Path.Combine(menu, "RetroArch", "RetroArch old.lnk"), Shortcut(Path.Combine(_root, "R", program), unicode: false));
        File.WriteAllText(Path.Combine(menu, "org.libretro.RetroArch.desktop"), $"[Desktop Entry]\nExec=\"{Path.Combine(folders[6], program)}\" %f\n");
        File.WriteAllBytes(Path.Combine(menu, "RetroArch broken.lnk"), new byte[0x30]);
        File.WriteAllText(Path.Combine(menu, "Another.lnk"), "");
        Directory.CreateDirectory(Path.Combine(_root, "R"));
        File.WriteAllText(Path.Combine(_root, "R", "retroarch.cfg"), "");
        var search = new RetroArchSearch
        {
            ChosenFile = Path.Combine(_root, "settings", "retroarch-folder.txt"),
            Running = () => [Path.Combine(folders[1], program)],
            Places = [Path.Combine(_root, "nothing here"), folders[2], folders[1]],
            Shortcuts = [menu, Path.Combine(_root, "no menu")],
        };
        search.Remember(folders[0]);

        var found = search.All().ToList();
        Assert.Equal(folders[..3], found[..3]);
        Assert.Equal(new[] { folders[3], folders[4], folders[6], Path.Combine(_root, "R") }.Order(), found[3..].Order());
        Assert.Empty(new RetroArchSearch().All());
    }

    /// <summary>The installer's window, with a RetroArch that had games of its own: it then plays those of VitaSharp's data
    /// folder, and the launcher finds it.</summary>
    [Fact]
    public void TheInstallerLinksAnInstalledVitaSharp()
    {
        InstallBefore("PCSB00001", "A game");
        File.Delete(Path.Combine(RetroArch, "system", "VitaSharp", "data-root.txt"));
        var search = new RetroArchSearch { ChosenFile = Path.Combine(_root, "settings", "retroarch-folder.txt") };
        LauncherApp.SetupHeadless();
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
        var window = new SetupWindow(null, null, search, new FrontendMemory(null));
        try
        {
            window.Show();
            window.UseFrontend(RetroArch);
            window.UseInstalledVitaSharp(Path.Combine(_root, "RetroArch"));
            Finish(() => window.Work.IsCompleted);
            Assert.Contains("There are no VitaSharp games in", window.Message, StringComparison.Ordinal);
            Assert.Equal(2, Items().Count);

            window.UseInstalledVitaSharp(_root); // a portable one: the data is beside the program
            Finish(() => window.Work.IsCompleted);
            Assert.Contains(Data, window.Message, StringComparison.Ordinal);
            Assert.Equal(["Other", "Gone", "A game"], Labels());
            Assert.Contains(Texts(window), text => text == Data);
            Assert.Empty(LayoutAudit.Check(window));
        }
        finally
        {
            window.Close();
        }

        Assert.True(RetroArchListKeeper.Update(search, Data, true));
    }

    private static byte[] Png(SKColor colour)
    {
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(colour);
        return bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    private static IEnumerable<string> Texts(Control control)
    {
        return control.GetVisualDescendants().OfType<TextBlock>().Select(static text => text.Text ?? "");
    }

    private static List<string> AdvancedSettings(LauncherSettings settings)
    {
        var page = new SettingsPage(settings, static () => { });
        var window = new Window { Content = page, Width = 1100, Height = 800 };
        window.Show();
        page.ShowSection(SettingsPage.SectionAdvanced);
        Draw();
        var texts = Texts(window).ToList();
        window.Close();
        return texts;
    }

    private static void Draw()
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>Runs the window's thread until <paramref name="done"/>, then until the list's update has ended.</summary>
    private static void Finish(Func<bool> done)
    {
        while (!done() || !RetroArchLists.Work.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Yield();
        }

        RetroArchLists.Work.GetAwaiter().GetResult();
        Draw();
    }

    /// <summary>A Windows shortcut with an item list and the program's path.</summary>
    private static byte[] Shortcut(string program, bool unicode)
    {
        byte[] path = unicode ? Encoding.Unicode.GetBytes(program + "\0") : Encoding.ASCII.GetBytes(program + "\0");
        int header = unicode ? 0x24 : 0x1C;
        var link = new MemoryStream();
        var writer = new BinaryWriter(link);
        writer.Write(0x4C);
        writer.Write(new byte[0x10]);
        writer.Write(3);
        writer.Write(new byte[0x4C - 0x18]);
        writer.Write((ushort)6);
        writer.Write(new byte[6]);
        writer.Write(header + path.Length);
        writer.Write(header);
        writer.Write(1);
        writer.Write(0);
        writer.Write(unicode ? 0 : header);
        writer.Write(0);
        writer.Write(0);
        if (unicode)
        {
            writer.Write(header);
            writer.Write(0);
        }

        writer.Write(path);
        return link.ToArray();
    }

    /// <summary>Opens the launcher as a person does, with the made-up RetroArch on the computer.</summary>
    private MainWindow Open()
    {
        LauncherApp.SetupHeadless();
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
        RetroArchLists.Search = Search;
        var main = new MainWindow(LauncherSettings.Load());
        main.Show();
        Finish(static () => true);
        return main;
    }

    private void InstallBefore(string titleId, string title)
    {
        string folder = Path.Combine(Data, "fs", "ux0", "app", titleId);
        Directory.CreateDirectory(Path.Combine(folder, "sce_sys"));
        File.WriteAllBytes(Path.Combine(folder, "eboot.bin"), new byte[64]);
        File.WriteAllBytes(Path.Combine(folder, "sce_sys", "icon0.png"), s_icon);
        DesktopLogicTests.WriteSfo(Path.Combine(folder, "sce_sys", "param.sfo"), ("CATEGORY", "gd"), ("TITLE", title), ("TITLE_ID", titleId));
    }

    private string Package(string kind)
    {
        string package = Path.Combine(_root, "game" + kind);
        if (kind == ".pkg")
        {
            File.WriteAllBytes(package, PkgFixture.Build(PkgInstallTests.ContentId, Title, ("eboot.bin", new byte[1000]),
                ("sce_sys/icon0.png", s_icon), ("sce_sys/pic0.png", s_picture)));
        }
        else
        {
            SyntheticTitle.WriteVpk(package);
        }

        return package;
    }

    private string Eboot(string titleId)
    {
        return Path.Combine(Data, "fs", "ux0", "app", titleId, "eboot.bin");
    }

    private string Thumbnail(string kind, string name)
    {
        return Path.Combine(Thumbnails, kind, name + ".png");
    }

    private List<JsonObject> Items()
    {
        return JsonNode.Parse(File.ReadAllText(Playlist))!["items"]!.AsArray().OfType<JsonObject>().ToList();
    }

    private List<string> Labels()
    {
        return Items().Select(static item => (string)item["label"]!).ToList();
    }

    private void Write(string file, string text)
    {
        string path = Path.Combine(RetroArch, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>Every file of the RetroArch folder: name, time and content.</summary>
    private string Snapshot()
    {
        return string.Join('\n', Directory.EnumerateFileSystemEntries(RetroArch, "*", SearchOption.AllDirectories).Order()
            .Select(static path => File.Exists(path) ? $"{path} {File.GetLastWriteTimeUtc(path):O} {File.ReadAllText(path)}" : path));
    }
}
