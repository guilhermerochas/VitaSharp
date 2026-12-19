using System.Collections.Concurrent;
using System.Text;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Firmware;

/// <summary>
/// Which user-mode firmware module exports which library: every .suprx of vs0 read with <see cref="ModuleImage"/>, the
/// system module folders (sys/external, vsh/common, vsh/shell) first, then the modules programs load by path from the
/// other folders (vs0:vsh/common/mms, vs0:app/NPXS*/, vs0:data/external/webcore...). The kernel's module manager uses this
/// to load the modules a system program depends on (libpaf, libshellsvc, ...) before it starts, the way the Vita's
/// modulemgr resolves a system executable's libraries against the firmware.
/// The index is cached in &lt;FsRoot&gt;/firmware-libraries.txt (one line per module: path, size, mtime, libraries)
/// and rebuilt for files that changed.
/// Checking it (every vs0 folder listed, the size and date of every module) took about half a second of a game's start
/// on a phone, whose data folder is shared storage, with the boot waiting: <see cref="Prepare"/> does it on a thread of
/// its own from the start of the boot, and <see cref="For"/> waits only for what is left of it. One check at a time per
/// data folder: what <see cref="For"/> returns is always the whole index.
/// The PS TV model has an index of its own, with its own files over vs0's (<see cref="ModelSystemFiles"/>), in
/// &lt;FsRoot&gt;/firmware-libraries-pstv.txt; without such files it uses the common one.
/// </summary>
public sealed class FirmwareLibraries
{
    /// <summary>vs0 folders holding the user-mode modules of the system software, searched in this order (their own
    /// files only); the modules in every other vs0 folder come after them.</summary>
    public static readonly string[] ModuleFolders = ["sys/external", "vsh/common", "vsh/shell"];

    public sealed record Module(string VitaPath, string Name, IReadOnlyList<(string Library, uint LibNid)> Libraries)
    {
        /// <summary>The file on the host: in vs0, or in the console model's own files.</summary>
        public string HostPath { get; init; } = "";
    }

    private readonly Dictionary<string, Module> _byLibrary = new(StringComparer.Ordinal);
    public IReadOnlyList<Module> Modules { get; }

    /// <summary>When the modules began to be read.</summary>
    private readonly DateTime _readUtc = DateTime.UtcNow;

    /// <summary>The index of one data folder, or the place of the one being checked.</summary>
    private sealed class Slot
    {
        /// <summary>Held while the index is checked.</summary>
        public readonly Lock Checking = new();
        public volatile FirmwareLibraries? Index;

        /// <summary>The firmware was removed or replaced (<see cref="Forget"/>): nothing is checked into this slot any
        /// more (guarded by <see cref="Checking"/>).</summary>
        public bool Dropped;
        public int Prepared;
        public int Reported;
    }

    private static readonly ConcurrentDictionary<string, Slot> s_cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long the check took, and whether <see cref="Prepare"/>'s thread made it.</summary>
    private double _checkMs;
    private bool _checkedAhead;

    /// <summary>The index of the firmware installed in <paramref name="fsRoot"/> (empty when there is none), as
    /// <paramref name="model"/> has it.</summary>
    public static FirmwareLibraries For(string fsRoot, ConsoleModel model = ConsoleModel.Handheld)
    {
        string root = Path.GetFullPath(fsRoot);
        while (true)
        {
            string key = ModelSystemFiles.CacheKey(root, model);
            Slot slot = s_cache.GetOrAdd(key, static _ => new Slot());
            FirmwareLibraries? index = slot.Index;
            double waitedMs = 0;
            if (index == null)
            {
                long asked = System.Diagnostics.Stopwatch.GetTimestamp();
                index = Check(slot, root, LayerOfKey(root, key), ahead: false);
                waitedMs = System.Diagnostics.Stopwatch.GetElapsedTime(asked).TotalMilliseconds;
            }

            if (index == null)
            {
                continue; // forgotten meanwhile: the next slot is the new firmware's
            }

            if (slot.Reported == 0 && index.Modules.Count > 0 && Interlocked.Exchange(ref slot.Reported, 1) == 0)
            {
                Log.Info(CheckLine(index.Modules.Count, index._checkMs, index._checkedAhead, waitedMs));
            }

            return index;
        }
    }

    /// <summary>The log's line about the check, at the first use of the index.</summary>
    internal static string CheckLine(int modules, double checkMs, bool ahead, double waitedMs)
    {
        string where = ahead ? "on its own thread" : "by the thread that needed them";
        return FormattableString.Invariant($"firmware libraries: {modules} modules checked in {checkMs:F0} ms {where}; the first use waited {waitedMs:F0} ms");
    }

    /// <summary>The folder of the console model's own files an index key stands for, or null for the common index.</summary>
    private static string? LayerOfKey(string root, string key) => key == root ? null : key;

