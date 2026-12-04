using Avalonia.Headless;
using Avalonia.Threading;
using System.Text.Json.Nodes;
using VitaSharp.Core.Localization;
using VitaSharp.Core.RetroArch;
using VitaSharp.Desktop.Launcher;
using VitaSharp.RetroArch;

namespace VitaSharp.Tests;

/// <summary>
/// The program that installs the core and games into RetroArch, on a made-up RetroArch folder: the folders retroarch.cfg
/// names, the playlist with what the person already has in it, interrupted installations, and the window.
/// </summary>
[Collection("launcher")]
public sealed class RetroArchSetupTests : IDisposable
{
    private const string PackageTitle = "Pkg: Test?";
    private static readonly byte[] s_icon = [0x89, 0x50, 0x4E, 0x47, 1], s_picture = [0x89, 0x50, 0x4E, 0x47, 2];
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-retroarch-").FullName;
    private readonly LanguageScope _language = new();

    public RetroArchSetupTests()
    {
        Loc.SetLanguage(Loc.English);
    }

    private string RetroArch => Path.Combine(_root, "RetroArch");

    private string Playlist => Path.Combine(RetroArch, "playlists", "Sony - PlayStation Vita.lpl");

    public void Dispose()
    {
        _language.Dispose();
        Directory.Delete(_root, true);
    }

    [Fact]
    public void TheFoldersAreTheOnesRetroArchUses()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string elsewhere = Path.Combine(_root, "else where");
        Configure(
            "# a comment = \"x\"",
            @"libretro_directory = "":\my cores""",
            "libretro_info_path = \":/info/\"",
            "system_directory = \"~/vita system\"",
            $"playlist_directory = \"{elsewhere}\"",
            "playlist_directory = \"the first one counts\"",
            "thumbnails_directory = \"default\"",
            "content_database_path = \":/names\"");
        var folders = RetroArchFolders.Read(RetroArch);

