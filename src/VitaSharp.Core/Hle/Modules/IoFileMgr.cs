using System.Collections.Concurrent;
using System.Diagnostics;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>SceIofilemgr (and the SceLibKernel I/O wrappers) over the virtual filesystem.</summary>
public sealed partial class IoFileMgr : HleModule
{
    /// <summary>The user-mode sceIo* calls wait in the thread manager for the I/O to complete; the _sceIo* syscalls and
    /// the kernel exports declare a kernel entry.</summary>
    public override HleCost DefaultCost => HleCost.SchedulerWait;

    const int O_RDONLY = 1, O_WRONLY = 2, O_RDWR = 3, O_APPEND = 0x100, O_CREAT = 0x200, O_TRUNC = 0x400, O_EXCL = 0x800;
    const uint S_IFDIR = 0x1000, S_IFREG = 0x2000, S_RWX = 0x01FF, S_RX = 0x016D;

    sealed class OpenFile
    {
        public required string VitaPath;
        public FileStream? Stream;
        /// <summary>Debug console device index ("ttyN:"), -1 for files.</summary>
        public int Tty = -1;
        /// <summary>I/O priority set with sceIoSetPriority, -1 = inherit the thread/process default.</summary>
        public int Priority = -1;
        /// <summary>A file on a guest driver's mount: its vnode and file object (0: a host file).</summary>
        public uint GuestVnode, GuestFile;
        /// <summary>A partition of a block device ("sdstor0:", <see cref="Host.SdstorDevices"/>), its position and
        /// whether it was opened for writing; null for files.</summary>
        public Host.SdstorWindow? Block;
        public long BlockPosition;
        public bool BlockWritable;

        /// <summary>
        /// Where the read now waiting for its device time (<see cref="IoTiming.Read"/>) started, or -1. The host read is
        /// done before that wait, so the stream is already past it; a state saved meanwhile reissues the call after a
        /// load (the thread is blocked in it), and the saved position must be this one for the reissued read to read
        /// the same bytes again instead of the ones after them (a pre-roll state of Dead Space saved inside the 4.5 MB
        /// read of its game library reissued it at the end of the file: 0 bytes, "could not load").
        /// </summary>
        public long ReadStart = -1;

        /// <summary>The position a save state keeps for this file.</summary>
        public long SavedPosition => ReadStart >= 0 ? ReadStart : Stream?.Position ?? 0;

        /// <summary>The first read of this open file is already in the F8 list of latest calls.</summary>
        public bool FirstReadNoted;

        /// <summary>The file's reads since the boot, every open together (the F8 capture's io_failures.txt); null for
        /// a tty, a block device, a guest driver's file or past <see cref="Io.IoFailureLog.MaxFiles"/> files.</summary>
        public Io.IoFailureLog.FileReads? Reads;
    }

    sealed class OpenDir
    {
        public required string[] Entries;
        public int Index;
        /// <summary>A directory on a guest driver's mount: its vnode and file object (0: a host folder).</summary>
        public uint GuestVnode, GuestFile;
        /// <summary>The folder is on a read-only mount: its entries report no write permission.</summary>
        public bool ReadOnly;
    }

    readonly ConcurrentDictionary<int, OpenFile> _files = new();
    readonly ConcurrentDictionary<int, OpenDir> _dirs = new();
    int _nextFd = 0x100;

    public long BytesRead;

    Fios2User? _fios;

    string? HostPath(string path, bool write = false)
    {
        _fios ??= Emu.Hle.Modules.OfType<Fios2User>().FirstOrDefault();
        if (_fios != null) path = _fios.Resolve(path);
        var r = Emu.Vfs.Resolve(path, write);
        if (r == null)
        {
            Log.Warn($"IO: unmapped path '{path}'");
        }
        else if (write)
        {
            // a write, a removal, a new folder or a rename: the device's used space is counted again at its next question
            DeviceUsage.Changed(r);
        }

        return r;
    }

