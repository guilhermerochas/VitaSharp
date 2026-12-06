using System.Globalization;
using VitaSharp.Core.Io;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Package;

/// <summary>
/// Adds the songs copied into ux0:music to the Music application without making its database again. The firmware does
/// it (FW 3.74): sceMusicExportFromFile of libSceMusicExport sends the file to the system's AvMediaService
/// ("avmedia_service:", NPXS10036), which stores its own copy in music0: and adds the song's row in one transaction of
/// meta_gen. The user's file is only read. Runs on a guest thread of the shell, only when the user asks (the launcher).
/// A database error makes that service ask for the recovery, which loses favourites, play counts and playlists: the
/// database is copied before each song, and a request that was not there before is taken back with the copy restored.
/// No row is ever written by VitaSharp.
/// </summary>
public static class MusicImport
{
    /// <summary>The run option the launcher passes (with boot-shell).</summary>
    public const string Option = "--import-music";

    /// <summary>What the database's copy is called, next to it.</summary>
    internal const string BackupSuffix = ".before-import";

    private const uint MusicExportLibrary = 0xF2E30EED, ExportFromFile = 0x08000579;
    private const int PathSize = 0x400, UserPriority = 0x10000100, StackSize = 0x10000, ServiceLaunchFlag = 0x200000;
    /// <summary>libSceMusicExport could not reach the service (it asked the shell for it 20 times, one second apart).</summary>
    private const int ServiceUnavailable = unchecked((int)0x80105305);

    private static readonly string[] s_sideFiles = ["-journal", "-wal"];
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

    /// <summary>
    /// Waits until the services the shell starts at its boot ended and none came for <see cref="BootQuietMs"/> (at most
    /// <see cref="BootWaitMs"/>); false when the emulator stops first. An import that asked for its service while the
    /// daily checker (NPXS10079) still ran was followed by the shell starting that one again and again, until its
    /// SceShellSvc server refused every new client and the Music app crashed at its start.
    /// </summary>
    public static bool WaitBootServices(Func<bool> running, Func<bool> serviceRuns, Action<int> sleep)
    {
        const int Step = 50;
        int quiet = 0;
        for (int waited = 0; running() && waited < BootWaitMs && quiet < BootQuietMs; waited += Step)
        {
            quiet = serviceRuns() ? 0 : quiet + Step;
            sleep(Step);
        }

        return running();
    }

    internal const int BootQuietMs = 5_000, BootWaitMs = 60_000;

    /// <summary>
    /// Called once the shell takes requests: runs <paramref name="start"/> unless the emulator stopped, and notes for F8 how
    /// long after the shell was ready the import started and how many boot services ran then.
    /// </summary>
    public static bool StartWhenShellReady(Func<bool> running, Func<int> bootServices, Action<int> sleep, Action start)
    {
        int waited = 0;
        int runningServices = bootServices();
        if (!WaitBootServices(running, () => bootServices() > 0, ms =>
            {
                waited += ms;
                sleep(ms);
            }))
        {
            return false;
        }

        Note($"music import: started {waited.ToString(CultureInfo.InvariantCulture)} ms after the shell was ready (waited for the boot services), {runningServices.ToString(CultureInfo.InvariantCulture)} boot service(s) running then");
        start();
        return true;
    }

    /// <summary>Starts the import in <paramref name="shell"/> (its home screen is up).</summary>
    public static GuestThread Start(Emulator shell)
    {
        using ProcessScope.Scope scope = ProcessScope.Enter(shell);
        GuestThread thread = shell.Kernel.CreateThread("MusicImport", 0, UserPriority, StackSize, 0, 0);
        thread.HostBody = self => Run(shell, self);
        thread.Start(0, 0);
        return thread;
    }