        Assert.Equal(new RetroArchFolders(RetroArch, Path.Combine(RetroArch, "my cores"), Path.Combine(RetroArch, "info"),
            Path.Combine(home, "vita system"), elsewhere, null, Path.Combine(RetroArch, "names")), folders);
        Assert.Equal(folders, RetroArchFolders.Read(Path.Combine(RetroArch, "retroarch.cfg")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatIsNotConfiguredHasRetroArchsDefaults(bool opened)
    {
        if (opened)
        {
            Configure("video_driver = \"vulkan\"");
        }
        else
        {
            // never opened: no retroarch.cfg yet
            Directory.CreateDirectory(RetroArch);
            File.WriteAllText(Path.Combine(RetroArch, OperatingSystem.IsWindows() ? "retroarch.exe" : "retroarch"), "");
        }

        string cores = Path.Combine(RetroArch, "cores");
        Assert.Equal(new RetroArchFolders(RetroArch, cores, OperatingSystem.IsLinux() ? cores : Path.Combine(RetroArch, "info"),
            Path.Combine(RetroArch, "system"), Path.Combine(RetroArch, "playlists"), Path.Combine(RetroArch, "thumbnails"),
            Path.Combine(RetroArch, "database", "rdb")), RetroArchFolders.Read(RetroArch));
    }

    [Theory]
    [InlineData("system_directory = \"default\"", "RaNoSystemFolder")]
    [InlineData("system_directory = \"\"", "RaNoSystemFolder")]
    [InlineData("systemfiles_in_content_dir = \"true\"", "RaSystemFilesInContent")]
    [InlineData("playlist_directory = \"default\"", "RaNoPlaylistFolder")]
    public void AFolderRetroArchDoesNotHaveIsSaid(string setting, string message)
    {
        Configure(setting);
        Assert.Equal(Loc.Get(message), Assert.Throws<SetupException>(() => RetroArchFolders.Read(RetroArch)).Message);
    }

    [Fact]
    public void AnotherFolderIsNotTakenForRetroArch()
    {
        Assert.Contains(_root, Assert.Throws<SetupException>(() => RetroArchFolders.Read(_root)).Message);
    }

    [Fact]
    public void TheCoreGoesWhereRetroArchReadsIt()
    {
        RetroArchSetup setup = Setup();
        string from = CoreFolder();
        Assert.False(setup.HasCore);
        setup.InstallCore(from);
        setup.InstallCore(from); // an update

        Assert.True(setup.HasCore);
        Assert.Equal(new[] { RetroArchGames.Libraries.Core, RetroArchGames.Libraries.Shaderc, RetroArchGames.Libraries.Sqlite }.Order(),
            Names(setup.Folders.Cores).Where(name => !name.EndsWith(".info", StringComparison.Ordinal)).Order());
        Assert.Contains("vitasharp_libretro.info", Names(setup.Folders.Info));
        Assert.Equal(["avcodec"], Names(Path.Combine(setup.Folders.Cores, "ffmpeg")));

        File.Delete(Path.Combine(from, RetroArchGames.Libraries.Shaderc));
        Assert.Throws<SetupException>(() => setup.InstallCore(from));
    }

    [Fact]
    public void AGameIsInTheListWithItsNameCoreAndThumbnail()
    {
        RetroArchSetup setup = Setup();
        setup.InstallCore(CoreFolder());
        setup.InstallGame(Package(), PkgInstallTests.Zrif);

        JsonObject game = Assert.Single(Games());
        Assert.Equal(Path.Combine(RetroArch, "system", "VitaSharp", "fs", "ux0", "app", "PCSE00000", "eboot.bin"), (string?)game["path"]);
        Assert.Equal(PackageTitle, (string?)game["label"]);
        Assert.Equal(Path.Combine(RetroArch, "cores", RetroArchGames.Libraries.Core), (string?)game["core_path"]);
        Assert.Equal("Sony - PlayStation Vita (VitaSharp)", (string?)game["core_name"]);
        Assert.Equal("Sony - PlayStation Vita.lpl", (string?)game["db_name"]);
        Assert.Equal(s_icon, File.ReadAllBytes(Thumbnail("Named_Boxarts", "Pkg_ Test_.png")));
        Assert.Equal(s_picture, File.ReadAllBytes(Thumbnail("Named_Snaps", "Pkg_ Test_.png")));

        // a picture the person chose stays
        File.WriteAllText(Thumbnail("Named_Boxarts", "Pkg_ Test_.png"), "mine");
        setup.InstallGame(Package(), PkgInstallTests.Zrif);
        Assert.Equal("mine", File.ReadAllText(Thumbnail("Named_Boxarts", "Pkg_ Test_.png")));
    }

    /// <summary>The games of an installed VitaSharp, named by data-root.txt, are listed with the core; the console's own
    /// applications are not, and two versions of one game have different names.</summary>
    [Fact]
    public void TheGamesOfAnInstalledVitaSharpAreListed()
    {
        string installed = Path.Combine(_root, "VitaSharp"), own = Path.Combine(RetroArch, "system", "VitaSharp");
        foreach ((string id, string title, string category) in new[]
                 {
                     ("PCSE00001", "Some Game\u2122 : The\u00AE  End", "gd"), ("PCSB00001", "Some Game: The End", "gd"), ("NPXS10000", "Settings", "gda"),
                 })
        {
            string folder = Path.Combine(installed, "fs", "ux0", "app", id);
            Directory.CreateDirectory(Path.Combine(folder, "sce_sys"));
            File.WriteAllBytes(Path.Combine(folder, "eboot.bin"), new byte[64]);
            File.WriteAllBytes(Path.Combine(folder, "sce_sys", "icon0.png"), s_icon);
            DesktopLogicTests.WriteSfo(Path.Combine(folder, "sce_sys", "param.sfo"), ("CATEGORY", category), ("TITLE", title), ("TITLE_ID", id));
        }

        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(own, "data-root.txt"), installed);
        RetroArchSetup setup = Setup();
        setup.InstallCore(CoreFolder());
        setup.InstallCore(CoreFolder());

        Assert.Equal(2, Games().Count);
        Assert.Contains(Games(), game => (string?)game["label"] == "Some Game: The End");
        Assert.Contains(Games(), game => ((string?)game["label"])!.StartsWith("Some Game: The End (PCS", StringComparison.Ordinal));
        Assert.All(Games(), game => Assert.StartsWith(installed, (string?)game["path"], StringComparison.Ordinal));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(Thumbnail("Named_Boxarts", "x"))!).Length);
        Assert.False(Directory.Exists(Path.Combine(own, "fs")));
    }

    /// <summary>A game has the name of RetroArch's own database, by its title ID: the package of the same content or a card's
    /// dump, never the theme that has the game's ID. A database that cannot be read changes nothing.</summary>
    [Theory]
    [InlineData(PkgInstallTests.ContentId + "_bg_1_ab.pkg", "Pkg Test (Europe)")]
    [InlineData("Pkg Test (Europe).psv", "Pkg Test (Europe)")]
    [InlineData("EP0001-PCSE00000_00-ATHEME0000000000_bg_1_ab.pkg", PackageTitle)]
    [InlineData(null, PackageTitle)]
    public void AGameHasTheNameOfRetroArchsDatabase(string? file, string name)
    {
        RetroArchSetup setup = Setup();
        Directory.CreateDirectory(setup.Folders.Database!);
        byte[] items =
        [
            .. Map(("name", Text("Other (USA)")), ("size", [0xCE, 1, 2, 3, 4]), ("crc", [0xC4, 4, 1, 2, 3, 4]), ("serial", Binary("PCSE-00001"))),
            .. Map(("name", Text("Pkg Test (Europe)")), ("rom_name", Text(file ?? "")), ("serial", Binary("PCSE-00000")), ("serial", Binary("PCSE-00000"))),
        ];
        if (file == null)
        {
            items[0] = 0xC1; // no such type
        }

        File.WriteAllBytes(Path.Combine(setup.Folders.Database!, "Sony - PlayStation Vita.rdb"),
            [.. "RARCHDB\0"u8, 0, 0, 0, 0, 0, 0, (byte)((16 + items.Length) >> 8), (byte)(16 + items.Length), .. items, 0xC0, .. Map(("count", [2]))]);
        setup.InstallGame(Package(), PkgInstallTests.Zrif);

        Assert.Equal(name, (string?)Assert.Single(Games())["label"]);
        Assert.True(File.Exists(Thumbnail("Named_Boxarts", RetroArchPictures.ThumbnailName(name))));

        static byte[] Text(string text)
        {
            return [0xD9, (byte)text.Length, .. System.Text.Encoding.UTF8.GetBytes(text)];
        }

        static byte[] Binary(string text)
        {
            return [0xC4, (byte)text.Length, .. System.Text.Encoding.UTF8.GetBytes(text)];
        }

        static byte[] Map(params (string Key, byte[] Value)[] fields)
        {
            return [(byte)(0x80 + fields.Length), .. fields.SelectMany(field => (byte[])[.. Text(field.Key), .. field.Value])];
        }
    }

    [Fact]
    public void WhatThePersonHasInTheListStays()
    {
        RetroArchSetup setup = Setup();
        Directory.CreateDirectory(Path.GetDirectoryName(Playlist)!);
        File.WriteAllText(Playlist, """
            {
              "version": "1.5",
              "default_core_path": "/another/core",
              "sort_mode": 2,
              "items": [
                { "path": "/games/other.vpk", "label": "Outro \"jogo\"", "core_path": "DETECT", "runtime_hours": 3 },
                { "path": ":/system/VitaSharp/fs/ux0/app/PCSE00000/eboot.bin", "label": "My name", "core_path": "DETECT", "core_name": "DETECT", "entry_slot": 4 }
              ]
            }
            """);
        JsonNode before = JsonNode.Parse(File.ReadAllText(Playlist))!;
        setup.InstallGame(Package(), PkgInstallTests.Zrif);
        setup.InstallGame(Package(), PkgInstallTests.Zrif);

        JsonNode after = JsonNode.Parse(File.ReadAllText(Playlist))!;
        Assert.Equal("My name", (string?)after["items"]![1]!["label"]);
        Assert.EndsWith(RetroArchGames.Libraries.Core, (string?)after["items"]![1]!["core_path"], StringComparison.Ordinal);
        Assert.True(File.Exists(Thumbnail("Named_Boxarts", "My name.png")));
        // nothing else changed
        after["items"]![1]!["core_path"] = "DETECT";
        after["items"]![1]!["core_name"] = "DETECT";
        Assert.True(JsonNode.DeepEquals(before, after), after.ToJsonString());
    }

    [Fact]
    public void AListInAnotherFormatIsLeftAlone()
    {
        RetroArchSetup setup = Setup();
        Directory.CreateDirectory(Path.GetDirectoryName(Playlist)!);
        File.WriteAllText(Playlist, "/games/a.bin\nA\nDETECT\nDETECT\nDETECT\nx.lpl\n");
        Assert.Throws<SetupException>(() => setup.InstallGame(Package(), PkgInstallTests.Zrif));
        Assert.StartsWith("/games/a.bin", File.ReadAllText(Playlist), StringComparison.Ordinal);
    }

    /// <summary>An interrupted installation never leaves half a game in the list: not a new one, and not one that was
    /// there (a .pkg replaces its files, so it leaves the list; a .vpk is only moved in when complete, so it stays).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInterruptedGameIsNotInTheList(bool archive)
    {
        RetroArchSetup setup = Setup();
        string package = archive ? Path.Combine(_root, "game.vpk") : Package();
        if (archive)
        {
            SyntheticTitle.WriteVpk(package);
        }

        Interrupt();
        Assert.False(File.Exists(Playlist));

        setup.InstallGame(package, archive ? null : PkgInstallTests.Zrif);
        Assert.Single(Games());
        Interrupt();
        Assert.Equal(archive ? 1 : 0, Games().Count);
        Assert.All(Games(), game => Assert.True(File.Exists((string?)game["path"])));

        void Interrupt()
        {
            using var stop = new CancellationTokenSource();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                setup.InstallGame(package, archive ? null : PkgInstallTests.Zrif, _ => stop.Cancel(), stop.Token));
        }
    }

    [Fact]
    public void APackageWithoutItsLicenseIsAskedForIt()
    {
        RetroArchSetup setup = Setup();
        Assert.True(RetroArchSetup.NeedsLicense(Package(), out _));
        Assert.Contains(PackageTitle, Assert.Throws<SetupException>(() => setup.InstallGame(Package())).Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Playlist));
    }

    [Fact]
    public void TheFirmwareGoesToTheFolderTheCoreReads()
    {
        RetroArchSetup setup = Setup();
        Assert.Null(setup.Firmware);
        string pup = Path.Combine(_root, "PSVUPDAT.PUP");
        File.WriteAllBytes(pup, FirmwareFontsBootTests.SystemUpdatePup());
        setup.InstallFirmware(pup);
        Assert.NotNull(setup.Firmware);
        Assert.True(Directory.Exists(Path.Combine(RetroArch, "system", "VitaSharp", "fs", "vs0")));
    }

    [Fact]
    public void TheLogHasTheErrorAndNothingPersonal()
    {
        RetroArchSetup setup = Setup();
        string license = Path.Combine(_root, Environment.UserName, "not there");
        Assert.ThrowsAny<IOException>(() => setup.InstallGame(Package(), license));
        string log = File.ReadAllText(setup.LogFile);
        Assert.Contains(nameof(FileNotFoundException), log, StringComparison.Ordinal);
        Assert.DoesNotContain("not there", log, StringComparison.Ordinal);

        var other = new SetupLog(Path.Combine(_root, "other.log"));
        other.Write(Path.Combine(_root, Environment.UserName, "file"));
        Assert.Contains("<user>", File.ReadAllText(other.File), StringComparison.Ordinal);
        Assert.DoesNotContain(Path.DirectorySeparatorChar + Environment.UserName + Path.DirectorySeparatorChar, File.ReadAllText(other.File), StringComparison.Ordinal);
    }

    [Fact]
    public void TheCommandLineInstallsToo()
    {
        Configure();
        Assert.Equal(0, Program.Command(["core"], RetroArch, CoreFolder(), null));
        Assert.Equal(0, Program.Command(["game", Package()], RetroArch, null, PkgInstallTests.Zrif));
        Assert.Single(Games());
        Assert.Equal(2, Program.Command(["games"], RetroArch, null, null));
    }

    /// <summary>The window, drawn without a screen: the core and a game installed from it, and nothing cut off at its
    /// smallest size, in both languages.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public void TheWindowInstallsTheCoreAndAGame(string language)
    {
        Configure();
        LauncherApp.SetupHeadless();
        Loc.SetLanguage(language);
        // what the app's own thread has: an installation comes back to the window's thread
        SynchronizationContext? before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
        var window = new SetupWindow(RetroArch, CoreFolder(), new RetroArchSearch());
        try
        {
            window.Show();
            Wait(window);
            window.InstallCore();
            Wait(window);
            window.InstallGame(Package(), PkgInstallTests.Zrif);
            Wait(window);
            Assert.Equal(Loc.Format("RaGameInstalled", PackageTitle, "Sony - PlayStation Vita"), window.Message.Split("  ")[0]);
            Assert.Single(Games());
            Assert.Empty(LayoutAudit.Check(window));
            window.Width = window.MinWidth;
            Wait(window);
            Assert.Empty(LayoutAudit.Check(window));
        }
        finally
        {
            window.Close();
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    private static void Wait(SetupWindow window)
    {
        while (!window.Work.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Yield();
        }

        window.Work.GetAwaiter().GetResult();
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private void Configure(params string[] lines)
    {
        Directory.CreateDirectory(RetroArch);
        File.WriteAllLines(Path.Combine(RetroArch, "retroarch.cfg"), lines);
    }

    private RetroArchSetup Setup()
    {
        Configure();
        return new RetroArchSetup(RetroArchFolders.Read(RetroArch));
    }

    /// <summary>What a publish of the core leaves in its folder, with empty libraries.</summary>
    private string CoreFolder()
    {
        string folder = Path.Combine(_root, "core");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, RetroArchGames.Libraries.Core), "");
        File.WriteAllText(Path.Combine(folder, RetroArchGames.Libraries.Shaderc), "");
        File.WriteAllText(Path.Combine(folder, RetroArchGames.Libraries.Sqlite), "");
        Directory.CreateDirectory(Path.Combine(folder, "ffmpeg"));
        File.WriteAllText(Path.Combine(folder, "ffmpeg", "avcodec"), "");
        File.Copy(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Libretro", "vitasharp_libretro.info"),
            Path.Combine(folder, "vitasharp_libretro.info"), overwrite: true);
        return folder;
    }

    private string Package()
    {
        string package = Path.Combine(_root, "game.pkg");
        File.WriteAllBytes(package, PkgFixture.Build(PkgInstallTests.ContentId, PackageTitle, ("eboot.bin", new byte[1000]), ("sce_sys/icon0.png", s_icon), ("sce_sys/pic0.png", s_picture)));
        return package;
    }

    private string Thumbnail(string kind, string name)
    {
        return Path.Combine(RetroArch, "thumbnails", "Sony - PlayStation Vita", kind, name);
    }

    private List<JsonObject> Games()
    {
        return JsonNode.Parse(File.ReadAllText(Playlist))!["items"]!.AsArray().OfType<JsonObject>().ToList();
    }

    private static IEnumerable<string> Names(string folder)
    {
        return Directory.GetFiles(folder).Select(file => Path.GetFileName(file));
    }
}