    /// <summary>
    /// The shell loads a title's LiveArea page from its contents (vs0:app/ID/sce_sys/livearea/contents/... for system
    /// apps, ur0:appmeta/ID/livearea/contents/... for installed titles) when it opens that page: the title becomes the
    /// shell's current LiveArea for the diagnostics (<see cref="Kernel.VitaSystem.ShellLiveArea"/>, Gravar tudo's
    /// "where"). Only the path is looked at; the title's name is read from its param.sfo once per change.
    /// </summary>
    void NoteShellLiveArea(string path)
    {
        int i = path.IndexOf("/livearea/contents/", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return;
        string head = path[..i];
        if (head.EndsWith("/sce_sys", StringComparison.OrdinalIgnoreCase)) head = head[..^8];
        string id = head[(head.LastIndexOfAny(['/', ':']) + 1)..];
        if (id.Length != 9 || Emu.Vita.ShellLiveArea?.TitleId == id) return;
        string title = Package.InstalledContent.TitleName(p => Emu.Vfs.Resolve(p), id);
        Emu.Vita.NoteShellLiveArea(id, title);
    }

    /// <summary>The path calls that failed since the boot (the F8 capture's io_failures.txt).</summary>
    public Io.IoFailureLog Failures { get; } = new();

    [Hle("sceIoOpen")]
    [Hle("ksceIoOpen", Cost = HleCost.KernelEntry)]
    internal int sceIoOpen(string path, int flags, int mode)
    {
        return Failures.Note("sceIoOpen", path, sceIoOpenCore(path, flags, mode));
    }

    private int sceIoOpenCore(string path, int flags, int mode)
    {
        // the libc opens tty0:/tty1: as stdin/stdout/stderr; on retail the open succeeds and output is discarded
        if (Io.Vfs.IsTty(path, out int tty))
        {
            int tfd = Interlocked.Increment(ref _nextFd);
            _files[tfd] = new OpenFile { VitaPath = path, Tty = tty };
            return tfd;
        }
        if (ResolveGuestMount(path, out string guestPath) is { } guestMount)
        {
            return GuestOpen(guestMount, path, guestPath, flags, mode);
        }

        if (Host.SdstorDevices.IsSdstorPath(path))
        {
            return OpenBlockDevice(path, flags);
        }

        // the walk the vfs makes before the open (a hook on ksceVopLookup sees it)
        int walk = HostWalk(ref path);
        if (walk < 0)
        {
            return walk;
        }

        if ((flags & (O_WRONLY | O_CREAT | O_TRUNC | O_APPEND)) != 0 && IsReadOnlyDevice(path))
        {
            return IO_EROFS;
        }

        if (Emu.IsShell) NoteShellLiveArea(path);
        var host = HostPath(path, (flags & O_WRONLY) != 0);
        if (host == null) return SceError.IO_ENOENT;
        if (Directory.Exists(host)) return SceError.IO_EISDIR;
        bool write = (flags & O_WRONLY) != 0;
        FileMode fm;
        if ((flags & O_CREAT) != 0)
            fm = (flags & O_EXCL) != 0 ? FileMode.CreateNew : (flags & O_TRUNC) != 0 ? FileMode.Create : FileMode.OpenOrCreate;
        else fm = (flags & O_TRUNC) != 0 ? FileMode.Truncate : FileMode.Open;
        try
        {
            if (fm != FileMode.Open && fm != FileMode.Truncate && !Directory.Exists(Path.GetDirectoryName(host)))
            {
                // the Vita creates no directories on open: a file in a missing folder is ENOENT. The Email app
                // relies on it (it writes ux0:email/app/email_param.ini before checking its database; with the folder
                // made here it then found ux0:email without its email_id.dat and reported a database "from another PS
                // Vita"). The device root and its top-level folders (ux0:data, savedata0:sce_sys...) exist on a
                // unit but not always on the host yet: those are still made.
                if (Io.Vfs.Split(path).rel.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Length > 2)
                    return SceError.IO_ENOENT;
                Directory.CreateDirectory(Path.GetDirectoryName(host)!);
            }
            var fs = new FileStream(host, fm, write ? ((flags & O_RDONLY) != 0 ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess); // per-open buffer: games open files continuously (larger reads bypass it)
            if ((flags & O_APPEND) != 0) fs.Seek(0, SeekOrigin.End);
            int fd = Interlocked.Increment(ref _nextFd);
            _files[fd] = new OpenFile { VitaPath = path, Stream = fs, Reads = Failures.NoteOpened(path, fs.Length) };
            Capture.CaptureHooks.Files?.Opened(Emu, path, host);
            if (Input.InputWaitMonitor.Active)
            {
                Input.InputWaitMonitor.FileOpened(path);
            }

            Log.Debug($"sceIoOpen({path}, 0x{flags:X}) = {fd}");
            return fd;
        }
        catch (FileNotFoundException) { Log.Debug($"sceIoOpen({path}): not found"); return SceError.IO_ENOENT; }
        catch (DirectoryNotFoundException) { Log.Debug($"sceIoOpen({path}): not found"); return SceError.IO_ENOENT; }
        catch (IOException) when (fm == FileMode.CreateNew && File.Exists(host)) { return SceError.IO_EEXIST; }
        catch (UnauthorizedAccessException) { return SceError.IO_EACCES; }
        catch (IOException e)
        {
            // a guest path the host cannot represent (e.g. a second "dev:" inside the path, which Windows rejects as
            // invalid syntax) names no file on the Vita either: fail the open instead of crashing the thread
            Log.Debug($"sceIoOpen({path}): host error {e.Message}");
            return SceError.IO_ENOENT;
        }
    }

    [Hle]
    [Hle("sceIoClose2")] // SceLibKernel "v2" wrapper: no header, assumed to take the same argument
    [Hle("ksceIoClose", Cost = HleCost.KernelEntry)]
    internal int sceIoClose(int fd)
    {
        if (fd is >= 0x10 and <= 0x12) return 0;
        if (!_files.TryRemove(fd, out var f)) return SceError.IO_EBADF;
        if (f.GuestFile != 0)
        {
            return GuestClose(f);
        }

        string? written = f.Stream is { CanWrite: true } stream ? stream.Name : null;
        f.Stream?.Dispose();
        if (written != null)
        {
            // what the file took once written (it was open for writing when the open marked the device changed)
            DeviceUsage.Changed(written);
        }

        return 0;
    }

    [Hle]
    [Hle("sceIoRead2")] // SceLibKernel "v2" wrapper: no header, assumed to take the same arguments
    [Hle("ksceIoRead", Cost = HleCost.KernelEntry)]
    internal int sceIoRead(int fd, uint buf, uint size)
    {
        if (fd is >= 0x10 and <= 0x12) return 0; // no console input: EOF
        if (_files.TryGetValue(fd, out var t) && t.Tty >= 0) return 0;
        if (t is { GuestFile: not 0 })
        {
            return GuestTransfer(t, 0x10, buf, size);
        }

        if (t is { Block: not null })
        {
            return BlockTransfer(t, buf, size, write: false);
        }

        if (!_files.TryGetValue(fd, out var f) || f.Stream == null) return SceError.IO_EBADF;
        int n;
        long pos;
        // the hitch ledger counts the host read only: the device model's wait below (IoTiming) blocks this thread off
        // its core, as a read on the Vita does, and the other threads go on; counted, a streaming thread's modelled
        // reads were the "cause" of every frame and hid the real stall (a 98 ms shader stall shown as fileIo 134 ms)
        long readStart = Stopwatch.GetTimestamp();
        using (FrameLedger.Time(FrameLedger.Cat.FileIo))
        {
            lock (f)
            {
                pos = f.Stream.Position;
                using var landing = new DirtyPages.BulkWrite(buf, (int)size);
                n = ReadFully(new StreamRead(f.Stream), landing.Span, pos, f.VitaPath);
                Capture.CaptureHooks.Files?.Read(Emu, f.VitaPath, f.Stream.Length, pos, landing.Span[..Math.Max(n, 0)]);
                NoteFirstRead(f, "sceIoRead", pos, size, n, buf);
                f.Reads?.Read(pos, size, n);
                DirtyPages.MarkRange(buf, (uint)Math.Max(n, 0)); // again after the data landed: a long read can span a dirty-page sweep
                Interlocked.Add(ref BytesRead, n);
            }
        }
        if (BootPhases.Recording)
        {
            BootPhases.FileRead(f.VitaPath, n, Stopwatch.GetTimestamp() - readStart);
        }

        if (Input.InputWaitMonitor.Active)
        {
            Input.InputWaitMonitor.FileRead(n);
        }

        f.ReadStart = pos;
        try
        {
            IoTiming.Read(f, pos, n);
        }
        finally
        {
            f.ReadStart = -1;
        }

        return n;
    }

    /// <summary>A guest's stdout/stderr write as a log line (a licence dump in it is redacted:
    /// <see cref="GuestOutputRedactor"/>); the guest still gets the whole write.</summary>
    void LogGuestOutput(string prefix, uint buf, uint size)
    {
        string text = System.Text.Encoding.UTF8.GetString(GuestMemory.ReadSpan(buf, (int)size));
        if (GuestOutputRedactor.For(Emu).Filter(text) is { } logged)
        {
            Log.Info(prefix + logged.TrimEnd('\n'));
        }
    }

    [Hle]
    [Hle("sceIoWrite2")] // SceLibKernel "v2" wrapper: no header, assumed to take the same arguments
    internal int sceIoWrite(int fd, uint buf, uint size)
    {
        if (fd is 0x11 or 0x12)
        {
            LogGuestOutput("[guest stdout] ", buf, size);
            return (int)size;
        }
        if (_files.TryGetValue(fd, out var tf) && tf.Tty >= 0)
        {
            LogGuestOutput(tf.Tty == 1 ? "[guest stderr] " : "[guest stdout] ", buf, size);
            return (int)size;
        }
        if (tf is { GuestFile: not 0 })
        {
            return GuestTransfer(tf, 0x14, buf, size);
        }

        if (tf is { Block: not null })
        {
            return BlockTransfer(tf, buf, size, write: true);
        }

        if (!_files.TryGetValue(fd, out var f) || f.Stream == null) return SceError.IO_EBADF;
        lock (f)
        {
            f.Stream.Write(GuestMemory.ReadSpan(buf, (int)size));
            BootPhases.FileWritten(f.VitaPath, size);
            return (int)size;
        }
    }

    [Hle]
    [Hle("ksceIoLseek", Cost = HleCost.KernelEntry)]
    internal long sceIoLseek(
int fd, long offset, int whence)
    {
        if (_files.TryGetValue(fd, out var guest) && guest.GuestFile != 0)
        {
            int waited = WaitForFileMedia(guest.GuestFile);
            if (waited < 0)
            {
                return waited;
            }

            return ksceVopLseekThroughEntry(guest.GuestVnode, guest.GuestFile, (uint)offset, (uint)(offset >> 32), (uint)whence);
        }

        if (guest is { Block: not null })
        {
            return BlockSeek(guest, offset, whence);
        }

        if (!_files.TryGetValue(fd, out var f) || f.Stream == null) return SceError.IO_EBADF;
        lock (f) return f.Stream.Seek(offset, (SeekOrigin)whence);
    }

    [Hle] int sceIoLseek32(int fd, int offset, int whence) => (int)sceIoLseekThroughEntry(fd, offset, whence);

    private readonly struct StreamRead(Stream stream) : IHostFileRead
    {
        public int Read(Span<byte> destination, long offset) => stream.Read(destination);
    }

    private readonly struct HandleRead(Microsoft.Win32.SafeHandles.SafeFileHandle handle) : IHostFileRead
    {
        public int Read(Span<byte> destination, long offset) => RandomAccess.Read(handle, destination, offset);
    }

    /// <summary>Host reads that returned less than asked before the end of the file and were completed (the first
    /// ones are logged).</summary>
    internal static long ShortHostReads;

    /// <summary>
    /// A read of a regular file on the Vita returns the bytes asked for, or all that is left before the end of the
    /// file: a game reads a whole bank or stream in one call and uses the buffer without checking the count (Dead
    /// Space reads its 5.5 MB menu theme in one sceIoRead). A host read(2) may legally return less (Linux and
    /// Android, FUSE storage such as /sdcard; Windows reads regular files whole), and the rest of the guest buffer
    /// stayed as it was. The host is read again until the request is filled or the file ends (a read of 0).
    /// </summary>
    internal static int ReadFully<T>(T reader, Span<byte> destination, long offset, string path) where T : IHostFileRead
    {
        int total = 0;
        int first = -1;
        while (total < destination.Length)
        {
            int n = reader.Read(destination[total..], offset + total);
            if (first < 0)
            {
                first = n;
            }

            if (n <= 0)
            {
                break;
            }

            total += n;
        }

        if (first >= 0 && first < total)
        {
            long count = Interlocked.Increment(ref ShortHostReads);
            if (Util.DebugMode.ShouldLog((int)Math.Min(count, int.MaxValue)))
            {
                Log.Info($"sceIoRead({path}): the host read returned {first} of {destination.Length} bytes; read again to {total} (as the Vita does) (#{count})");
            }
        }

        return total;
    }

    /// <summary>
    /// The first read of an open file goes into the F8 list of latest calls (io_failures.txt): where it read, how much
    /// it asked and got, the file's length and its first four bytes. A guest that rejects a file it opened (the PSM
    /// edata library's 0x808F032F: fewer than 0x280 header bytes, or no "PSSE"/"PSME" version 1 header) shows there
    /// what it was given; once per open, so a streaming file costs one compare per read. A PSSE file read from its start
    /// also says whether its ICV table (0x280) is set: one left zero is refused by the edata Read with 0x808F03A5.
    /// </summary>
    private void NoteFirstRead(OpenFile file, string function, long offset, uint asked, int result, uint buf)
    {
        if (file.FirstReadNoted)
        {
            return;
        }

        file.FirstReadNoted = true;
        long length = file.Stream?.Length ?? -1;
        ReadOnlySpan<byte> head = result > 0 ? GuestMemory.ReadSpan(buf, Math.Min(result, 4)) : [];
        string detail = "";
        if (offset == 0 && file.Stream != null && length >= Package.PsseFile.HeaderSize && Package.PsseFile.HasPsseMagic(head))
        {
            Span<byte> table = stackalloc byte[Package.PsseFile.IcvTableSize];
            if (RandomAccess.Read(file.Stream.SafeFileHandle, table, Package.PsseFile.IcvTableOffset) == table.Length)
            {
                detail = Package.PsseFile.DescribeIcvTable(table);
            }
        }

        Failures.NoteFirstRead(function, file.VitaPath, offset, asked, length, head, result, detail);
    }

    [Hle]
    internal int sceIoPread(int fd, uint buf, uint size, long offset)
    {
        if (_files.TryGetValue(fd, out OpenFile? block) && block.Block != null)
        {
            return BlockRead(block, buf, size, offset);
        }

        if (!_files.TryGetValue(fd, out var f) || f.Stream == null) return SceError.IO_EBADF;
        int n;
        // the host read only, as in sceIoRead: the device model's wait is not a hitch of the frame
        long readStart = Stopwatch.GetTimestamp();
        using (FrameLedger.Time(FrameLedger.Cat.FileIo))
        {
            using var landing = new DirtyPages.BulkWrite(buf, (int)size);
            n = ReadFully(new HandleRead(f.Stream.SafeFileHandle), landing.Span, offset, f.VitaPath);
            Capture.CaptureHooks.Files?.Read(Emu, f.VitaPath, f.Stream.Length, offset, landing.Span[..Math.Max(n, 0)]);
            NoteFirstRead(f, "sceIoPread", offset, size, n, buf);
            f.Reads?.Read(offset, size, n);
            DirtyPages.MarkRange(buf, (uint)Math.Max(n, 0)); // again after the data landed: a long read can span a dirty-page sweep
            Interlocked.Add(ref BytesRead, n);
        }
        if (BootPhases.Recording)
        {
            BootPhases.FileRead(f.VitaPath, n, Stopwatch.GetTimestamp() - readStart);
        }

        if (Input.InputWaitMonitor.Active)
        {
            Input.InputWaitMonitor.FileRead(n);
        }

        IoTiming.Read(f, offset, n);
        return n;
    }

    [Hle]
    internal int sceIoPwrite(int fd, uint buf, uint size, long offset)
    {
        if (_files.TryGetValue(fd, out OpenFile? block) && block.Block != null)
        {
            return BlockWrite(block, buf, size, offset);
        }

        if (!_files.TryGetValue(fd, out var f) || f.Stream == null) return SceError.IO_EBADF;
        RandomAccess.Write(f.Stream.SafeFileHandle, GuestMemory.ReadSpan(buf, (int)size), offset);
        BootPhases.FileWritten(f.VitaPath, size);
        return (int)size;
    }

    /// <summary>Flushes every file open on the device ("savedata0:", "ux0:") to the host disk; flags are ignored.</summary>
    [Hle("sceIoSync")]
    int sceIoSync(uint device, int flag)
    {
        if (device == 0) return SceError.IO_EINVAL;
        return DoSync(GuestMemory.ReadCString(device));
    }

    /// <summary>The process ended and its threads are gone: its open files are written out and closed now, not when the
    /// host collects them.</summary>
    internal void CloseHostFiles()
    {
        foreach (OpenFile file in _files.Values)
        {
            if (file.Stream == null)
            {
                continue;
            }

            lock (file)
            {
                try
                {
                    file.Stream.Dispose();
                }
                catch (IOException e)
                {
                    Log.Warn($"{file.VitaPath}: not written out at the end ({e.GetType().Name})");
                }
            }
        }
    }

    int DoSync(string device)
    {
        var (dev, _) = Io.Vfs.Split(device);
        if (dev.Length == 0) dev = device.TrimEnd(':');
        foreach (var f in _files.Values)
        {
            if (f.Stream == null || !Io.Vfs.Split(f.VitaPath).device.Equals(dev, StringComparison.OrdinalIgnoreCase)) continue;
            lock (f) { try { f.Stream.Flush(true); } catch (ObjectDisposedException) { } }
        }
        return 0;
    }

    [Hle]
    internal int sceIoSyncByFd(int fd, int flag)
    {
        if (!_files.TryGetValue(fd, out var f)) return IsSpecialFd(fd) ? 0 : SceError.IO_EBADF;
        if (f.Stream != null) lock (f) f.Stream.Flush(true);
        return 0;
    }

    /// <summary>stdio fds (0x10-0x12) handed out by sceKernelGetStdin/out/err.</summary>
    static bool IsSpecialFd(int fd) => fd is >= 0x10 and <= 0x12;

    [Hle]
    internal int sceIoRemove(string path)
    {
        return Failures.Note("sceIoRemove", path, sceIoRemoveCore(path));
    }

    private int sceIoRemoveCore(string path)
    {
        if (ResolveGuestMount(path, out string guestPath) is { } guestMount)
        {
            return GuestRemove(guestMount, guestPath, directoryToo: false);
        }

        int walk = HostWalk(ref path);
        if (walk < 0)
        {
            return walk;
        }

        if (IsReadOnlyDevice(path))
        {
            return IO_EROFS;
        }

        var host = HostPath(path, true);
        if (host == null || !File.Exists(host)) return SceError.IO_ENOENT;
        try
        {
            File.Delete(host);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return HostError(e, path);
        }

        return 0;
    }

    [Hle]
    internal int sceIoMkdir(string path, int mode)
    {
        return Failures.Note("sceIoMkdir", path, sceIoMkdirCore(path, mode));
    }

    private int sceIoMkdirCore(string path, int mode)
    {
        if (ResolveGuestMount(path, out string guestPath) is { } guestMount)
        {
            return GuestMkdir(guestMount, guestPath, mode);
        }

        int walk = HostWalk(ref path);
        if (walk < 0)
        {
            return walk;
        }

        if (IsReadOnlyDevice(path))
        {
            return IO_EROFS;
        }

        var host = HostPath(path, true);
        if (host == null) return SceError.IO_ENOENT;
        if (Directory.Exists(host) || File.Exists(host)) return SceError.IO_EEXIST;
        try
        {
            Directory.CreateDirectory(host);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return HostError(e, path);
        }

        return 0;
    }

    [Hle]
    internal int sceIoRmdir(string path)
    {
        return Failures.Note("sceIoRmdir", path, sceIoRmdirCore(path));
    }

    private int sceIoRmdirCore(string path)
    {
        if (ResolveGuestMount(path, out string guestPath) is { } guestMount)
        {
            return GuestRemove(guestMount, guestPath, directoryToo: true);
        }

        int walk = HostWalk(ref path);
        if (walk < 0)
        {
            return walk;
        }

        if (IsReadOnlyDevice(path))
        {
            return IO_EROFS;
        }

        var host = HostPath(path, true);
        if (host == null || !Directory.Exists(host)) return SceError.IO_ENOENT;
        if (Directory.EnumerateFileSystemEntries(host).Any())
        {
            return SceError.IO_ENOTEMPTY;
        }

        try
        {
            Directory.Delete(host);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return HostError(e, path);
        }

        return 0;
    }

    [Hle]
    internal int sceIoRename(string oldPath, string newPath)
    {
        int result = sceIoRenameCore(oldPath, newPath);
        return Failures.Note("sceIoRename", oldPath + " -> " + newPath, result);
    }

    private int sceIoRenameCore(string oldPath, string newPath)
    {
        // iofilemgr walks the old path, then the new one
        int walk = HostWalk(ref oldPath);
        if (walk < 0)
        {
            return walk;
        }

        walk = HostWalk(ref newPath);
        if (walk < 0)
        {
            return walk;
        }

        if (IsReadOnlyDevice(oldPath) || IsReadOnlyDevice(newPath))
        {
            return IO_EROFS;
        }

        var a = HostPath(oldPath, true);
        var b = HostPath(newPath, true);
        if (a == null || b == null) return SceError.IO_ENOENT;
        bool isFile = File.Exists(a);
        if (!isFile && !Directory.Exists(a))
        {
            return SceError.IO_ENOENT;
        }

        // FW 3.74: a target that exists already, file or folder, is EEXIST and nothing is replaced. The shell relies
        // on it: it writes a file under a temporary name, renames it over the old one and, on 0x80010011, removes the
        // old one and renames again (shell.self, the function before 0x8123360E). A rename that only changes the case
        // of a name names the same entry on the Vita's case-insensitive exFAT (and on a Windows or macOS host)
        bool sameEntry = string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        if (!sameEntry && (File.Exists(b) || Directory.Exists(b)))
        {
            return SceError.IO_EEXIST;
        }

        try
        {
            if (isFile)
            {
                File.Move(a, b);
            }
            else
            {
                Directory.Move(a, b);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return HostError(e, newPath);
        }

        return 0;
    }

    const int IO_EIO = unchecked((int)0x80010005);

    /// <summary>
    /// The SCE error for a host file operation that failed under a guest call (a folder the host does not let the
    /// emulator change, a file another program holds, a full disk, a parent folder missing on the host): the guest
    /// sees a failed call, as it would on the console for a storage error, instead of its thread ending with the
    /// host's exception (an exception here crashed the calling thread: the shell's, while it copies a title's
    /// metadata into ur0:appmeta or renames its databases).
    /// </summary>
    static int HostError(Exception e, string guestPath)
    {
        int error = e switch
        {
            FileNotFoundException or DirectoryNotFoundException => SceError.IO_ENOENT,
            UnauthorizedAccessException => SceError.IO_EACCES,
            _ => IO_EIO,
        };
        Log.Warn($"IO: host error on '{guestPath}': {e.GetType().Name}: {e.Message} (0x{error:X8} to the guest)");
        return error;
    }

    [Hle]
    internal int sceIoDopen(string path)
    {
        return Failures.Note("sceIoDopen", path, sceIoDopenCore(path));
    }

    private int sceIoDopenCore(string path)
    {
        if (ResolveGuestMount(path, out string guestPath) is { } guestMount)
        {
            return GuestDopen(guestMount, guestPath);
        }

        int walk = HostWalk(ref path);
        if (walk < 0)
        {
            return walk;
        }

        _fios ??= Emu.Hle.Modules.OfType<Fios2User>().FirstOrDefault();
        string resolved = _fios != null ? _fios.Resolve(path) : path;
        // app0 with an update lists both layers (Vfs.DirectoryEntries)
        if (Emu.Vfs.DirectoryEntries(resolved) is not { } entries)
        {
            if (Emu.Vfs.Resolve(resolved) == null)
            {
                Log.Warn($"IO: unmapped path '{resolved}'");
            }

            return SceError.IO_ENOENT;
        }

        int fd = Interlocked.Increment(ref _nextFd);
        _dirs[fd] = new OpenDir { Entries = entries, ReadOnly = IsReadOnlyDevice(path) };
        // the capture lists the folder the path resolves to (with an update, the update's layer)
        if (Emu.Vfs.Resolve(resolved) is { } host && Directory.Exists(host))
        {
            Capture.CaptureHooks.Files?.Listed(Emu, path, host);
        }
        return fd;
    }

    [Hle]
    internal int sceIoDread(int fd, uint dirent)
    {
        if (!_dirs.TryGetValue(fd, out var d)) return SceError.IO_EBADF;
        if (d.GuestFile != 0)
        {
            int waited = WaitForFileMedia(d.GuestFile);
            if (waited < 0)
            {
                return waited;
            }

            return ksceVopDreadThroughEntry(d.GuestVnode, d.GuestFile, dirent);
        }

        if (d.Index >= d.Entries.Length) return 0;
        var e = d.Entries[d.Index++];
        GuestMemory.Span(dirent, 352).Clear();
        WriteStat(dirent, e, d.ReadOnly);
        GuestMemory.WriteCString(dirent + 88, Path.GetFileName(e), 256);
        return 1;
    }

    [Hle]
    internal int sceIoDclose(int fd)
    {
        if (!_dirs.TryRemove(fd, out OpenDir? directory))
        {
            return SceError.IO_EBADF;
        }

        return directory.GuestFile != 0 ? GuestDclose(directory) : 0;
    }

    static void WriteDateTime(uint p, DateTime t)
    {
        GuestMemory.Write(p, (ushort)t.Year);
        GuestMemory.Write(p + 2, (ushort)t.Month);
        GuestMemory.Write(p + 4, (ushort)t.Day);
        GuestMemory.Write(p + 6, (ushort)t.Hour);
        GuestMemory.Write(p + 8, (ushort)t.Minute);
        GuestMemory.Write(p + 10, (ushort)t.Second);
        GuestMemory.W32(p + 12, (uint)(t.Ticks % TimeSpan.TicksPerSecond / 10));
    }

    /// <summary>The SceIoStat of a host file or folder. On a read-only mount the mode has no write permission
    /// (r-x for owner, group and others), as the kernel reports it there; elsewhere rwx.</summary>
    static void WriteStat(uint stat, string host, bool readOnly)
    {
        bool dir = Directory.Exists(host);
        var info = dir ? (FileSystemInfo)new DirectoryInfo(host) : new FileInfo(host);
        GuestMemory.W32(stat, (dir ? S_IFDIR : S_IFREG) | (readOnly ? S_RX : S_RWX));
        GuestMemory.W32(stat + 4, dir ? 0x10u : 0x20u);
        GuestMemory.Write(stat + 8, dir ? 0L : ((FileInfo)info).Length);
        WriteDateTime(stat + 16, info.CreationTime);
        WriteDateTime(stat + 32, info.LastAccessTime);
        WriteDateTime(stat + 48, info.LastWriteTime);
    }

    [Hle]
    internal int sceIoGetstat(string path, uint stat)
    {
        return Failures.Note("sceIoGetstat", path, sceIoGetstatCore(path, stat));
    }

    private int sceIoGetstatCore(string path, uint stat)
    {
        if (ResolveGuestMount(path, out string guestPath) is { } guestMount)
        {
            return GuestGetstat(guestMount, guestPath, stat);
        }

        int walk = HostWalk(ref path);
        if (walk < 0)
        {
            return walk;
        }

        var host = HostPath(path);
        if (host == null || (!File.Exists(host) && !Directory.Exists(host))) return SceError.IO_ENOENT;
        GuestMemory.Span(stat, 88).Clear();
        WriteStat(stat, host, IsReadOnlyDevice(path));
        Capture.CaptureHooks.Files?.Opened(Emu, path, host);
        return 0;
    }

    [Hle]
    internal int sceIoGetstatByFd(int fd, uint stat)
    {
        if (_files.TryGetValue(fd, out var guest) && guest.GuestFile != 0)
        {
            int waited = WaitForFileMedia(guest.GuestFile);
            if (waited < 0)
            {
                return waited;
            }

            return ksceVopFgetstatThroughEntry(guest.GuestVnode, guest.GuestFile, stat);
        }

        if (!_files.TryGetValue(fd, out var f) || f.Stream == null) return SceError.IO_EBADF;
        GuestMemory.Span(stat, 88).Clear();
        WriteStat(stat, f.Stream.Name, IsReadOnlyDevice(f.VitaPath));
        return 0;
    }

    const int SCE_CST_MODE = 0x01, SCE_CST_SIZE = 0x04, SCE_CST_CT = 0x08, SCE_CST_AT = 0x10, SCE_CST_MT = 0x20;
    const uint SCE_S_IWUSR = 0x80; // 0200
    /// <summary>EROFS (newlib errno 30), used for read-only mounts.</summary>
    const int IO_EROFS = unchecked((int)0x8001001E);
    static readonly string[] ReadOnlyDevices = ["app0", "vs0", "os0"];

    /// <summary>The vsh mount ids of the system partitions a mount with read-write permission makes writable.</summary>
    internal const uint MountIdOs0 = 0x200, MountIdVs0 = 0x300;

    /// <summary>A mount with read-write permission (2): the system partition it names takes writes from then on;
    /// another permission puts the read-only default back.</summary>
    internal const int MountPermissionReadWrite = 2;

    /// <summary>Notes the permission a system partition was mounted with (_vshIoMount, ksceIoMount).</summary>
    internal static void NoteMount(Emulator emu, uint id, int permission)
    {
        if (id is MountIdOs0 or MountIdVs0)
        {
            emu.Vita.WritableMounts[id] = permission == MountPermissionReadWrite;
        }
    }

    /// <summary>Inverse of WriteDateTime (same local-time convention as SceIoStat writes).</summary>
    static DateTime ReadDateTime(uint p)
    {
        int y = GuestMemory.Read<ushort>(p), mo = GuestMemory.Read<ushort>(p + 2), d = GuestMemory.Read<ushort>(p + 4);
        int h = GuestMemory.Read<ushort>(p + 6), mi = GuestMemory.Read<ushort>(p + 8), s = GuestMemory.Read<ushort>(p + 10);
        uint us = GuestMemory.R32(p + 12);
        y = Math.Clamp(y, 1, 9999); mo = Math.Clamp(mo, 1, 12); d = Math.Clamp(d, 1, DateTime.DaysInMonth(y, mo));
        return new DateTime(y, mo, d, Math.Clamp(h, 0, 23), Math.Clamp(mi, 0, 59), Math.Clamp(s, 0, 59), DateTimeKind.Local)
            .AddTicks(Math.Min(us, 999_999u) * 10L);
    }

    /// <summary>Applies the SCE_CST_* bits of a SceIoStat to a host file or directory. Unknown bits are ignored.</summary>
    static int ApplyChstat(string host, uint stat, int bits, FileStream? fs)
    {
        bool dir = Directory.Exists(host);
        if (!dir && !File.Exists(host)) return SceError.IO_ENOENT;
        try
        {
            if ((bits & SCE_CST_MODE) != 0 && !dir)
                new FileInfo(host).IsReadOnly = (GuestMemory.R32(stat) & SCE_S_IWUSR) == 0;
            if ((bits & SCE_CST_SIZE) != 0 && !dir)
            {
                long size = GuestMemory.Read<long>(stat + 8);
                if (size < 0) return SceError.IO_EINVAL;
                if (fs != null) lock (fs) fs.SetLength(size);
                else { using var f = new FileStream(host, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); f.SetLength(size); }
            }
            fs?.Flush(true); // closing the stream later must not overwrite the times set below
            if ((bits & SCE_CST_CT) != 0)
            { var t = ReadDateTime(stat + 16); if (dir) Directory.SetCreationTime(host, t); else File.SetCreationTime(host, t); }
            if ((bits & SCE_CST_AT) != 0)
            { var t = ReadDateTime(stat + 32); if (dir) Directory.SetLastAccessTime(host, t); else File.SetLastAccessTime(host, t); }
            if ((bits & SCE_CST_MT) != 0)
            { var t = ReadDateTime(stat + 48); if (dir) Directory.SetLastWriteTime(host, t); else File.SetLastWriteTime(host, t); }
        }
        catch (UnauthorizedAccessException) { return SceError.IO_EACCES; }
        catch (ArgumentOutOfRangeException) { return SceError.IO_EINVAL; }
        catch (IOException) { return SceError.IO_EACCES; }
        return 0;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is on a read-only mount: app0 (the application's image), and the system
    /// partitions os0 and vs0 unless mounted again read-write. FW 3.74 iofilemgr answers EROFS (0x8001001E) to an open
    /// for writing, a create, remove, mkdir, rmdir, rename or chstat there (the mount point's read-only flag).
    /// </summary>
    bool IsReadOnlyDevice(string path)
    {
        _fios ??= Emu.Hle.Modules.OfType<Fios2User>().FirstOrDefault();
        string resolved = _fios != null ? _fios.Resolve(path) : path;
        if (Emu.Vfs.IsReadOnlyMount(Io.Vfs.Split(resolved).device))
        {
            return true;
        }

        string device = Io.Vfs.Split(path).device;
        if (!ReadOnlyDevices.Contains(device, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        uint id = device.Equals("vs0", StringComparison.OrdinalIgnoreCase) ? MountIdVs0
            : device.Equals("os0", StringComparison.OrdinalIgnoreCase) ? MountIdOs0 : 0;
        return id == 0 || Emu?.Vita is not { } vita || !vita.WritableMounts.TryGetValue(id, out bool writable) || !writable;
    }

    [Hle]
    internal int sceIoChstat(string path, uint stat, int bits)
    {
        return Failures.Note("sceIoChstat", path, sceIoChstatCore(path, stat, bits));
    }

    private int sceIoChstatCore(string path, uint stat, int bits)
    {
        if (stat == 0) return SceError.IO_EINVAL;
        if (IsReadOnlyDevice(path)) return IO_EROFS;
        int walk = HostWalk(ref path);
        if (walk < 0)
        {
            return walk;
        }

        var host = HostPath(path, true);
        if (host == null) return SceError.IO_ENOENT;
        return ApplyChstat(host, stat, bits, null);
    }

    [Hle]
    int sceIoChstatByFd(int fd, uint stat, int bits)
    {
        if (!_files.TryGetValue(fd, out var f)) return SceError.IO_EBADF;
        if (f.Stream == null) return 0; // tty: nothing to change
        if (stat == 0) return SceError.IO_EINVAL;
        if (IsReadOnlyDevice(f.VitaPath)) return IO_EROFS;
        return ApplyChstat(f.Stream.Name, stat, bits, f.Stream);
    }

    [Hle]
    int sceIoDevctl(string dev, int cmd, uint arg, uint argLen, uint buf, uint bufLen)
    {
        // 0x3001: the device information, SceIoDevInfo { u64 capacity; u64 free; u32 cluster size; u32 0 }: the
        // served device's drive, from the one source sceAppMgrGetDevInfo also answers from.
        if (cmd == 0x3001 && buf != 0 && bufLen >= 16)
        {
            DeviceCapacity.WriteDevInfo(buf, bufLen, DeviceRoot(dev), Emu.IsSystemProgram ? dev : null);
        }
        return 0;
    }

    /// <summary>The host folder of a device name ("ux0:", "ux0:/" or "ux0"), null when the device is not served.</summary>
    internal string? DeviceRoot(string dev)
    {
        string name = dev.Contains(':') ? dev[..(dev.IndexOf(':') + 1)] : dev + ":";
        return Emu.Vfs.Resolve(name);
    }

    /// <summary>Driver-specific command on an open fd. No command is known for regular files; validate the fd, log
    /// the command once and answer with zeroed output.</summary>
    [Hle]
    int sceIoIoctl(int fd, int cmd, uint arg, uint argLen, uint buf, uint bufLen)
    {
        string path;
        if (_files.TryGetValue(fd, out var f)) path = f.VitaPath;
        else if (IsSpecialFd(fd)) path = "stdio";
        else if (_dirs.ContainsKey(fd)) path = "directory"; // the shell's trophy server sends 0x1802 to the data folder it lists
        else return SceError.IO_EBADF;
        Log.WarnOnce($"ioctl{cmd:X}", $"sceIoIoctl fd=0x{fd:X} cmd=0x{cmd:X} in={argLen} out={bufLen} path={path}");
        if (buf != 0 && (int)bufLen > 0) GuestMemory.Span(buf, (int)bufLen).Clear();
        return 0;
    }

    // ------------------------------------------------------------------ for the other HLE libraries (SceFios2, SceLibc)

    /// <summary>The host path of a guest path (overlays applied), null when unmapped.</summary>
    internal string? HostPathFor(string path, bool write = false) => HostPath(path, write);

    internal int Devctl(string dev, int cmd, uint arg, uint argLen, uint buf, uint bufLen) => sceIoDevctl(dev, cmd, arg, argLen, buf, bufLen);
    internal int Ioctl(int fd, int cmd, uint arg, uint argLen, uint buf, uint bufLen) => sceIoIoctlThroughEntry(fd, cmd, arg, argLen, buf, bufLen);

    /// <summary>Sets the length of an open file (ftruncate); a sceIo error code when it cannot.</summary>
    internal int Truncate(int fd, long length)
    {
        if (!_files.TryGetValue(fd, out var f) || f.Stream == null) return SceError.IO_EBADF;
        if (length < 0) return SceError.IO_EINVAL;
        try { lock (f) f.Stream.SetLength(length); return 0; }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException) { return SceError.IO_EBADF; }
    }

    /// <summary>The length of an open file, or a sceIo error code.</summary>
    internal long Length(int fd) => _files.TryGetValue(fd, out var f) && f.Stream != null ? f.Stream.Length : SceError.IO_EBADF;
}

/// <summary>One host read into a guest buffer for <see cref="IoFileMgr.ReadFully{T}"/>: at the offset (positional
/// readers) or at the stream's position.</summary>
internal interface IHostFileRead
{
    int Read(Span<byte> destination, long offset);
}
