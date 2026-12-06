namespace VitaSharp.Core.Package;

/// <summary>Installs a game card image (.vci) into ux0 (not implemented yet).</summary>
public static class VciInstaller
{
    /// <summary>The file extension of a game card image.</summary>
    public const string Extension = ".vci";

    /// <summary>Whether <paramref name="path"/> starts with the VCI header.</summary>
    public static bool IsVci(string path) => false;

    /// <summary>The title key of the card's application.</summary>
    public static byte[] DeriveKlicensee(ReadOnlySpan<byte> cardKeys, ReadOnlySpan<byte> cardLicense) => new byte[16];

    /// <summary>Installs the card image at <paramref name="vciPath"/>.</summary>
    public static InstalledTitle Install(string vciPath, string ux0Root, Action<string>? log = null,
                                         Action<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using FileStream stream = File.OpenRead(vciPath);
        return Install(stream, ux0Root, log, progress, cancellationToken);
    }

    /// <summary>Installs the card image read from <paramref name="vci"/>.</summary>
    public static InstalledTitle Install(Stream vci, string ux0Root, Action<string>? log = null,
                                         Action<InstallProgress>? progress = null, CancellationToken cancellationToken = default) =>
        new("", "", "", PkgContentType.App);
}

/// <summary>Where an installed application came from (not recorded yet).</summary>
public static class InstallMedia
{
    /// <summary>A game card image.</summary>
    public const string Vci = "vci";

    /// <summary>The F8 line's value for the application in <paramref name="appDir"/>.</summary>
    public static string Describe(string appDir) => "";
}