    private static void Run(Emulator shell, GuestThread self)
    {
        List<(string Guest, long Size)>? songs = MusicLibrary.Unlisted(shell.Options.FsRoot);
        if (songs is not { Count: > 0 })
        {
            Note("music import: nothing to add" + (songs == null ? " (the database cannot be read)" : ""));
            return;
        }

        if (!shell.Linker.TryGetFunctionExport(MusicExportLibrary, ExportFromFile, out uint function))
        {
            Note("music import: the firmware's libSceMusicExport is not loaded in the shell");
            return;
        }

        uint buffer = shell.Memory.Alloc(PathSize * 2, "MusicImport", MemoryRegion.User);
        try
        {
            foreach ((string guest, long size) in songs)
            {
                if (self.Core.StopRequested)
                {
                    break;
                }

                (int result, bool recoveryAsked) = ImportOne(shell.Options.FsRoot, guest, size, path =>
                {
                    GuestMemory.WriteCString(buffer, path, PathSize);
                    return unchecked((int)self.CallGuest(function, buffer, 0, 0, 0, 0, 0, buffer + PathSize, PathSize));
                }, () => shell.Vita.Processes.Any(process => (process.LaunchFlags & ServiceLaunchFlag) != 0));
                if (recoveryAsked || result == ServiceUnavailable)
                {
                    Note("music import: stopped, the songs left stay as they are");
                    break;
                }
            }
        }
        catch (GuestThreadExitException)
        {
        }
        finally
        {
            shell.Memory.Free(buffer);
        }
    }

    /// <summary>One song: the database's copy, the firmware's export, and the check for a new recovery request.
    /// Returns the export's result and whether the firmware asked for a recovery (taken back).</summary>
    internal static (int Result, bool RecoveryAsked) ImportOne(string fsRoot, string guest, long size, Func<string, int> export, Func<bool> serviceRuns)
    {
        string what = $"music import: sceMusicExportFromFile count 1 mode 0 {Path.GetExtension(guest)} of {size.ToString(CultureInfo.InvariantCulture)} bytes, IPC 0x41560013 (blocks) 0x4156000B (register) 0x4156000C (result)";
        int before = MusicLibrary.RowCount(fsRoot);
        string database = MusicLibrary.DatabasePath(fsRoot);
        string request = MusicLibrary.RecoveryRequestPath(fsRoot);
        byte[]? mark = ReadOrNull(database + MusicLibrary.RecoverySuffix);
        byte[]? asked = ReadOrNull(request);
        try
        {
            CopyDatabase(database, database + BackupSuffix);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Note($"{what}: not tried, the database could not be copied first ({e.GetType().Name})");
            return (SceError.ERROR, true);
        }

        int result = export(guest);
        bool marked = Changed(mark, database + MusicLibrary.RecoverySuffix);
        bool requested = Changed(asked, request);
        string recovery = "no recovery request";
        if (marked || requested)
        {
            recovery = $"NEW recovery request ({(marked ? "AVContent.db-corrupt " : "")}{(requested ? "dbr.db-err" : "")}): ";
            try
            {
                WriteBack(mark, database + MusicLibrary.RecoverySuffix);
                WriteBack(asked, request);
                CopyDatabase(database + BackupSuffix, database);
                recovery += "taken back, the database's copy restored";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                recovery += $"NOT taken back ({e.GetType().Name}); the copy is AVContent.db{BackupSuffix}";
            }
        }

        Note($"{what}: 0x{result:X8}, service process {(serviceRuns() ? "running" : "not running")}, tbl_Music {before} -> {MusicLibrary.RowCount(fsRoot)} rows, {recovery}");
        return (result, marked || requested);
    }

    private static bool Changed(byte[]? before, string path) => ReadOrNull(path) is { } now && !(before != null && before.AsSpan().SequenceEqual(now));

    private static byte[]? ReadOrNull(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;

    private static void WriteBack(byte[]? content, string path)
    {
        if (content == null)
        {
            File.Delete(path);
        }
        else
        {
            File.WriteAllBytes(path, content);
        }
    }

    /// <summary>Copies a database with its journals, in place: the service may hold the target open.</summary>
    private static void CopyDatabase(string from, string to)
    {
        CopyInPlace(from, to);
        foreach (string side in s_sideFiles)
        {
            if (File.Exists(from + side))
            {
                CopyInPlace(from + side, to + side);
            }
            else
            {
                File.Delete(to + side);
            }
        }
    }

    private static void CopyInPlace(string from, string to)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = new FileStream(to, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        source.CopyTo(target);
        target.SetLength(target.Position);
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
