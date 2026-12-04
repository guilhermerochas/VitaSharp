namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A file or directory the title has open.</summary>
/// <param name="HostId">ScePspemu's id of it.</param>
internal sealed record CompatFile(int Id, uint HostId, string Path, uint Flags, bool IsDirectory)
{
    private const uint FlagRead = 1;
    private const uint FlagWrite = 2;

    public bool CanRead => !IsDirectory && (Flags & FlagRead) != 0;

    public bool CanWrite => !IsDirectory && (Flags & FlagWrite) != 0;
}

/// <summary>The compat kernel's open files and the paths titles name them by.</summary>
public sealed partial class CompatKernel
{
    /// <summary>0 to 2 are the standard files.</summary>
    private const int FirstFileId = 3;
    private const int MostFiles = 64;

    private readonly Dictionary<int, CompatFile> _files = [];

    /// <summary>The directory of the paths without a device; null: none yet.</summary>
    internal string? CurrentDirectory { get; set; }

    internal bool HasRoomForFile => _files.Count < MostFiles - FirstFileId;

    internal CompatFile? FindFile(uint id)
    {
        return _files.GetValueOrDefault((int)id);
    }

    /// <summary>Gives an open file the lowest free id.</summary>
    internal uint AddFile(uint hostId, string path, uint flags, bool isDirectory)
    {
        int id = FirstFileId;
        while (_files.ContainsKey(id))
        {
            id++;
        }

        lock (_tablesLock)
        {
            _files[id] = new CompatFile(id, hostId, path, flags, isDirectory);
        }

        return (uint)id;
    }

    internal void RemoveFile(CompatFile removed)
    {
        lock (_tablesLock)
        {
            _files.Remove(removed.Id);
        }
    }

    /// <summary>A title's path with its device and directory: "ms0:/PSP/GAME/a.txt".</summary>
    internal string FullPath(string path)
    {
        if (path.Contains(':', StringComparison.Ordinal) || CurrentDirectory == null)
        {
            return path;
        }

        return path.StartsWith('/')
            ? CurrentDirectory[..(CurrentDirectory.IndexOf(':', StringComparison.Ordinal) + 1)] + path
            : CurrentDirectory.TrimEnd('/') + "/" + path;
    }

    /// <summary>What ScePspemu's file server calls a title's path: the part after the device. Only the memory stick is
    /// there.</summary>
    internal uint ResolvePath(string path, out string hostPath)
    {
        hostPath = "";
        string full = FullPath(path);
        int device = full.IndexOf(':', StringComparison.Ordinal);
        if (device < 0)
        {
            return CompatKernelError.NoCurrentDirectory;
        }

        // the console's own two names of the memory stick
        ReadOnlySpan<char> name = full.AsSpan(0, device);
        if (!name.Equals("ms0", StringComparison.OrdinalIgnoreCase) && !name.Equals("fatms0", StringComparison.OrdinalIgnoreCase))
        {
            return CompatKernelError.NoDevice;
        }

        hostPath = full[(device + 1)..];
        return hostPath.Length * 3 >= CompatHostCall.PathSize ? CompatKernelError.NameTooLong : CompatKernelError.Ok;
    }

    /// <summary>A path without "." and "..": what the current directory is kept as.</summary>
    internal static string NormalizePath(string path)
    {
        int device = path.IndexOf(':', StringComparison.Ordinal) + 1;
        List<string> parts = [];
        foreach (string part in path[device..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part != "." && part != "..")
            {
                parts.Add(part);
            }
            else if (part == ".." && parts.Count != 0)
            {
                parts.RemoveAt(parts.Count - 1);
            }
        }

        return parts.Count == 0 ? path[..device] : path[..device] + "/" + string.Join('/', parts);
    }
}
