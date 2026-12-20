using System.Globalization;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Io;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Package;

/// <summary>
/// Adds the videos copied into ux0:video to the Videos application. The firmware does it (FW 3.74): sceVideoExportFromFile
/// of libSceVideoExport asks the system's AvMediaService (NPXS10036), which MOVES the file it is given into the video
/// folder and adds its row. The user's file is therefore never given to it: each video is copied to a folder of VitaSharp
/// in ux0:temp first (when the disk has room for it), and what is left of the copy is deleted afterwards. Runs on a host
/// thread next to the shell, only when the user asks (the launcher); the export is called on a guest thread of the shell.
/// The database is protected as for the songs (<see cref="MediaDatabaseGuard"/>). No row is ever written by VitaSharp.
/// </summary>
public static class VideoImport
{
    /// <summary>The run option the launcher passes (with boot-shell).</summary>
    public const string Option = "--import-videos";

    /// <summary>What stays free on the disk after a video's copy.</summary>
    internal const ulong DiskReserve = 1UL << 30;

    private const string LibraryName = "SceVideoExport";
    private const uint Library = 0xF0812A7C, ExportFromFile = 0x4F60A3C8;
    private const int UserPriority = 0x10000100, StackSize = 0x10000, ServiceLaunchFlag = 0x200000;
    /// <summary>libSceVideoExport could not reach the service (it asked the shell for it 20 times, one second apart).</summary>
    private const int ServiceUnavailable = unchecked((int)0x80105305);

    private static readonly object s_lock = new();
    private static readonly List<string> s_lines = [];

    /// <summary>The F8 capture's lines: each request of this session (no file names).</summary>
    public static string[] Report()
    {
        lock (s_lock)
        {
            return [.. s_lines];
        }
    }

    /// <summary>Adds every video the Videos application does not list; blocks the calling host thread until it is done.</summary>
    public static void Run(Emulator shell)
    {
        string fsRoot = shell.Options.FsRoot;
        List<(string Guest, long Size)>? videos = VideoLibrary.Unlisted(fsRoot);
        if (videos is not { Count: > 0 })
        {
            Note("video import: nothing to add" + (videos == null ? " (the database cannot be read)" : ""));
            return;
        }

        foreach ((string guest, long _) in videos)
        {
            bool answered = true; // a video not tried does not stop the others
            (int result, bool stop) = ImportOne(fsRoot, guest, copy => Export(shell, copy, out answered),
                () => shell.Vita.Processes.Any(process => (process.LaunchFlags & ServiceLaunchFlag) != 0), HostDisk.Of(fsRoot).Free);
            if (stop || result == ServiceUnavailable || !answered)
            {
                Note("video import: stopped, the videos left stay as they are");
                break;
            }
        }
    }

    /// <summary>One video: its copy in ux0:temp, the firmware's import of the copy, and the copy's end. Returns the export's
    /// result and whether the other videos should not be tried.</summary>
    internal static (int Result, bool Stop) ImportOne(string fsRoot, string guest, Func<string, int> export, Func<bool> serviceRuns, ulong freeBytes)
    {
        var video = new FileInfo(MusicLibrary.HostPath(fsRoot, FirmwareLayout.Video, guest));
        string what = $"video import: sceVideoExportFromFile count 1 mode 0 {VideoLibrary.Describe(video)}, IPC 0x41560007";
        string folder = FirmwareLayout.VideoImportCopies.Host(fsRoot);
        if ((ulong)video.Length + DiskReserve > freeBytes)
        {
            Note($"{what}: not tried, the disk has {freeBytes.ToString(CultureInfo.InvariantCulture)} bytes free for the copy");
            return (SceError.ERROR, false);
        }

        try
        {
            DeleteCopies(folder); // of an import that was cut short
            Directory.CreateDirectory(folder);
            File.Copy(video.FullName, Path.Combine(folder, video.Name));
            int before = VideoLibrary.RowCount(fsRoot);
            (int result, bool stop, string recovery) = MediaDatabaseGuard.Run(fsRoot, VideoLibrary.DatabasePath(fsRoot),
                () => export(FirmwareLayout.VideoImportCopies.Guest(video.Name)));
            Note($"{what}: 0x{result:X8}, service process {(serviceRuns() ? "running" : "not running")}, tbl_VPContent {before} -> {VideoLibrary.RowCount(fsRoot)} rows, {recovery}");
            return (result, stop);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Note($"{what}: not tried, the copy failed ({e.GetType().Name})");
            return (SceError.ERROR, false);
        }
        finally
        {
            DeleteCopies(folder);
        }
    }

    /// <summary>The copies folder is only VitaSharp's.</summary>
    private static void DeleteCopies(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"video import: the copy could not be deleted yet ({e.GetType().Name})");
        }
    }

    /// <summary>Calls the firmware's export for one file on a guest thread of the shell (no answer: the system ended).</summary>
    private static int Export(Emulator shell, string guest, out bool answered)
    {
        int? result = null;
        GuestThread thread;
        using (ProcessScope.Enter(shell))
        {
            thread = shell.Kernel.CreateThread("VideoImport", 0, UserPriority, StackSize, 0, 0);
            thread.HostBody = self => result = CallExport(shell, self, guest);
            thread.Start(0, 0);
        }

        const int Step = 100;
        while (!thread.WaitForExit(Step) && !thread.Core.StopRequested)
        {
        }

        answered = result.HasValue;
        return result ?? SceError.ERROR;
    }

    private static int CallExport(Emulator shell, GuestThread self, string guest)
    {
        if (!TryFindExport(shell, self, out uint function))
        {
            Note("video import: the firmware's libSceVideoExport is not there");
            return SceError.ERROR;
        }

        const int Inputs = MediaExport.VideoInSize, Outputs = MediaExport.VideoOutSize;
        uint buffer = shell.Memory.Alloc(Inputs + Outputs, "VideoImport", MemoryRegion.User);
        try
        {
            GuestMemory.Fill(buffer, 0, Inputs + Outputs);
            GuestMemory.WriteCString(buffer, guest, MediaExport.PathMax);
            return unchecked((int)self.CallGuest(function, buffer, 1, 0, 0, 0, 0, 0, buffer + Inputs));
        }
        finally
        {
            shell.Memory.Free(buffer);
        }
    }

    /// <summary>The shell does not import the library: the first import loads and starts it there, with what it needs.</summary>
    private static bool TryFindExport(Emulator shell, GuestThread self, out uint function)
    {
        if (shell.Linker.TryGetFunctionExport(Library, ExportFromFile, out function))
        {
            return true;
        }

        if (FirmwareLibraries.For(shell.Options.FsRoot, shell.Options.Model).Provider(LibraryName) is not { } provider)
        {
            return false;
        }

        LoadedModule library = shell.LoadModule(provider.VitaPath);
        foreach (LoadedModule module in shell.LoadFirmwareDependencies(library).Append(library))
        {
            if (module.StartEntry != 0)
            {
                self.CallGuest(module.StartEntry, 0, 0);
            }
        }

        return shell.Linker.TryGetFunctionExport(Library, ExportFromFile, out function);
    }

    private static void Note(string line)
    {
        Log.Info(line);
        lock (s_lock)
        {
            s_lines.Add(line);
        }
    }
}
