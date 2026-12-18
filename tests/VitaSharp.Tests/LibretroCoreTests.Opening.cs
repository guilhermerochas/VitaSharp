using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.RetroArch;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>What a person does with only the frontend and the core: opens a game's package, with the firmware in the system
/// folder, and finds the game in the list.</summary>
public sealed unsafe partial class LibretroCoreTests
{
    private const string TitleId = "VSTS00001";
    private static readonly byte[] s_icon = [0x89, 0x50, 0x4E, 0x47, 1];

    private static readonly List<(string Text, int Type, int Progress)> s_messages = [];
    private static nint s_playlistDirectory;
    private static bool s_takesExtendedMessages = true;

    private string Fs => Path.Combine(_root, "VitaSharp", "fs");

    private string Installed => Path.Combine(Fs, "ux0", "app", TitleId);

    private string Playlist => Path.Combine(_root, "playlists", "Sony - PlayStation Vita.lpl");

    [Theory]
    [InlineData("game.vpk", true)]
    [InlineData("game.ZIP", false)]
    public void APackageIsInstalledTheFirstTimeAndOpensAtOnceLater(string name, bool extendedMessages)
    {
        s_takesExtendedMessages = extendedMessages;
        string package = Package(name);
        Open(package);
        Assert.Contains(s_messages, message => message.Text.Contains(SyntheticTitle.Title, StringComparison.Ordinal));
        Call("retro_reset");
        RunUntil(SyntheticTitle.Idle);
        Call("retro_unload_game");

        // the same file again: nothing is written over what is installed
        string mark = Path.Combine(Installed, "mark");
        File.WriteAllText(mark, "");
        Open(package);
        Assert.True(File.Exists(mark));
        Call("retro_unload_game");

        File.SetLastWriteTimeUtc(package, File.GetLastWriteTimeUtc(package).AddHours(1));
        Open(package);
        Assert.False(File.Exists(mark));
        Assert.Equal(2, s_log.Count(line => line.Contains("installing " + TitleId, StringComparison.Ordinal)));
        Assert.DoesNotContain("shutdown", s_calls);
    }

    /// <summary>The installation ended before the frontend's first frame (a small package, a busy computer): the player is
    /// still told which game was installed.</summary>
    [Theory]
    [InlineData("game.vpk", true)]
    [InlineData("game.ZIP", false)]
    public void APackageInstalledBeforeTheFirstFrameIsStillSaid(string name, bool extendedMessages)
    {
        s_takesExtendedMessages = extendedMessages;
        string package = Package(name);
        s_picture = default;
        Call("retro_init");
        Assert.True(LoadGame(package), string.Join('\n', s_log));
        // the frontend's thread comes back only once the installation's thread is done
        while (RetroCore.Opening is { Done: false })
        {
            Thread.Yield();
        }

        RunUntil(SyntheticTitle.Idle);
        Assert.Contains(s_messages, message => message.Text.Contains(SyntheticTitle.Title, StringComparison.Ordinal));
        Assert.Single(s_log, line => line.Contains("installing " + TitleId, StringComparison.Ordinal));
        Assert.DoesNotContain("shutdown", s_calls);
    }

    /// <summary>The frontend ended during the installation: half a game and the installer's own files are there.</summary>
    [Fact]
    public void AnInterruptedInstallationIsDoneAgain()
    {
        string package = Package("game.vpk");
        Directory.CreateDirectory(Installed);
        File.WriteAllText(Path.Combine(Installed, "eboot.bin"), "half");
        string leftover = Path.Combine(Fs, "ux0", VpkInstaller.TemporaryFolder, "x");
        Directory.CreateDirectory(leftover);
        new InstalledPackages(Path.Combine(_root, "VitaSharp")).Start(InstalledPackages.Key(Fs, Installed), package);

        Open(package);
        Assert.False(Directory.Exists(leftover));
    }

    /// <summary>Closing the game while it installs, at any point, leaves it able to open.</summary>
    [Fact]
    public void AGameClosedWhileItInstallsOpensLater()
    {
        string package = Package("game.vpk");
        Call("retro_init");
        Assert.True(LoadGame(package));
        Call("retro_run");
        Call("retro_reset"); // the installation goes on
        Call("retro_unload_game");
        Open(package);
    }

    [Fact]
    public void AGameAnotherProgramInstalledIsNotInstalledOver()
    {
        InstallTitle();
        string mark = Path.Combine(Installed, "mark");
        File.WriteAllText(mark, "");
        Open(Package("game.vpk"));
        Assert.True(File.Exists(mark));
    }

