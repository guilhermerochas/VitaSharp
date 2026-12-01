using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// Save states: open files are reopened by path with their access and offset, open directories with their listing
/// and position. File contents are the host's: what the game wrote after the save stays written (as on the console,
/// saved data is not part of the machine state).
/// </summary>
[GenerateSnapshot, SnapshotIgnoreFields("_files", "_dirs", "_fios", "_guestMounts", "_scheduler")]
public sealed partial class IoFileMgr
{
    void SaveExtra(SnapshotWriter w)
    {
        var files = _files.ToArray();
        w.Write(files.Length);
        foreach (var (fd, f) in files)
        {
            w.Write(fd);
            w.Write(f.VitaPath);
            w.Write(f.Tty);
            w.Write(f.Priority);
            // a block device ("sdstor0:") is saved as a file open for reading (and writing), reopened by its name: the
            // image is the host's, as a file's contents (the same records, so the hand-written layout is unchanged)
            bool block = f.Block != null;
            bool open = block || f.Stream != null;
            w.Write(open);
            if (!open)
            {
                continue;
            }

            w.Write(block || f.Stream!.CanRead);
            w.Write(block ? f.BlockWritable : f.Stream!.CanWrite);
            w.Write(block ? f.BlockPosition : f.SavedPosition);
        }
        var dirs = _dirs.ToArray();
        w.Write(dirs.Length);
        foreach (var (fd, d) in dirs)
        {
            w.Write(fd);
            w.Write(d.Entries.Length);
            foreach (var e in d.Entries)
            {
                w.Write(e);
            }
            w.Write(d.Index);
        }
    }

    void LoadExtra(SnapshotReader r)
    {
        foreach (var f in _files.Values)
        {
            f.Stream?.Dispose();
        }
        _files.Clear();
        _dirs.Clear();
        int n = r.ReadInt32();
        for (int i = 0; i < n; i++)
        {
            int fd = r.ReadInt32();
            var f = new OpenFile { VitaPath = r.ReadStringNotNull(), Tty = r.ReadInt32(), Priority = r.ReadInt32() };
            if (r.ReadBool())
            {
                bool read = r.ReadBool(), write = r.ReadBool();
                long pos = r.ReadInt64();
                if (Host.SdstorDevices.IsSdstorPath(f.VitaPath))
                {
                    // a block device: reopened by its name on the image (no 'continue' here: the hand-written layout
                    // signature counts control flow, and the data read is the same as a file's)
                    f.Block = Host.SdstorDevices.Resolve(f.VitaPath, Emu.Host);
                    f.BlockWritable = write;
                    f.BlockPosition = pos;
                    if (f.Block == null)
                    {
                        Log.Warn($"Load state: cannot reopen {f.VitaPath}: no image backs it");
                    }
                }
                else
                {
                    var host = HostPath(f.VitaPath, write);
                    var access = read && write ? FileAccess.ReadWrite : write ? FileAccess.Write : FileAccess.Read;
                    try
                    {
                        if (host == null)
                        {
                            throw new FileNotFoundException(f.VitaPath);
                        }
                        f.Stream = new FileStream(host, write ? FileMode.OpenOrCreate : FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
                        f.Stream.Position = pos;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // the game sees read errors on that handle (its file went away meanwhile)
                        Log.Warn($"Load state: cannot reopen {f.VitaPath}: {e.Message}");
                    }
                }
            }
            _files[fd] = f;
        }
        n = r.ReadInt32();
        for (int i = 0; i < n; i++)
        {
            int fd = r.ReadInt32();
            var entries = new string[r.ReadInt32()];
            for (int j = 0; j < entries.Length; j++)
            {
                entries[j] = r.ReadStringNotNull();
            }
            _dirs[fd] = new OpenDir { Entries = entries, Index = r.ReadInt32() };
        }
    }
}
