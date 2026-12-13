using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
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
    /// <summary>Opens the window a "sdstor0:" name resolves to, or ENOENT.</summary>
    private int OpenBlockDevice(string path, int flags)
    {
        if (SdstorDevices.Resolve(path, Emu.Host) is not { } window)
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
    private static int BlockWrite(OpenFile file, uint buffer, uint size, long offset)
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
        }

        return count;
    }

    /// <summary>sceIoRead/sceIoWrite on a block device: at the file's position, which advances.</summary>
    private static int BlockTransfer(OpenFile file, uint buffer, uint size, bool write)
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