    /// <summary>The slot's index, checked now when nobody has; null when the slot was dropped.</summary>
    private static FirmwareLibraries? Check(Slot slot, string root, string? layer, bool ahead)
    {
        lock (slot.Checking)
        {
            if (slot.Dropped)
            {
                return null;
            }

            if (slot.Index is { } ready)
            {
                return ready;
            }

            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var index = new FirmwareLibraries(root, layer);
            index._checkMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            index._checkedAhead = ahead;
            slot.Index = index;
            return index;
        }
    }

    /// <summary>The index file in the data folder's file system root.</summary>
    public const string CacheFileName = "firmware-libraries.txt";

    /// <summary>The index file of the PS TV model, when it has files of its own.</summary>
    public const string PsTvCacheFileName = "firmware-libraries-pstv.txt";

    /// <summary>Drops the in-memory index of <paramref name="fsRoot"/> (its firmware was removed or replaced). A check
    /// still running has ended when this returns, so it writes no index file after it.</summary>
    public static void Forget(string fsRoot)
    {
        string root = Path.GetFullPath(fsRoot);
        Drop(root);
        Drop(Path.Combine(root, ModelSystemFiles.PsTvFolder));
    }

    private static void Drop(string key)
    {
        if (!s_cache.TryRemove(key, out Slot? slot))
        {
            return;
        }

        lock (slot.Checking)
        {
            slot.Dropped = true;
        }
    }

    /// <summary>
    /// Starts checking the index of <paramref name="fsRoot"/> on its own thread, so the boot finds it ready when it
    /// loads the firmware's modules. Returns that thread; null when there is nothing to do (no firmware, or the index is
    /// checked or being checked). Nothing the program sees depends on it: the modules load later, in the same order.
    /// </summary>
    public static Thread? Prepare(string fsRoot, ConsoleModel model = ConsoleModel.Handheld)
    {
        string root = Path.GetFullPath(fsRoot);
        if (!Directory.Exists(Path.Combine(root, "vs0")))
        {
            return null;
        }

        string key = ModelSystemFiles.CacheKey(root, model);
        Slot slot = s_cache.GetOrAdd(key, static _ => new Slot());
        if (slot.Index != null || Interlocked.Exchange(ref slot.Prepared, 1) != 0)
        {
            return null;
        }

        var thread = new Thread(() => CheckAhead(slot, root, LayerOfKey(root, key))) { IsBackground = true, Name = "Firmware index" };
        thread.Start();
        return thread;
    }

    private static void CheckAhead(Slot slot, string root, string? layer)
    {
        try
        {
            Check(slot, root, layer, ahead: true);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // the first use checks it again and the error, if it is still there, is the caller's as before
            Log.Debug($"firmware libraries: not checked ahead: {e.Message}");
        }
    }

    /// <summary>Tests: called with the data folder when its modules were checked, before the index file is written.</summary>
    internal static Action<string>? CheckedForTest { get; set; }

    /// <summary>The module exporting <paramref name="library"/> (first one in <see cref="ModuleFiles"/> order).</summary>
    public Module? Provider(string library) => _byLibrary.GetValueOrDefault(library);

    /// <summary>The F8 capture's line on the index: how many modules the session knows, and whether they were read before
    /// the firmware that is installed now (a game then gets none of its modules, or the previous firmware's).</summary>
    public static string CaptureLine(string fsRoot, ConsoleModel model = ConsoleModel.Handheld)
    {
        FirmwareLibraries index = For(fsRoot, model);
        DateTime? installed = FirmwareInfo.Read(fsRoot)?.InstalledUtc?.ToUniversalTime();
        string age = installed == null ? "" : index._readUtc < installed ? ", read BEFORE the installed firmware" : ", read after the firmware was installed";
        return $"firmware modules: {index.Modules.Count} modules, {index._byLibrary.Count} libraries in the index{age}";
    }

    private FirmwareLibraries(string fsRoot, string? layer)
    {
        string common = Path.Combine(fsRoot, CacheFileName);
        string cacheFile = layer == null ? common : Path.Combine(fsRoot, PsTvCacheFileName);
        // the model's first index takes what the common one already read: only its own files are new
        Dictionary<string, (string Stamp, Module Module)> cached = ReadCache(File.Exists(cacheFile) ? cacheFile : common);
        var modules = new List<Module>();
        var lines = new List<string>();
        bool changed = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach ((string vita, string file) in ModuleFiles(fsRoot, layer))
        {
            var fi = new FileInfo(file);
            string stamp = $"{fi.Length}\t{fi.LastWriteTimeUtc.Ticks}";
            Module? m = null;
            if (cached.TryGetValue(vita, out (string Stamp, Module Module) c) && c.Stamp == stamp)
            {
                m = c.Module with { HostPath = file };
            }
            else
            {
                changed = true;
                try
                {
                    var img = ModuleImage.Read(SelfDecryptor.ToElf(File.ReadAllBytes(file), null));
                    m = new Module(vita, img.Name, img.Exports.Where(x => x.Library.Length > 0).Select(x => (x.Library, x.LibNid)).ToArray()) { HostPath = file };
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Log.Debug($"firmware libraries: {vita}: {e.Message}");
                    m = new Module(vita, "", []) { HostPath = file };
                }
            }
            modules.Add(m);
            lines.Add($"{vita}\t{stamp}\t{m.Name}\t{string.Join(',', m.Libraries.Select(l => $"{l.Library}:{l.LibNid:X8}"))}");
            foreach ((string? lib, uint _) in m.Libraries)
            {
                _byLibrary.TryAdd(lib, m);
            }
        }
        Modules = modules;
        CheckedForTest?.Invoke(fsRoot);
        if (changed || cached.Count != modules.Count)
        {
            Log.Info($"firmware libraries: indexed {modules.Count} modules, {_byLibrary.Count} libraries in {sw.ElapsedMilliseconds} ms");
            WriteCache(cacheFile, lines);
        }
    }

