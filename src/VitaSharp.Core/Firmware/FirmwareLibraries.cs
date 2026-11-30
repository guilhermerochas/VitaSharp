using System.Collections.Concurrent;
using System.Text;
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
/// </summary>
public sealed class FirmwareLibraries
{
    /// <summary>vs0 folders holding the user-mode modules of the system software, searched in this order (their own
    /// files only); the modules in every other vs0 folder come after them.</summary>
    public static readonly string[] ModuleFolders = ["sys/external", "vsh/common", "vsh/shell"];

    public sealed record Module(string VitaPath, string Name, IReadOnlyList<(string Library, uint LibNid)> Libraries);

    private readonly Dictionary<string, Module> _byLibrary = new(StringComparer.Ordinal);
    public IReadOnlyList<Module> Modules { get; }

    private static readonly ConcurrentDictionary<string, FirmwareLibraries> s_cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The index of the firmware installed in <paramref name="fsRoot"/> (empty when there is none).</summary>
    public static FirmwareLibraries For(string fsRoot) => s_cache.GetOrAdd(Path.GetFullPath(fsRoot), r => new FirmwareLibraries(r));

    /// <summary>The index file in the data folder's file system root.</summary>
    public const string CacheFileName = "firmware-libraries.txt";

    /// <summary>Drops the in-memory index of <paramref name="fsRoot"/> (its firmware was removed or replaced).</summary>
    public static void Forget(string fsRoot) => s_cache.TryRemove(Path.GetFullPath(fsRoot), out _);

    /// <summary>The module exporting <paramref name="library"/> (first one in <see cref="ModuleFiles"/> order).</summary>
    public Module? Provider(string library) => _byLibrary.GetValueOrDefault(library);

    private FirmwareLibraries(string fsRoot)
    {
        string cacheFile = Path.Combine(fsRoot, CacheFileName);
        Dictionary<string, (string Stamp, Module Module)> cached = ReadCache(cacheFile);
        var modules = new List<Module>();
        var lines = new List<string>();
        bool changed = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach ((string vita, string file) in ModuleFiles(fsRoot))
        {
            var fi = new FileInfo(file);
            string stamp = $"{fi.Length}\t{fi.LastWriteTimeUtc.Ticks}";
            Module? m = null;
            if (cached.TryGetValue(vita, out (string Stamp, Module Module) c) && c.Stamp == stamp)
            {
                m = c.Module;
            }
            else
            {
                changed = true;
                try
                {
                    var img = ModuleImage.Read(SelfDecryptor.ToElf(File.ReadAllBytes(file), null));
                    m = new Module(vita, img.Name, img.Exports.Where(x => x.Library.Length > 0).Select(x => (x.Library, x.LibNid)).ToArray());
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Log.Debug($"firmware libraries: {vita}: {e.Message}");
                    m = new Module(vita, "", []);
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
        if (changed || cached.Count != modules.Count)
        {
            Log.Info($"firmware libraries: indexed {modules.Count} modules, {_byLibrary.Count} libraries in {sw.ElapsedMilliseconds} ms");
            try
            {
                File.WriteAllLines(cacheFile, lines, new UTF8Encoding(false));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"firmware libraries: cannot write {cacheFile}: {e.Message}");
            }
        }
    }

    /// <summary>Every user module of vs0 (Vita path, host path): the files of <see cref="ModuleFolders"/> in that order,
    /// then the .suprx of every other vs0 folder, by Vita path.</summary>
    public static IEnumerable<(string VitaPath, string HostPath)> ModuleFiles(string fsRoot)
    {
        string vs0 = Path.Combine(fsRoot, "vs0");
        if (!Directory.Exists(vs0))
        {
            yield break;
        }

        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in ModuleFolders)
        {
            string dir = Path.Combine(vs0, folder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(dir, "*.suprx").Order(StringComparer.OrdinalIgnoreCase))
            {
                listed.Add(file);
                yield return ($"vs0:{folder}/{Path.GetFileName(file)}", file);
            }
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        IOrderedEnumerable<(string, string)> others = Directory.EnumerateFiles(vs0, "*.suprx", options).Where(f => !listed.Contains(f))
            .Select(f => ("vs0:" + Path.GetRelativePath(vs0, f).Replace(Path.DirectorySeparatorChar, '/'), f))
            .OrderBy(f => f.Item1, StringComparer.OrdinalIgnoreCase);
        foreach ((string vita, string file) in others)
        {
            yield return (vita, file);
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
