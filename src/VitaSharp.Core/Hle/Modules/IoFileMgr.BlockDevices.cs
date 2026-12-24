using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

// SceSdstor's device "sdstor0:" (Host/SdstorDevices.cs): a name such as "sdstor0:int-lp-act-os" opens a partition of a
// block device as one file whose bytes are the partition's sectors, read and written with the normal I/O calls (the
// update writing os0, the storage drivers of the scene mounting a partition with their own file system, formatting).
// The emulator serves the devices that an image backs (VITASHARP_EMMC_IMAGE, VITASHARP_MEMCARD_IMAGE); without one the
// name reaches no device (ENOENT), as before. Reads stop at the partition's end (a short count, then 0); writes past
// it write what fits.
public sealed partial class IoFileMgr
{
    /// <summary>The partitions served from host folders (ur0:, ux0:) that the system unmounted (vshIoUmount), by mount
    /// name: only then is their raw side a device, as a format needs (the shell's checks of the raw names at boot, with
    /// everything mounted, keep finding no device), and only then does a raw write rewrite the folder.</summary>
    [SnapshotMissing] // states of builds before it: nothing was unmounted
    readonly HashSet<string> _unmountedFolders = [];

    /// <summary>The unmounted partitions whose raw side was written (a new file system): emptied when mounted again.</summary>
    [SnapshotMissing] // states of builds before it: no format was under way
    readonly HashSet<string> _rewrittenFolders = [];

    /// <summary>The size in sectors of the raw side of an unmounted folder's partition (the folder's capacity, taken
    /// once when the raw side is first reached).</summary>
    [SnapshotMissing] // states of builds before it: no format was under way
    readonly Dictionary<string, long> _rawFolderSectors = [];

    /// <summary>What was written to the raw side of an unmounted folder's partition with no image behind it: its
    /// sectors by number (the rest reads as zeros), until the mount comes back.</summary>
    [SnapshotMissing] // states of builds before it: no format was under way
    readonly Dictionary<string, Dictionary<long, byte[]>> _rawFolderWrites = [];

    /// <summary>The mount a "sdstor0:" name is the raw side of, while the system has it unmounted, or null. ux0: is on
    /// the memory card ("xmc-...-entire") or on the internal "userext", as the system's non-volatile data says
    /// (<see cref="VshBridge.MemoryCardHoldsUx0"/>, the word backup_restore 3.74 reads to choose).</summary>
    private string? UnmountedFolderOf(string path)
    {
        bool cardHoldsUx0 = Emu.Hle.Modules.OfType<VshBridge>().FirstOrDefault()?.MemoryCardHoldsUx0 == true;
        if (SdstorDevices.FolderMountOf(path, cardHoldsUx0) is not { } mount)
        {
            return null;
        }

        lock (_unmountedFolders)
        {
            return _unmountedFolders.Contains(mount) ? mount : null;
        }
    }

    /// <summary>The window a "sdstor0:" name reaches: a block image's partition, or the raw side of an unmounted
    /// partition served from a host folder with no image behind it (a blank device of the folder's capacity keeping
    /// what is written); null for no device.</summary>
    internal SdstorWindow? ResolveBlock(string path)
    {
        if (SdstorDevices.Resolve(path, Emu.Host) is { } window)
        {
            return window;
        }

        if (UnmountedFolderOf(path) is not { } mount || Emu.Vfs.Resolve(mount + ":") is not { } folder)
        {
            return null;
        }

        lock (_unmountedFolders)
        {
            if (!_rawFolderSectors.TryGetValue(mount, out long sectors))
            {
                sectors = Math.Max(1, (long)(DeviceCapacity.Of(folder).Total / BlockImage.SectorSize));
                _rawFolderSectors[mount] = sectors;
            }

            if (!_rawFolderWrites.TryGetValue(mount, out Dictionary<long, byte[]>? written))
            {
                written = [];
                _rawFolderWrites[mount] = written;
            }

            return new SdstorWindow(BlockImage.Blank(sectors, written), 0, (ulong)sectors);
        }
    }

    /// <summary>A raw write reached <paramref name="path"/>: when it is the raw side of an unmounted folder's partition
    /// (with or without an image behind it), the folder is rewritten and is emptied at its next mount.</summary>
    private void NoteRawWrite(string path)
    {
        if (UnmountedFolderOf(path) is not { } mount)
        {
            return;
        }

        lock (_unmountedFolders)
        {
            _rewrittenFolders.Add(mount);
        }
    }

    /// <summary>
    /// A mount of ur0: (0x600) or ux0: (0x800) after its raw partition was written: the new file system a formatter
    /// wrote is an empty one, so the host folder is emptied (backup_restore 3.74 formats both, FUN_81002d12, and mounts
    /// them again before it writes the backup). A link in the folder is removed, never what it points to. A mount
    /// without a raw write changes nothing.
    /// </summary>
    internal void MountedAgain(uint id)
    {
        if (FolderMountName(id) is not { } mount)
        {
            return;
        }

        lock (_unmountedFolders)
        {
            _unmountedFolders.Remove(mount);
            _rawFolderSectors.Remove(mount);
            _rawFolderWrites.Remove(mount);
            if (!_rewrittenFolders.Remove(mount))
            {
                return;
            }
        }

        if (Emu.Vfs.Resolve(mount + ":", forWrite: true) is not { } folder || !Directory.Exists(folder))
        {
            return;
        }

        int removed = EmptyFolder(folder);
        Log.Info($"[sectors] {mount}: formatted (its raw partition was written, then mounted again): {removed} entries removed");
    }

