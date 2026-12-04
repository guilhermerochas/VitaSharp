using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Storage;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The games' save data in the frontend's save folder.</summary>
public sealed unsafe partial class LibretroCoreTests
{
    private const string FirstTitle = "VSTS00001", SecondTitle = "VSTS00021";

    private static nint s_saveDirectory;

    private string MemoryCardSaves => Path.Combine(_root, "VitaSharp", "fs", "ux0", "user", "00", "savedata");

    private string FrontendSaves => Path.Combine(_root, "saves", "VitaSharp", "savedata");

    /// <summary>The game writes savedata0: and the frontend's folder has it, one game after another in the same process;
    /// the second one sees the first one's save data, as on the console.</summary>
    [Fact]
    public void SavesAreInTheFrontendsSaveFolder()
    {
        using var directory = new SaveDirectory(Path.Combine(_root, "saves"));
        OpenGame(FirstTitle);
        Write("savedata0:data/Posição.bin", "first");
        Assert.Equal("first", Read($"ux0:user/00/savedata/{FirstTitle}/data/Posição.bin"));
        Assert.Equal("first", Read($"UX0:/user/00/SaveData/{FirstTitle.ToLowerInvariant()}/data/Posição.bin"));
        Call("retro_unload_game");

        OpenGame(SecondTitle);
        Write("savedata0:data.bin", "second");
        Assert.Equal([FirstTitle, SecondTitle], Titles());
        AppMgr appMgr = RetroCore.Emulator!.Hle.Modules.OfType<AppMgr>().Single();
        uint context = RetroCore.Emulator.Memory.Alloc(0x100, "savedata mount");
        GuestMemory.WriteCString(context, FirstTitle, 16);
        Assert.Equal(0, HleHarness.Call(appMgr, "_sceAppMgrSaveDataAddMount", context));
        Assert.Equal("first", Read("savedata1:data/Posição.bin"));
        Call("retro_unload_game");

        Assert.Equal("first", File.ReadAllText(Path.Combine(FrontendSaves, FirstTitle, "data", "Posição.bin")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(FrontendSaves, SecondTitle, "data.bin")));
        Assert.Empty(Directory.GetFileSystemEntries(MemoryCardSaves));
        Assert.Contains(s_log, line => line.Contains("save data: ", StringComparison.Ordinal) && line.Contains("savedata", StringComparison.Ordinal));
        Assert.DoesNotContain(s_log, line => line.Contains("save data: ", StringComparison.Ordinal)
            && line.Contains($"{Path.DirectorySeparatorChar}{System.Environment.UserName}{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    }

    /// <summary>RetroArch can have one folder per core, with the core's name: the saves stay where they are when that is
    /// turned on or off.</summary>
    [Fact]
    public void AFolderWithTheCoresNameIsTheCoresOwn()
    {
        using var directory = new SaveDirectory(Path.Combine(_root, "saves", "VitaSharp"));
        OpenGame(FirstTitle);
        Write("savedata0:data.bin", "first");
        Assert.True(File.Exists(Path.Combine(FrontendSaves, FirstTitle, "data.bin")));
    }

    /// <summary>A save of an earlier core comes along once, and the old one stays as it was.</summary>
    [Fact]
    public void AnOldSaveIsCopiedWhenItsGameOpens()
    {
        byte[] large = new byte[24 * 1024 * 1024 + 7];
        new Random(5).NextBytes(large);
        string old = Path.Combine(MemoryCardSaves, FirstTitle);
        Directory.CreateDirectory(Path.Combine(old, "sce_sys", "vazia"));
        Directory.CreateDirectory(Path.Combine(old, "Início çã"));
        File.WriteAllBytes(Path.Combine(old, "Início çã", "日本語.bin"), large);
        File.WriteAllText(Path.Combine(old, "slot.dat"), "old");
        var saved = new DateTime(2025, 3, 4, 5, 6, 8, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(old, "slot.dat"), saved);
        WriteSave(MemoryCardSaves, SecondTitle, "other");

        using var directory = new SaveDirectory(Path.Combine(_root, "saves"));
        OpenGame(FirstTitle);
        Assert.Equal("old", Read("savedata0:slot.dat"));
        Assert.Equal(saved, File.GetLastWriteTimeUtc(Path.Combine(FrontendSaves, FirstTitle, "slot.dat")));
        Assert.True(large.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(FrontendSaves, FirstTitle, "Início çã", "日本語.bin"))));
        Assert.True(Directory.Exists(Path.Combine(FrontendSaves, FirstTitle, "sce_sys", "vazia")));

        // the save data of a game that was not opened yet is still seen
        Assert.Equal([FirstTitle, SecondTitle], Titles());
        Assert.Equal("other", Read($"ux0:user/00/savedata/{SecondTitle}/slot.dat"));
        Assert.False(Directory.Exists(Path.Combine(FrontendSaves, SecondTitle)));
        Write("savedata0:slot.dat", "new");
        Call("retro_reset");
        Assert.Equal("new", Read("savedata0:slot.dat"));
        Call("retro_unload_game");

        Assert.Equal("old", File.ReadAllText(Path.Combine(old, "slot.dat")));
        Assert.True(large.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(old, "Início çã", "日本語.bin"))));
        Assert.Equal([FrontendSaves], Directory.GetFileSystemEntries(Path.GetDirectoryName(FrontendSaves)!));
    }

    [Fact]
    public void OfTwoSavesTheFrontendsIsUsedAndNeitherIsChanged()
    {
        WriteSave(MemoryCardSaves, FirstTitle, "old");
        File.WriteAllText(Path.Combine(MemoryCardSaves, FirstTitle, "only-old.dat"), "old");
        WriteSave(FrontendSaves, FirstTitle, "new");

        using var directory = new SaveDirectory(Path.Combine(_root, "saves"));
        OpenGame(FirstTitle);
        Assert.Equal("new", Read("savedata0:slot.dat"));
        Call("retro_unload_game");
        Assert.Equal("new", File.ReadAllText(Path.Combine(FrontendSaves, FirstTitle, "slot.dat")));
        Assert.False(File.Exists(Path.Combine(FrontendSaves, FirstTitle, "only-old.dat")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(MemoryCardSaves, FirstTitle, "slot.dat")));
    }

    /// <summary>The frontend was ended during a copy, and a title's folder without a file is no save.</summary>
    [Fact]
    public void AnInterruptedCopyIsMadeAgain()
    {
        WriteSave(MemoryCardSaves, FirstTitle, "complete");
        WriteSave(FrontendSaves + "-copying", FirstTitle, "com");
        File.WriteAllText(Path.Combine(FrontendSaves + "-copying", FirstTitle, "gone.dat"), "");
        Directory.CreateDirectory(Path.Combine(FrontendSaves, FirstTitle, "sce_sys"));

        using var directory = new SaveDirectory(Path.Combine(_root, "saves"));
        OpenGame(FirstTitle);
        Assert.Equal("complete", Read("savedata0:slot.dat"));
        Assert.False(File.Exists(Path.Combine(FrontendSaves, FirstTitle, "gone.dat")));
        Assert.False(Directory.Exists(FrontendSaves + "-copying"));
    }

    /// <summary>A copy that fails in its middle leaves no save in the frontend's folder: the game goes on with the old one,
    /// and what it saves there is copied the next time.</summary>
    [Fact]
    public void AFailedCopyLeavesTheGameItsOldSave()
    {
        WriteSave(MemoryCardSaves, FirstTitle, "old");
        string inUse = Path.Combine(MemoryCardSaves, FirstTitle, "z.dat");
        File.WriteAllText(inUse, "in use");

        using var directory = new SaveDirectory(Path.Combine(_root, "saves"));
        using (new FileStream(inUse, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            OpenGame(FirstTitle);
            Assert.False(Directory.Exists(Path.Combine(FrontendSaves, FirstTitle)));
            Assert.Contains(s_log, line => line.Contains($"save data of {FirstTitle} not copied", StringComparison.Ordinal));
            Assert.Equal("old", Read("savedata0:slot.dat"));
            Write("savedata0:slot.dat", "played on");
            Call("retro_unload_game");
        }

        OpenGame(FirstTitle);
        Assert.Equal("played on", Read("savedata0:slot.dat"));
        Assert.Equal("in use", File.ReadAllText(Path.Combine(FrontendSaves, FirstTitle, "z.dat")));
    }

    /// <summary>The data of an installed VitaSharp keeps its saves.</summary>
    [Fact]
    public void SharedDataKeepsItsSaves()
    {
        string own = Path.Combine(_root, "VitaSharp"), installed = Path.Combine(_root, "installed");
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(own, DataFolder.PointerFileName), installed);
        string eboot = Path.Combine(SyntheticTitle.Install(Path.Combine(installed, "fs")), "eboot.bin");

        using var directory = new SaveDirectory(Path.Combine(_root, "saves"));
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        Write("savedata0:slot.dat", "shared");
        Assert.True(File.Exists(Path.Combine(installed, "fs", "ux0", "user", "00", "savedata", FirstTitle, "slot.dat")));
        Assert.False(Directory.Exists(Path.Combine(_root, "saves")));
        Assert.Contains(s_log, line => line.Contains("save data: shared", StringComparison.Ordinal));
    }

    /// <summary>No save folder, one that cannot be written, and one inside the installed game, which a new installation of it
    /// replaces: the saves stay on the memory card.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("file")]
    [InlineData("VitaSharp/fs/ux0/app/VSTS00001")]
    public void WithoutAUsableSaveFolderTheSavesStay(string? folder)
    {
        File.WriteAllText(Path.Combine(_root, "file"), "not a folder");
        using var directory = new SaveDirectory(string.IsNullOrEmpty(folder) ? folder : Path.Combine(_root, folder));
        OpenGame(FirstTitle);
        Write("savedata0:slot.dat", "here");
        Assert.True(File.Exists(Path.Combine(MemoryCardSaves, FirstTitle, "slot.dat")));
        Assert.Single(s_log, line => line.Contains("save data: in the system folder", StringComparison.Ordinal));
    }

    private void OpenGame(string titleId)
    {
        string eboot = Path.Combine(SyntheticTitle.Install(Path.Combine(_root, "VitaSharp", "fs"), titleId), "eboot.bin");
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        Call("retro_run");
    }

    private static void WriteSave(string saves, string titleId, string text)
    {
        Directory.CreateDirectory(Path.Combine(saves, titleId));
        File.WriteAllText(Path.Combine(saves, titleId, "slot.dat"), text);
    }

    private static void Write(string guestPath, string text)
    {
        string host = RetroCore.Emulator!.Vfs.Resolve(guestPath, forWrite: true)!;
        Directory.CreateDirectory(Path.GetDirectoryName(host)!);
        File.WriteAllText(host, text);
    }

    private static string Read(string guestPath) => File.ReadAllText(RetroCore.Emulator!.Vfs.Resolve(guestPath)!);

    /// <summary>What a program that lists the save data sees.</summary>
    private static string[] Titles()
    {
        return RetroCore.Emulator!.Vfs.DirectoryEntries("ux0:user/00/savedata/")!.Select(entry => Path.GetFileName(entry)).Order().ToArray();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte SavingEnvironment(uint command, void* data)
    {
        if (command != SaveFolder.EnvironmentGetSaveDirectory)
        {
            delegate* unmanaged[Cdecl]<uint, void*, byte> others = &Environment;
            return others(command, data);
        }

        *(nint*)data = s_saveDirectory;
        return 1;
    }

    /// <summary>The frontend answers this save folder; null as the API allows: no folder.</summary>
    private sealed class SaveDirectory : IDisposable
    {
        public SaveDirectory(string? folder)
        {
            s_saveDirectory = Marshal.StringToCoTaskMemUTF8(folder);
            ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_environment"))((nint)(delegate* unmanaged[Cdecl]<uint, void*, byte>)&SavingEnvironment);
        }

        public void Dispose()
        {
            Call("retro_unload_game");
            ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_environment"))((nint)(delegate* unmanaged[Cdecl]<uint, void*, byte>)&Environment);
            Marshal.FreeCoTaskMem(s_saveDirectory);
            s_saveDirectory = 0;
        }
    }
}
