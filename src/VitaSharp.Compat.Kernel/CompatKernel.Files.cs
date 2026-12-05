namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The calls a file allows: those that take from it (an operation's result too) and those that give to it.</summary>
[Flags]
internal enum CompatFileRights
{
    Write = 2,
    Read = 4,
    Cancel = 8,
    Close = 0x10,
    All = 0xFF,
}

/// <summary>A file or directory the title has open.</summary>
internal sealed class CompatFile(int id, string path, uint flags, bool isDirectory)
{
    private const uint FlagRead = 1;
    private const uint FlagWrite = 2;

    /// <summary>The driver behind the standard files.</summary>
    private const string StandardPath = "dummy_drv_iofile:";

    public int Id => id;

    public string Path => path;

    public uint Flags => flags;

    public bool IsDirectory => isDirectory;

    /// <summary>ScePspemu's id of it, while it <see cref="IsOpen"/> there.</summary>
    public uint HostId { get; set; }

    public bool IsOpen { get; set; }

    /// <summary>Its <see cref="CompatFileOperation"/>; 0: none yet.</summary>
    public int OperationUid { get; set; }

    /// <summary>The priority of its asynchronous operations; negative: the asking thread's.</summary>
    public int AsyncPriority { get; set; }

    /// <summary>The callback notified as an operation ends; 0: none.</summary>
    public int CallbackUid { get; set; }

    public uint CallbackArgument { get; set; }

    /// <summary>It has a name filter, until it closes.</summary>
    public bool IsFiltered { get; set; }

    /// <summary>The kernel's own standard input, output or error: not ScePspemu's.</summary>
    public bool IsStandard => Path == StandardPath;

    /// <summary>What a title may do with it: anything, but the standard files are the kernel's (uOFW's IoFileMgrInit).</summary>
    public CompatFileRights Rights
    {
        get
        {
            if (!IsStandard)
            {
                return CompatFileRights.All;
            }

            return Id == 0 ? CompatFileRights.Read : CompatFileRights.Write;
        }
    }

    public bool CanRead => !IsDirectory && (Flags & FlagRead) != 0;

    public bool CanWrite => !IsDirectory && (Flags & FlagWrite) != 0;

    public static CompatFile MakeStandard(int id)
    {
        return new CompatFile(id, StandardPath, FlagRead | FlagWrite, isDirectory: false) { AsyncPriority = -1 };
    }

    public static CompatFile? Transfer(CompatStateStream stream, CompatFile? file)
    {
        return stream.Object(
            file,
            kept => new CompatFile(stream.Value(kept?.Id ?? 0), stream.Name(kept?.Path), stream.Value(kept?.Flags ?? 0), stream.Value(kept?.IsDirectory ?? false)),
            kept =>
            {
                kept.HostId = stream.Value(kept.HostId);
                kept.IsOpen = stream.Value(kept.IsOpen);
                kept.OperationUid = stream.Value(kept.OperationUid);
                kept.AsyncPriority = stream.Value(kept.AsyncPriority);
                kept.CallbackUid = stream.Value(kept.CallbackUid);
                kept.CallbackArgument = stream.Value(kept.CallbackArgument);
                kept.IsFiltered = stream.Value(kept.IsFiltered);
            });
    }
}

/// <summary>The compat kernel's open files and the paths titles name them by.</summary>
public sealed partial class CompatKernel
{
    private const int StandardFiles = 3;
    private const int MostFiles = 64;
    private const int MostStickCallbacks = 32;
    private const int MostRefusedControls = 32;

    /// <summary>ScePspemu's file server of the PSP firmware's files takes their paths with the device.</summary>
    private const string FlashDevice = "flash0:";

    private readonly Dictionary<int, CompatFile> _files = Enumerable.Range(0, StandardFiles).ToDictionary(id => id, CompatFile.MakeStandard);

    /// <summary>The callbacks told when the memory stick goes in or out, which it never does.</summary>
    private readonly List<int> _stickCallbacks = [];

    /// <summary>What no driver here answers, each once (the F8 reads it from another thread).</summary>
    private readonly List<string> _refusedControls = [];

    /// <summary>The directory of the paths without a device; null: none yet.</summary>
    internal string? CurrentDirectory { get; set; }

    internal bool HasRoomForFile => _files.Count < MostFiles;

    internal CompatFile? FindFile(uint id)
    {
        return _files.GetValueOrDefault((int)id);
    }

    /// <summary>Gives a file the lowest free id; <paramref name="hostId"/> is null while ScePspemu did not open it.</summary>
    internal CompatFile AddFile(uint? hostId, string path, uint flags, bool isDirectory)
    {
        int id = 0;
        while (_files.ContainsKey(id))
        {
            id++;
        }

        CompatFile added = new(id, path, flags, isDirectory)
        {
            HostId = hostId ?? 0,
            IsOpen = hostId != null,
            AsyncPriority = AsyncPriority,
        };
        lock (_tablesLock)
        {
            _files[id] = added;
        }

        return added;
    }

    internal void RemoveFile(CompatFile removed)
    {
        lock (_tablesLock)
        {
            _files.Remove(removed.Id);
        }

        if (OperationOf(removed) is { } operation)
        {
            EndFileThread(operation);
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

    /// <summary>The path is of the PSP firmware's files, which ScePspemu serves from the Vita firmware's own copy.</summary>
    internal static bool IsFlash(string path)
    {
        return path.StartsWith(FlashDevice, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What ScePspemu's file server calls a title's path: the part after the device.</summary>
    internal uint ResolvePath(string path, out string hostPath)
    {
        hostPath = "";
        string full = FullPath(path);
        int device = full.IndexOf(':', StringComparison.Ordinal);
        if (device < 0)
        {
            return CompatKernelError.NoCurrentDirectory;
        }

        if (IsFlash(full))
        {
            hostPath = FlashDevice + "/" + full[FlashDevice.Length..].TrimStart('/');
            return hostPath.Length * 3 >= CompatHostCall.PathSize ? CompatKernelError.NameTooLong : CompatKernelError.Ok;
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

    internal int FilteredDirectories => _files.Values.Count(file => file.IsFiltered);

    internal bool AddStickCallback(CompatCallback callback)
    {
        if (_stickCallbacks.Count == MostStickCallbacks)
        {
            return false;
        }

        _stickCallbacks.Add(callback.Uid);
        return true;
    }

    internal bool RemoveStickCallback(uint uid)
    {
        return _stickCallbacks.Remove((int)uid);
    }

    /// <summary>A command no driver answers: the F8 and the log say which; returns its error.</summary>
    internal uint RefuseControl(string path, CompatControl control, uint error)
    {
        string refused = FormattableString.Invariant($"{path[..(path.IndexOf(':', StringComparison.Ordinal) + 1)]} {control.Description}: 0x{error:X8}");
        if (_refusedControls.Count < MostRefusedControls && !_refusedControls.Contains(refused))
        {
            lock (_tablesLock)
            {
                _refusedControls.Add(refused);
            }

            CompatLog.Warn("compat kernel: control refused: " + refused);
        }

        return error;
    }
}
