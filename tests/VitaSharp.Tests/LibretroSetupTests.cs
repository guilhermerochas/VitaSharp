using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using VitaSharp.Core.Localization;
using VitaSharp.Core.RetroArch;
using VitaSharp.Desktop.Launcher;
using VitaSharp.LibretroSetup;

namespace VitaSharp.Tests;

/// <summary>
/// The program that installs the core and games into a libretro frontend, on made-up folders: the ones retroarch.cfg
/// names, a frontend without settings or lists, the playlist with what the person already has in it, interrupted installations, and the window.
/// </summary>
[Collection("launcher")]
public sealed class LibretroSetupTests : IDisposable
{
    private const string PackageTitle = "Pkg: Test?";
    private static readonly byte[] s_icon = [0x89, 0x50, 0x4E, 0x47, 1], s_picture = [0x89, 0x50, 0x4E, 0x47, 2];
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-frontend-").FullName;
    private readonly LanguageScope _language = new();

    public LibretroSetupTests()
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
    [InlineData("system_directory = \"default\"", "LibretroNoSystemFolder")]
    [InlineData("system_directory = \"\"", "LibretroNoSystemFolder")]
    [InlineData("systemfiles_in_content_dir = \"true\"", "LibretroSystemFilesInContent")]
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
        FrontendSetup setup = Setup();
        string from = CoreFolder();
        Assert.False(setup.HasCore);
        setup.InstallCore(from);
        setup.InstallCore(from); // an update

        Assert.True(setup.HasCore);
        Assert.Equal(new[] { RetroArchGames.Libraries.Core, RetroArchGames.Libraries.Shaderc, RetroArchGames.Libraries.Sqlite }.Order(),
            Names(setup.Folders.Cores).Where(name => !name.EndsWith(".info", StringComparison.Ordinal)).Order());
        Assert.Contains("vitasharp_libretro.info", Names(setup.Folders.Info!));
        Assert.Equal(["avcodec"], Names(Path.Combine(setup.Folders.Cores, "ffmpeg")));