    /// <summary>
    /// sceIoDevctl("sdstor0:", 1, name, ..., out 0x10) for a partition a "sdstor0:" name reaches (an image's, or the
    /// raw side of one served from a host folder): its geometry as sdstor 3.74 answers it (+0 first sector, +4 sector
    /// count; the rest, the device's words the formatter does not use, zero). A formatter checks the count against the
    /// size a seek to the end gives. A name that reaches no device leaves the buffer untouched.
    /// </summary>
    private void FolderPartitionGeometry(uint name, uint nameLength, uint buffer, uint bufferLength)
    {
        if (name == 0 || buffer == 0 || bufferLength != 0x10 || nameLength == 0 || nameLength > 0x40)
        {
            return;
        }

        string path = SdstorDevices.DeviceName + GuestMemory.ReadCString(name, (int)nameLength);
        if (ResolveBlock(path) is not { } window)
        {
            return;
        }

        GuestMemory.Span(buffer, 0x10).Clear();
        GuestMemory.W32(buffer, (uint)window.FirstSector);
        GuestMemory.W32(buffer + 4, (uint)Math.Min(window.SectorCount, uint.MaxValue));
    }

    /// <summary>An unmount of ur0: (0x600) or ux0: (0x800): their raw side becomes a device until the mount comes
    /// back.</summary>
    internal void Unmounted(uint id)
    {
        if (FolderMountName(id) is not { } mount)
        {
            return;
        }

        lock (_unmountedFolders)
        {
            _unmountedFolders.Add(mount);
        }
    }

    /// <summary>The mount name of a mount id served from a host folder that a format can rewrite, or null.</summary>
    private static string? FolderMountName(uint id) => id switch
    {
        MountIdUr0 => "ur0",
        MountIdUx0 => "ux0",
        _ => null,
    };

    /// <summary>Removes everything in <paramref name="folder"/>, keeping the folder; a link (symbolic link, junction)
    /// is removed itself and never followed. The count of top entries removed.</summary>
    private static int EmptyFolder(string folder)
    {
        int removed = 0;
        foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
        {
            FileAttributes attributes = File.GetAttributes(entry);
            bool directory = (attributes & FileAttributes.Directory) != 0;
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (directory)
                {
                    Directory.Delete(entry, recursive: false);
                }
                else
                {
                    File.Delete(entry);
                }
            }
            else if (directory)
            {
                EmptyFolder(entry);
                Directory.Delete(entry, recursive: false);
            }
            else
            {
                File.Delete(entry);
            }

            removed++;
        }

        return removed;
    }

    /// <summary>Opens the window a "sdstor0:" name resolves to, or ENOENT.</summary>
    private int OpenBlockDevice(string path, int flags)
    {
        if (ResolveBlock(path) is not { } window)
        {
            Log.InfoOnce($"sdstor-open-{path}", $"[sectors] open {path}: no device (no image backs it, or no such partition)");
            return SceError.IO_ENOENT;
        }

        int fd = Interlocked.Increment(ref _nextFd);
        _files[fd] = new OpenFile { VitaPath = path, Block = window, BlockWritable = (flags & O_WRONLY) != 0 };
        Log.InfoOnce($"sdstor-open-{path}", $"[sectors] open {path}: sector 0x{window.FirstSector:X} x0x{window.SectorCount:X} of the image");
        return fd;
    }

    /// <summary>Reads from a block device's window at <paramref name="offset"/>: up to its end.</summary>
    private static int BlockRead(OpenFile file, uint buffer, uint size, long offset)
    {
        SdstorWindow window = file.Block!.Value;
        if (offset < 0)
        {
            return SceError.IO_EINVAL;
        }

        int count = (int)Math.Clamp(window.Length - offset, 0, size);
        if (count > 0)
        {
            using var landing = new DirtyPages.BulkWrite(buffer, count);
            window.Image.ReadAt(window.Start + offset, landing.Span);
            DirtyPages.MarkRange(buffer, (uint)count);
        }

        return count;
    }

    /// <summary>Writes to a block device's window at <paramref name="offset"/>: what fits before its end.</summary>
    private int BlockWrite(OpenFile file, uint buffer, uint size, long offset)
    {
        SdstorWindow window = file.Block!.Value;
        if (!file.BlockWritable)
        {
            return SceError.IO_EBADF;
        }

        if (offset < 0)
        {
            return SceError.IO_EINVAL;
        }

        int count = (int)Math.Clamp(window.Length - offset, 0, size);
        if (count > 0)
        {
            window.Image.WriteAt(window.Start + offset, GuestMemory.ReadSpan(buffer, count));
            NoteRawWrite(file.VitaPath);
        }

        return count;
    }

    /// <summary>sceIoRead/sceIoWrite on a block device: at the file's position, which advances.</summary>
    private int BlockTransfer(OpenFile file, uint buffer, uint size, bool write)
    {
        lock (file)
        {
            int count = write ? BlockWrite(file, buffer, size, file.BlockPosition) : BlockRead(file, buffer, size, file.BlockPosition);
            if (count > 0)
            {
                file.BlockPosition += count;
            }

            return count;
        }
    }

    /// <summary>sceIoLseek on a block device: from the start, the position or the window's end; a negative result
    /// is EINVAL.</summary>
    private static long BlockSeek(OpenFile file, long offset, int whence)
    {
        lock (file)
        {
            long origin = whence switch
            {
                0 => 0,
                1 => file.BlockPosition,
                2 => file.Block!.Value.Length,
                _ => -1,
            };
            if (origin < 0 || origin + offset < 0)
            {
                return SceError.IO_EINVAL;
            }

            file.BlockPosition = origin + offset;
            return file.BlockPosition;
        }
    }
}
