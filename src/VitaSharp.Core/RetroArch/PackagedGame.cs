using System.IO.Compression;
using VitaSharp.Core.Package;
using VitaSharp.Core.Package.Pfs;

namespace VitaSharp.Core.RetroArch;

/// <summary>A game inside a package that is not installed: its name and icon.</summary>
internal sealed record PackagedGame(string TitleId, string ContentId, string Title, byte[]? Icon)
{
    private const string IconFile = "sce_sys/icon0.png", ParamFile = "sce_sys/param.sfo";
    private const string Application = "gd";
    private const int LargestIcon = 4 << 20;
    private static readonly byte[] s_png = [0x89, 0x50, 0x4E, 0x47];

    /// <summary>Null: the package has no game (an update, an add-on, a theme).</summary>
    /// <param name="file">The .vpk, .zip or .pkg.</param>
    /// <param name="license">The licence of a content ID for a .pkg, or null: the icon of most is encrypted with it.</param>
    public static PackagedGame? Read(string file, Func<string, string, byte[]?> license)
    {
        return Path.GetExtension(file).Equals(".pkg", StringComparison.OrdinalIgnoreCase) ? ReadPkg(file, license) : ReadZip(file);
    }

    private static PackagedGame? ReadZip(string file)
    {
        using ZipArchive zip = ZipFile.OpenRead(file);
        if (!zip.Entries.Any(static entry => entry.Name.Equals("param.sfo", StringComparison.OrdinalIgnoreCase)))
        {
            return null; // a game of another console
        }

        VpkContentInfo? game = VpkInstaller.Inspect(zip, "").FirstOrDefault(static content =>
            content.Kind == VpkContentKind.App && content.Category.Trim() == Application);
        if (game == null)
        {
            return null;
        }

        byte[] param = Entry(zip, game.ArchivePrefix + ParamFile) ?? [];
        return new PackagedGame(game.TitleId, new Sfo(param).ContentId, game.Title, Entry(zip, game.ArchivePrefix + IconFile));
    }

    private static byte[]? Entry(ZipArchive zip, string name)
    {
        ZipArchiveEntry? found = zip.Entries.FirstOrDefault(entry =>
            entry.FullName.Replace('\\', '/').TrimStart('/').Equals(name, StringComparison.OrdinalIgnoreCase));
        if (found == null || found.Length > LargestIcon)
        {
            return null;
        }

        var content = new MemoryStream();
        using Stream stream = found.Open();
        stream.CopyTo(content);
        return content.ToArray();
    }

    private static PackagedGame? ReadPkg(string file, Func<string, string, byte[]?> license)
    {
        using var package = new PkgReader(file);
        var param = new Sfo(package.ParamSfo);
        return package.Kind == PkgKind.VitaApp && param.Category == Application
            ? new PackagedGame(package.TitleId, package.ContentId, param.Title, IconOf(package, () => license(file, package.ContentId)))
            : null;
    }

    /// <summary>The icon, decrypted as <see cref="PkgInstaller"/> does when the package encrypts it.</summary>
    private static byte[]? IconOf(PkgReader package, Func<byte[]?> findLicense)
    {
        byte[]? icon = Entry(package, IconFile);
        if (icon == null || icon.AsSpan().StartsWith(s_png))
        {
            return icon;
        }

        if (Entry(package, "sce_pfs/files.db") is not { } files || Entry(package, "sce_pfs/unicv.db") is not { } tables
            || findLicense() is not { } license)
        {
            return null;
        }

        PfsPlan plan = new PfsDecryptor(license.AsSpan(0x50, 16).ToArray()).Plan(files, tables);
        if (plan.Match(icon.Length, icon) is not { } table)
        {
            return null;
        }

        plan.Cipher(table).Decrypt(icon, 0);
        return icon[..(int)Math.Min(icon.Length, plan.Node(IconFile).Size)];
    }

    private static byte[]? Entry(PkgReader package, string name)
    {
        PkgEntry? found = package.Entries.FirstOrDefault(entry => !entry.IsDirectory && entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (found == null || found.DataSize > int.MaxValue / 4)
        {
            return null;
        }

        var content = new MemoryStream();
        package.Extract(found, content);
        return content.ToArray();
    }
}