        File.Delete(Path.Combine(from, RetroArchGames.Libraries.Core));
        Assert.Throws<SetupException>(() => setup.InstallCore(from));
    }

    /// <summary>shaderc and SQLite are inside the core: the folder comes without their files. Over an older core, the files it
    /// had in the frontend stay as they are.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACoreWithItsLibrariesInsideIsInstalledAlone(bool overAnOlderCore)
    {
        FrontendSetup setup = Setup();
        string from = CoreFolder();
        string[] libraries = [RetroArchGames.Libraries.Shaderc, RetroArchGames.Libraries.Sqlite];
        if (overAnOlderCore)
        {
            foreach (string library in libraries)
            {
                File.WriteAllText(Path.Combine(from, library), "old");
            }

            setup.InstallCore(from);
        }

        foreach (string library in libraries)
        {
            File.Delete(Path.Combine(from, library));
        }

        File.WriteAllText(Path.Combine(from, RetroArchGames.Libraries.Core), "new");
        Assert.True(FrontendSetup.IsCoreFolder(from));
        setup.InstallCore(from);

        Assert.Equal("new", File.ReadAllText(Path.Combine(setup.Folders.Cores, RetroArchGames.Libraries.Core)));
        Assert.Contains("vitasharp_libretro.info", Names(setup.Folders.Info!));
        Assert.Equal(["avcodec"], Names(Path.Combine(setup.Folders.Cores, "ffmpeg")));
        foreach (string library in libraries)
        {
            string installed = Path.Combine(setup.Folders.Cores, library);
            Assert.Equal(overAnOlderCore ? "old" : null, File.Exists(installed) ? File.ReadAllText(installed) : null);
        }
    }

    [Fact]
    public void AGameIsInTheListWithItsNameCoreAndThumbnail()
    {
        FrontendSetup setup = Setup();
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
        FrontendSetup setup = Setup();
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
        FrontendSetup setup = Setup();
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
        FrontendSetup setup = Setup();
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
        FrontendSetup setup = Setup();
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
        FrontendSetup setup = Setup();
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
        FrontendSetup setup = Setup();
        Assert.True(FrontendSetup.NeedsLicense(Package(), out _));
        Assert.Contains(PackageTitle, Assert.Throws<SetupException>(() => setup.InstallGame(Package())).Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Playlist));
    }

    [Fact]
    public void TheFirmwareGoesToTheFolderTheCoreReads()
    {
        FrontendSetup setup = Setup();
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
        FrontendSetup setup = Setup();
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
        Assert.Equal(0, Program.Command(["core"], RetroArchFolders.Read(RetroArch), CoreFolder(), null));
        Assert.Equal(0, Program.Command(["game", Package()], RetroArchFolders.Read(RetroArch), null, PkgInstallTests.Zrif));
        Assert.Single(Games());
        Assert.Equal(2, Program.Command(["games"], null, null, null));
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
        var window = new SetupWindow(RetroArch, CoreFolder(), new RetroArchSearch(), new FrontendMemory(null));
        try
        {
            window.Show();
            Wait(window);
            window.InstallCore();
            Wait(window);
            window.InstallGame(Package(), PkgInstallTests.Zrif);
            Wait(window);
            Assert.Equal(Loc.Format("LibretroGameInstalled", PackageTitle, "Sony - PlayStation Vita"), window.Message.Split("  ")[0]);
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

    /// <summary>A frontend of which nothing is known, from its folder to the game: the person gives two folders, and the
    /// program says which file to open. Nothing on the window, in the help or in the log names one frontend.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public void AFrontendWithoutSettingsOrLists(string language)
    {
        string frontend = Folder("frontend"), cores = Folder("my cores"), system = Folder("my system");
        var memory = new FrontendMemory(Path.Combine(_root, "settings", FrontendMemory.FileName));
        LauncherApp.SetupHeadless();
        Loc.SetLanguage(language);
        SynchronizationContext? before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
        var window = new SetupWindow(null, CoreFolder(), new RetroArchSearch(), memory);
        try
        {
            window.Show();
            Audit(window);
            window.UseFrontend(frontend);
            Audit(window);
            Assert.Equal(Loc.Format("LibretroNotKnown", frontend), window.Message);
            window.UseFolders(cores, null);
            window.UseFolders(null, system);
            window.InstallCore();
            Audit(window);
            Assert.Contains(RetroArchGames.Libraries.Core, Names(cores));
            window.InstallGame(Package(), PkgInstallTests.Zrif);
            Audit(window);
            string game = Path.Combine(system, "VitaSharp", "fs", "ux0", "app", "PCSE00000");
            Assert.True(File.Exists(Path.Combine(game, "eboot.bin")));
            Assert.Contains("eboot.bin", window.Message, StringComparison.Ordinal);
            Assert.Contains(game, window.Message, StringComparison.Ordinal);
            Assert.Empty(Names(frontend)); // no list, pictures or .info file
            Assert.Equal((frontend, cores, system), memory.Load());
            string log = File.ReadAllText(Path.Combine(system, "VitaSharp", FrontendSetup.LogFileName));
            Assert.DoesNotContain("retroarch", log, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            window.Close();
            SynchronizationContext.SetSynchronizationContext(before);
        }

        string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

        static void Audit(SetupWindow window)
        {
            Wait(window);
            Assert.Empty(LayoutAudit.Check(window));
            string[] texts = [window.Title!, .. window.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "")];
            Assert.True(texts.Length > 10);
            Assert.DoesNotContain(texts, text => text.Contains("retroarch", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>The program is for every libretro frontend: none of its texts names one, shown above or not.</summary>
    [Theory]
    [InlineData("Texts.resx")]
    [InlineData("Texts.pt-BR.resx")]
    public void NoTextNamesOneFrontend(string file)
    {
        var texts = XDocument.Load(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Core", "Localization", file)).Root!.Elements("data")
            .Where(text => ((string)text.Attribute("name")!).StartsWith("Libretro", StringComparison.Ordinal)).Select(text => text.Value).ToList();
        Assert.True(texts.Count > 30);
        Assert.DoesNotContain([.. texts, Program.Usage], text => text.Contains("retroarch", StringComparison.OrdinalIgnoreCase));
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

    private FrontendSetup Setup()
    {
        Configure();
        return new FrontendSetup(RetroArchFolders.Read(RetroArch));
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
