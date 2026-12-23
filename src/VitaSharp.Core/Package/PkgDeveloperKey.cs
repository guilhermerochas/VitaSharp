namespace VitaSharp.Core.Package;

/// <summary>
/// The key SceNpDrm opens developer packages with (non-finalized .pkg files made with the SDK's tools, as many community
/// themes are). It is read from the installed firmware's SceNpDrm, never kept by the emulator.
/// </summary>
public static class PkgDeveloperKey
{
    /// <summary>The size of the key: an RSA-2048 private key in CRT form (p, q, dp, dq, qinv; 0x80 little-endian bytes
    /// each, as FW 3.74's SceNpDrm keeps it).</summary>
    public const int Size = 5 * 0x80;

    /// <summary>The key source for <see cref="PkgReader"/>: the SceNpDrm installed under <paramref name="fsRoot"/>, read
    /// when a developer package asks for it; null without that firmware.</summary>
    public static Func<byte[]?> FromFirmware(string fsRoot) => () => Hle.Modules.SystemServicesVsh.DeveloperPackageKeyFor(fsRoot);
}