    [Theory]
    [InlineData("work.bin", false)]
    [InlineData("my game.rif", false)]
    [InlineData("my game.txt", true)]
    [InlineData(PkgInstallTests.ContentId + ".RIF", false)]
    [InlineData(PkgInstallTests.ContentId + ".txt", true)]
    public void APkgIsInstalledWithTheLicenseNextToIt(string license, bool text)
    {
        string package = RetailPackage();
        File.WriteAllText(Path.Combine(_root, "my game.zrif"), "not a licence");
        File.WriteAllBytes(Path.Combine(_root, license), text
            ? System.Text.Encoding.UTF8.GetBytes(PkgInstallTests.Zrif + "\r\n") : Zrif.Decode(PkgInstallTests.Zrif));
        Open(package);
        Assert.Contains(s_log, line => line.Contains(text ? "zRIF text" : license[^4..].ToLowerInvariant(), StringComparison.Ordinal));
        Assert.DoesNotContain(s_log, line => line.Contains(PkgInstallTests.Zrif, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APkgWithoutItsLicenseSaysWhatIsMissing(bool another)
    {
        string package = RetailPackage();
        if (another)
        {
            byte[] license = Zrif.Decode(PkgInstallTests.Zrif);
            license[0x10 + 10]++; // of another title
            File.WriteAllBytes(Path.Combine(_root, "work.bin"), license);
        }

        FailToOpen(package);
        Assert.Contains(Loc.Format("CoreLicenseMissing", "Retail", PkgInstallTests.ContentId), s_messages.Select(message => message.Text));
        Assert.False(Directory.Exists(Path.Combine(Fs, "ux0", "app", "PCSE00000")));
    }

    /// <summary>A game card image (.vci or .psv) is opened like a package: the card's game is installed into ux0 with
    /// the licence derived from the card's keys, and opens.</summary>
    [Theory]
    [InlineData("my card.vci")]
    [InlineData("my card.PSV")]
    public void AGameCardImageIsInstalledAndItsGameOpens(string name)
    {
        string card = CardImage(name);
        Open(card);
        Assert.True(File.Exists(Path.Combine(Installed, "eboot.bin")));
        Assert.True(File.Exists(Path.Combine(Installed, "sce_sys", "package", "work.bin")));
        Assert.Contains(s_messages, message => message.Text.Contains(SyntheticTitle.Title, StringComparison.Ordinal));
        Assert.Single(s_log, line => line.Contains("installing " + TitleId, StringComparison.Ordinal));
        Call("retro_unload_game");

        // the same card again opens at once
        Open(card);
        Assert.Single(s_log, line => line.Contains("installing " + TitleId, StringComparison.Ordinal));
        Assert.DoesNotContain("shutdown", s_calls);
    }

    [Fact]
    public void AFileThatIsNoPackageSaysSo()
    {
        string package = Path.Combine(_root, "game.vpk");
        File.WriteAllText(package, "not a package");
        FailToOpen(package);
        Assert.Contains(s_messages, message => message.Text.Contains("game.vpk", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("PSVUPDAT.PUP")]
    [InlineData("VitaSharp/PSVUPDAT.PUP")]
    public void TheFirmwareInTheSystemFolderIsInstalledOnce(string name)
    {
        string update = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(update)!);
        File.WriteAllBytes(update, FirmwareFontsBootTests.SystemUpdatePup());
        Install(InstallTitle());
        Assert.True(Directory.Exists(Path.Combine(Fs, "vs0", "vsh")));
        Assert.Contains(s_log, line => line.Contains("PSVUPDAT.PUP installed", StringComparison.Ordinal));
        Assert.DoesNotContain(Loc.Format("CoreNoFirmware", "PSVUPDAT.PUP"), s_messages.Select(message => message.Text));
        Call("retro_unload_game");

        s_log.Clear();
        Install(InstallTitle());
        Assert.DoesNotContain(s_log, line => line.Contains("PSVUPDAT.PUP installed", StringComparison.Ordinal));
    }

    /// <summary>A damaged file is said, and the game opens as without it.</summary>
    [Fact]
    public void WithoutFirmwareTheGameOpensAndItIsSaidOnce()
    {
        GameOpening.ForgetWarnings();
        string eboot = InstallTitle(), missing = Loc.Format("CoreNoFirmware", "PSVUPDAT.PUP");
        Open(eboot);
        Open(eboot);
        Assert.Single(s_messages, message => message.Text == missing);

        File.WriteAllText(Path.Combine(_root, "PSVUPDAT.PUP"), "damaged");
        Open(eboot);
        Assert.Contains(s_messages, message => message.Text.StartsWith("PSVUPDAT.PUP", StringComparison.Ordinal));
    }

    /// <summary>The game is in the frontend's list with its picture, once, and what others put there stays.</summary>
    [Fact]
    public void TheGameIsInTheFrontendsList()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Playlist)!);
        Directory.CreateDirectory(Path.Combine(_root, "thumbnails"));
        File.WriteAllText(Playlist, """{ "version": "1.5", "items": [ { "path": "/games/other.vpk", "label": "Other", "core_path": "/another" } ] }""");
        string package = Package("game.vpk");
        s_playlistDirectory = Marshal.StringToCoTaskMemUTF8(Path.GetDirectoryName(Playlist)!);
        s_libretroPath = Marshal.StringToCoTaskMemUTF8(Path.Combine(_root, "cores", RetroArchGames.Libraries.Core));
        try
        {
            Open(package);
            JsonArray games = Games();
            Assert.Equal(2, games.Count);
            Assert.Equal("""{"path":"/games/other.vpk","label":"Other","core_path":"/another"}""", games[0]!.ToJsonString());
            Assert.Equal((package, SyntheticTitle.Title), ((string?)games[1]!["path"], (string?)games[1]!["label"]));
            Assert.Equal(Marshal.PtrToStringUTF8(s_libretroPath), (string?)games[1]!["core_path"]);
            Assert.Equal(s_icon, File.ReadAllBytes(Path.Combine(_root, "thumbnails", "Sony - PlayStation Vita", "Named_Boxarts", SyntheticTitle.Title + ".png")));

            // the package is gone: the installed game still opens from the list
            Call("retro_unload_game");
            File.Delete(package);
            Open(Path.Combine(Installed, "eboot.bin"));
            Assert.Equal(Path.Combine(Installed, "eboot.bin"), (string?)Assert.Single(Games(), game => (string?)game!["label"] == SyntheticTitle.Title)!["path"]);
        }
        finally
        {
            Marshal.FreeCoTaskMem(s_playlistDirectory);
            Marshal.FreeCoTaskMem(s_libretroPath);
            s_playlistDirectory = 0;
            s_libretroPath = 0;
            VitaSharp.Core.Media.FFmpegLoader.LibraryFolder = null; // the tests' own copy
        }
    }

    [Fact]
    public void AFrontendThatDoesNotSayWhereItsListsAreHasNoneWritten()
    {
        Open(Package("game.vpk"));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Playlist)));
    }

    [Fact]
    public void TheMessageHasTheLayoutOfTheHeader()
    {
        Assert.Equal(32, sizeof(RetroMessageExt));
        Assert.Equal(28, (int)Marshal.OffsetOf<RetroMessageExt>(nameof(RetroMessageExt.Progress)));
    }

    private JsonArray Games()
    {
        return JsonNode.Parse(File.ReadAllText(Playlist))!["items"]!.AsArray();
    }

    private string Package(string name, string titleId = TitleId)
    {
        string package = Path.Combine(_root, name);
        SyntheticTitle.WriteVpk(package, titleId);
        using ZipArchive archive = ZipFile.Open(package, ZipArchiveMode.Update);
        using Stream icon = archive.CreateEntry("sce_sys/icon0.png").Open();
        icon.Write(s_icon);
        return package;
    }

    /// <summary>A synthetic game card image of the synthetic title (a .psv when the name says so).</summary>
    private string CardImage(string name)
    {
        var files = new Dictionary<string, byte[]>
        {
            [$"app/{TitleId}/eboot.bin"] = SyntheticTitle.Elf(),
            [$"app/{TitleId}/sce_sys/param.sfo"] = SyntheticTitle.ParamSfo(TitleId),
            [$"license/app/{TitleId}/0123456789abcdef0123456789abcdef.rif"] = VciInstallerTests.CardLicense(VciInstallerTests.CardKeys, new byte[16]),
        };
        byte[] vci = VciInstallerTests.Vci(files);
        string card = Path.Combine(_root, name);
        File.WriteAllBytes(card, name.EndsWith(".psv", StringComparison.OrdinalIgnoreCase) ? VciInstallerTests.Psv(vci) : vci);
        return card;
    }

    private string RetailPackage()
    {
        string other = SyntheticTitle.Install(Path.Combine(_root, "other"));
        string package = Path.Combine(_root, "my game.pkg");
        File.WriteAllBytes(package, PkgFixture.Build(PkgInstallTests.ContentId, "Retail", ("eboot.bin", File.ReadAllBytes(Path.Combine(other, "eboot.bin")))));
        return package;
    }

    private static void Open(string path)
    {
        s_picture = default;
        Call("retro_init");
        Assert.True(LoadGame(path), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
    }

    /// <summary>Opens the game and runs frames until everything is installed.</summary>
    private static void Install(string path)
    {
        Call("retro_init");
        Assert.True(LoadGame(path), string.Join('\n', s_log));
        while (RetroCore.Services == null)
        {
            Assert.DoesNotContain("shutdown", s_calls);
            Call("retro_run");
            Thread.Yield();
        }
    }

    private static void FailToOpen(string path)
    {
        Call("retro_init");
        Assert.True(LoadGame(path), string.Join('\n', s_log));
        var hang = Stopwatch.StartNew();
        while (!s_calls.Contains("shutdown"))
        {
            Assert.True(hang.Elapsed < TimeSpan.FromMinutes(3), string.Join('\n', s_log));
            Call("retro_run");
        }

        // the player had the time to read it
        Assert.True(s_calls.Count(call => call == "video") > GameOpening.FailureFrames);
    }

    private static byte AddMessage(uint command, void* data)
    {
        if (command == RetroMessage.EnvironmentSetMessageExt && s_takesExtendedMessages)
        {
            var message = (RetroMessageExt*)data;
            s_messages.Add((Marshal.PtrToStringUTF8((nint)message->Text)!, message->Type, message->Progress));
            return 1;
        }

        if (command == RetroMessage.EnvironmentSetMessage)
        {
            s_messages.Add((Marshal.PtrToStringUTF8((nint)((RetroMessageSimple*)data)->Text)!, 0, -1));
            return 1;
        }

        return 0;
    }
}
