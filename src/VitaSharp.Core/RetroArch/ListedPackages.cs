using System.Globalization;

namespace VitaSharp.Core.RetroArch;

/// <summary>
/// The package files seen in the folders of the games (listed-packages.txt, beside the core's data): which game each one
/// has, so a file is read once, and whether VitaSharp put it in the list, as only those are taken out.
/// </summary>
internal sealed class ListedPackages
{
    private const string FileName = "listed-packages.txt";

    private readonly string _record;
    private readonly Dictionary<string, Package> _packages = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private bool _changed;

    public ListedPackages(string folder)
    {
        _record = Path.Combine(folder, FileName);
        foreach (string line in File.Exists(_record) ? File.ReadAllLines(_record) : [])
        {
            if (line.Split('\t', 5) is [string own, string size, string written, string titleId, string file]
                && long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out long length)
                && long.TryParse(written, NumberStyles.None, CultureInfo.InvariantCulture, out long time))
            {
                _packages[file] = new Package(titleId, length, time, own == "1");
            }
        }
    }

    /// <summary>The package files that have the game.</summary>
    public IEnumerable<string> FilesOf(string titleId)
    {
        return _packages.Where(entry => entry.Value.TitleId == titleId).Select(static entry => entry.Key);
    }

    /// <summary>The game in the file, "" when it has none; null when the file is new or another one now.</summary>
    public string? TitleOf(string file)
    {
        var now = new FileInfo(file);
        return _packages.TryGetValue(file, out Package? package) && package.Size == now.Length
            && package.Written == now.LastWriteTimeUtc.Ticks ? package.TitleId : null;
    }

    /// <summary>Writes down what the file has. One VitaSharp put in the list stays so.</summary>
    public void Set(string file, string titleId, bool own)
    {
        var now = new FileInfo(file);
        Package? old = _packages.GetValueOrDefault(file);
        var package = new Package(titleId, now.Length, now.LastWriteTimeUtc.Ticks, own || old?.Own == true);
        _changed |= package != old;
        _packages[file] = package;
    }

    /// <summary>Forgets the files that are gone; returns the ones VitaSharp put in the list.</summary>
    public List<string> TakeMissing()
    {
        var missing = _packages.Where(static entry => !File.Exists(entry.Key)).ToList();
        foreach ((string file, Package _) in missing)
        {
            _changed |= _packages.Remove(file);
        }

        return missing.Where(static entry => entry.Value.Own).Select(static entry => entry.Key).ToList();
    }

    public void Save()
    {
        if (_changed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_record)!);
            string written = _record + ".new";
            File.WriteAllLines(written, _packages.Select(static entry => string.Create(CultureInfo.InvariantCulture,
                $"{(entry.Value.Own ? 1 : 0)}\t{entry.Value.Size}\t{entry.Value.Written}\t{entry.Value.TitleId}\t{entry.Key}")));
            File.Move(written, _record, overwrite: true);
            _changed = false;
        }
    }

    private sealed record Package(string TitleId, long Size, long Written, bool Own);
}
