using System.Globalization;

namespace VitaSharp.Core.RetroArch;

/// <summary>
/// Which package file each game of the core's data folder was installed from (installed-packages.txt, beside the core's
/// data). An installation is written down before it starts, so one that was interrupted is known and done again.
/// </summary>
public sealed class InstalledPackages
{
    private const string FileName = "installed-packages.txt";

    /// <summary>The time of a package whose installation has not ended.</summary>
    private const long Unfinished = 0;

    private readonly string _record;
    private readonly Dictionary<string, (long Written, string Package)> _packages = [];

    public InstalledPackages(string folder)
    {
        _record = Path.Combine(folder, FileName);
        foreach (string line in File.Exists(_record) ? File.ReadAllLines(_record) : [])
        {
            if (line.Split('\t') is [string written, string installed, string package]
                && long.TryParse(written, NumberStyles.None, CultureInfo.InvariantCulture, out long time))
            {
                _packages[installed] = (time, package);
            }
        }
    }

    /// <summary>The name of an installed folder in the record.</summary>
    public static string Key(string fsRoot, string folder)
    {
        return Path.GetRelativePath(Path.GetFullPath(fsRoot), Path.GetFullPath(folder)).Replace('\\', '/');
    }

    public bool Knows(string installed)
    {
        return _packages.ContainsKey(installed);
    }

    /// <summary>A package was completely installed there, and <paramref name="package"/> is not newer.</summary>
    public bool IsCurrent(string installed, string package)
    {
        return _packages.TryGetValue(installed, out (long Written, string Package) from)
            && from.Written != Unfinished && File.GetLastWriteTimeUtc(package).Ticks <= from.Written;
    }

    /// <summary>The file it was completely installed from, which may be gone.</summary>
    public string? PackageOf(string installed)
    {
        return _packages.TryGetValue(installed, out (long Written, string Package) from) && from.Written != Unfinished ? from.Package : null;
    }

    public void Start(string installed, string package)
    {
        Write(installed, Unfinished, package);
    }

    public void Finish(string installed, string package)
    {
        Write(installed, File.GetLastWriteTimeUtc(package).Ticks, package);
    }

    private void Write(string installed, long time, string package)
    {
        _packages[installed] = (time, package);
        Directory.CreateDirectory(Path.GetDirectoryName(_record)!);
        string written = _record + ".new";
        File.WriteAllLines(written, _packages.Select(static entry =>
            string.Create(CultureInfo.InvariantCulture, $"{entry.Value.Written}\t{entry.Key}\t{entry.Value.Package}")));
        File.Move(written, _record, overwrite: true);
    }
}
