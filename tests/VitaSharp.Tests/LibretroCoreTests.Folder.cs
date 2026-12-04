using System.IO.Compression;
using VitaSharp.Core;
using VitaSharp.Core.Io;
using VitaSharp.Core.Package;
using VitaSharp.Libretro;
using VitaSharp.LibretroSetup;

namespace VitaSharp.Tests;

/// <summary>A game the installer unpacked into a folder of the person's, outside the core's own.</summary>
public sealed unsafe partial class LibretroCoreTests
{
    private const string AddOn = "ADDON00000000001";

    /// <summary>The installer's whole way: packages are unpacked into the chosen folder, and the core opens the eboot.bin there
    /// with the game's licence, update and add-on. Its saves do not go there.</summary>
    [Fact]
    public void AGameInAChosenFolderOpensWithItsLicenceUpdateAndAddOn()
    {
        string games = Path.Combine(_root, "my games"), package = Path.Combine(_root, "game.pkg");
        File.WriteAllBytes(package, PkgFixture.Build(PkgInstallTests.ContentId, "Pkg Test", ("eboot.bin", SyntheticTitle.Elf())));
        var installer = new GameInstaller(games);
        installer.Install(package, PkgInstallTests.Zrif);
        installer.Install(Archive("gp", "0000000000000001", "update"));
        installer.Install(Archive("ac", AddOn, "add-on"));
        string game = installer.GameFolder!;
        File.Delete(Path.Combine(game, "sce_sys", "package", "work.bin")); // the other one is where the console keeps it

        Call("retro_init");
        Assert.True(LoadGame(Path.Combine(game, "eboot.bin")), string.Join('\n', s_log));
        Emulator emulator = RetroCore.Emulator!;
        Assert.Equal("update", File.ReadAllText(emulator.Vfs.Resolve("app0:new.txt")!));
        Assert.Equal("add-on", File.ReadAllText(emulator.Vfs.Resolve($"addcont0:{AddOn}/new.txt")!));
        Assert.StartsWith(games, TitleLicense.FindFile(emulator.Options.FsRoot, emulator.AppPath, emulator.TitleId), StringComparison.Ordinal);
        RunUntil(SyntheticTitle.Idle);
        Assert.False(Directory.Exists(Path.Combine(games, "ux0", "user")));
    }

    /// <summary>Only an application in a card's folders outside the core's own has another root; a drive's root is one too.</summary>
    [Fact]
    public void OnlyACardOutsideTheCoresFolderHasItsOwnRoot()
    {
        string drive = Path.GetPathRoot(_root)!, own = Path.Combine(_root, "fs"), onDrive = Path.Combine(drive, "ux0", "app", "PCSE00000");
        Assert.Equal(drive, FirmwareLayout.CardRootOf(own, onDrive));
        Assert.Equal("ux0:app/PCSE00000", FirmwareLayout.HostToGuest(drive, onDrive));
        Assert.Equal(own, FirmwareLayout.CardRootOf(own, Path.Combine(own, "ux0", "app", "PCSE00000")));
        Assert.Equal(own, FirmwareLayout.CardRootOf(own, Path.Combine(_root, "loose game")));
        Assert.Equal(own, FirmwareLayout.CardRootOf(own, ""));
    }

    /// <summary>A game outside the core's folder whose licence and add-ons are in it keeps them.</summary>
    [Fact]
    public void WhatTheGamesCardDoesNotHaveIsInTheCoresFolder()
    {
        string own = Path.Combine(_root, "fs"), game = Path.Combine(_root, "card", "ux0", "app", "PCSE00000");
        string license = Path.Combine(FirmwareLayout.ApplicationLicenses.Host(own, "PCSE00000"), "a.rif");
        Directory.CreateDirectory(Path.GetDirectoryName(license)!);
        File.WriteAllText(license, "");
        Assert.Equal(license, TitleLicense.FindFile(own, game, "PCSE00000"));
        Assert.Equal(FirmwareLayout.AddCont.Host(own, "PCSE00000"), FirmwareLayout.AddCont.OfApplication(own, game, "PCSE00000"));

        string onCard = Directory.CreateDirectory(FirmwareLayout.AddCont.Host(Path.Combine(_root, "card"), "PCSE00000")).FullName;
        Assert.Equal(onCard, FirmwareLayout.AddCont.OfApplication(own, game, "PCSE00000"));
    }

    /// <summary>An update ("gp") or add-on ("ac") of the game, with one file.</summary>
    private string Archive(string category, string label, string text)
    {
        string sfo = Path.Combine(_root, category + ".sfo"), archive = Path.Combine(_root, category + ".vpk");
        DesktopLogicTests.WriteSfo(sfo, ("APP_VER", "01.01"), ("CATEGORY", category), ("CONTENT_ID", "EP0001-PCSE00000_00-" + label),
            ("TITLE", "Pkg Test"), ("TITLE_ID", "PCSE00000"));
        using ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create);
        zip.CreateEntryFromFile(sfo, "sce_sys/param.sfo");
        using var writer = new StreamWriter(zip.CreateEntry("new.txt").Open());
        writer.Write(text);
        return archive;
    }
}