    /// <summary>Replaces the index file whole: another VitaSharp process reading it meanwhile reads the old one to its
    /// end, never part of the new one.</summary>
    private static void WriteCache(string cacheFile, List<string> lines)
    {
        string written = $"{cacheFile}.{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllLines(written, lines, new UTF8Encoding(false));
            File.Move(written, cacheFile, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"firmware libraries: cannot write {cacheFile}: {e.Message}");
            try
            {
                File.Delete(written);
            }
            catch (Exception left) when (left is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"firmware libraries: cannot remove {written}: {left.Message}");
            }
        }
    }

    /// <summary>Every user module of vs0 (Vita path, host path): the files of <see cref="ModuleFolders"/> in that order,
    /// then the .suprx of every other vs0 folder, by Vita path. A file of <paramref name="layer"/> (a console model's own
    /// files) stands for vs0's of the same path.</summary>
    public static IEnumerable<(string VitaPath, string HostPath)> ModuleFiles(string fsRoot, string? layer = null)
    {
        string vs0 = Path.Combine(fsRoot, "vs0");
        if (!Directory.Exists(vs0))
        {
            yield break;
        }

        string[] roots = layer != null && Directory.Exists(layer) ? [layer, vs0] : [vs0];
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in ModuleFolders)
        {
            var found = new List<(string VitaPath, string HostPath)>();
            foreach (string root in roots)
            {
                string dir = Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar));
                if (Directory.Exists(dir))
                {
                    AddModules(found, listed, root, dir, recurse: false);
                }
            }

            foreach ((string VitaPath, string HostPath) module in found.OrderBy(f => f.VitaPath, StringComparer.OrdinalIgnoreCase))
            {
                yield return module;
            }
        }

        var others = new List<(string VitaPath, string HostPath)>();
        foreach (string root in roots)
        {
            AddModules(others, listed, root, root, recurse: true);
        }

        foreach ((string VitaPath, string HostPath) module in others.OrderBy(f => f.VitaPath, StringComparer.OrdinalIgnoreCase))
        {
            yield return module;
        }
    }

    /// <summary>Adds the modules of <paramref name="dir"/>, a folder of <paramref name="root"/>, whose Vita path is not in
    /// <paramref name="listed"/> yet.</summary>
    private static void AddModules(List<(string VitaPath, string HostPath)> modules, HashSet<string> listed, string root, string dir, bool recurse)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        IEnumerable<string> files = recurse ? Directory.EnumerateFiles(dir, "*.suprx", options) : Directory.EnumerateFiles(dir, "*.suprx");
        foreach (string file in files)
        {
            string vita = "vs0:" + Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (listed.Add(vita))
            {
                modules.Add((vita, file));
            }
        }
    }

    private static Dictionary<string, (string Stamp, Module Module)> ReadCache(string file)
    {
        var d = new Dictionary<string, (string, Module)>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(file))
        {
            return d;
        }

        try
        {
            foreach (string line in File.ReadLines(file))
            {
                string[] f = line.Split('\t');
                if (f.Length != 5)
                {
                    continue;
                }

                if (!TryParseLibraries(f[4], out (string, uint)[] libs))
                {
                    // a damaged cache is rebuilt from the modules (as before), never an exception out of the boot:
                    // an NID past 32 bits threw OverflowException, which the catch below did not take
                    Log.Debug($"firmware libraries: {file} damaged, rebuilding it");
                    d.Clear();
                    return d;
                }

                d[f[0]] = ($"{f[1]}\t{f[2]}", new Module(f[0], f[3], libs));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"firmware libraries: {file} not read, rebuilding it: {e.Message}");
            d.Clear();
        }
        return d;
    }

    /// <summary>"Library:NID,..." of a cache line (NID in hex); false on a malformed entry.</summary>
    private static bool TryParseLibraries(string text, out (string, uint)[] libraries)
    {
        string[] entries = text.Split(',', StringSplitOptions.RemoveEmptyEntries);
        libraries = new (string, uint)[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            int colon = entries[i].LastIndexOf(':');
            if (colon < 0 || !HexText.TryParseUInt32(entries[i].AsSpan(colon + 1), out uint nid))
            {
                return false;
            }

            libraries[i] = (entries[i][..colon], nid);
        }

        return true;
    }
}
