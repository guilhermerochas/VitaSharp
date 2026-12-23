using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using VitaSharp.Core.Crypto;
using VitaSharp.Core.Io;
using VitaSharp.Core.Package;

namespace VitaSharp.Tests;

/// <summary>
/// Developer packages (non-finalized .pkg files made with the SDK's tools, as many community themes are), opened as FW
/// 3.74's SceNpDrm opens them: the key comes from the header's info block 0xF, decrypted with SceNpDrm's RSA key. The
/// package and its RSA key are made here; the real key is only in the installed firmware.
/// </summary>
public sealed class DeveloperPkgTests : IDisposable
{
    public const string ContentId = "HB0000-TEST00001_00-THEMETEST0000001";
    public const string ThemeXml = """<theme format-ver="01.00" package="0"><InfomationProperty><m_title><m_default>Dev</m_default></m_title></InfomationProperty></theme>""";

    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-devpkg-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>A developer package and the key (<see cref="PkgDeveloperKey"/>'s form) it opens with.</summary>
    public sealed record Package(byte[] Bytes, byte[] Key);

    /// <summary>A developer theme package, laid out as the SDK's tools lay one out: header type 1 with revision 0, the
    /// extended header's key byte 0xC0, info block 0xF at 0x5D0 (its RSA-encrypted key at +0x100), the data area under
    /// AES-128-CTR with the key derived from it, and a zeroed licence in sce_sys/package/temp.bin.</summary>
    public static Package BuildTheme(byte keyFlags = 0xC0, params (string Name, byte[]? Data)[] files)
    {
        byte[] sfo = PkgFixture.Sfo(("CATEGORY", "ac"), ("CONTENT_ID", ContentId), ("TITLE", "Dev"), ("TITLE_ID", ContentId[7..16]));
        var all = new List<(string Name, byte[]? Data)>
        {
            ("sce_sys", null), ("sce_sys/param.sfo", sfo), ("sce_sys/package", null), ("sce_sys/package/temp.bin", new byte[0x200]),
        };
        all.AddRange(files.Length > 0 ? files : [("theme.xml", Encoding.UTF8.GetBytes(ThemeXml))]);

        var area = new MemoryStream();
        area.Write(new byte[all.Count * 32]);
        var names = new List<(int Offset, int Length)>();
        foreach ((string name, byte[]? _) in all)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            names.Add(((int)area.Length, bytes.Length));
            area.Write(bytes);
            Align(area);
        }

        var offsets = new List<long>();
        foreach ((string _, byte[]? data) in all)
        {
            offsets.Add(area.Length);
            if (data != null)
            {
                area.Write(data);
                Align(area);
            }
        }

        byte[] plain = area.ToArray();
        for (int i = 0; i < all.Count; i++)
        {
            Span<byte> item = plain.AsSpan(i * 32);
            BinaryPrimitives.WriteUInt32BigEndian(item, (uint)names[i].Offset);
            BinaryPrimitives.WriteUInt32BigEndian(item[4..], (uint)names[i].Length);
            BinaryPrimitives.WriteUInt64BigEndian(item[8..], (ulong)offsets[i]);
            BinaryPrimitives.WriteUInt64BigEndian(item[16..], (ulong)(all[i].Data?.Length ?? 0));
            BinaryPrimitives.WriteUInt32BigEndian(item[24..], all[i].Data == null ? 4u : 3u);
        }

        const int InfoOffset = 0x280, KeyBlock = 0x5D0, KeyBlockSize = 0x320, SfoOffset = 0x900, DataOffset = 0xF10;
        byte[] package = new byte[DataOffset + plain.Length];
        Span<byte> header = package;
        BinaryPrimitives.WriteUInt32BigEndian(header, 0x7F504B47);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], 0x00000001); // revision 0 (not finalized), type 1
        BinaryPrimitives.WriteUInt32BigEndian(header[8..], InfoOffset);
        BinaryPrimitives.WriteUInt32BigEndian(header[0xC..], 4);
        BinaryPrimitives.WriteUInt32BigEndian(header[0x14..], (uint)all.Count);
        BinaryPrimitives.WriteUInt64BigEndian(header[0x18..], (ulong)package.Length);
        BinaryPrimitives.WriteUInt64BigEndian(header[0x20..], DataOffset);
        BinaryPrimitives.WriteUInt64BigEndian(header[0x28..], (ulong)plain.Length);
        Encoding.ASCII.GetBytes(ContentId).CopyTo(header[0x30..]);
        RandomNumberGenerator.Fill(header.Slice(0x60, 0x20)); // the QA digest and the (unused) retail IV
        BinaryPrimitives.WriteUInt32BigEndian(header[0xC0..], 0x7F657874);
        header[0xE4] = keyFlags;
        header[0xE7] = 2;
        BinaryPrimitives.WriteUInt32BigEndian(header[0xE8..], KeyBlock + KeyBlockSize);

        int info = InfoOffset;
        void Info(uint type, uint first, uint second, int size = 8)
        {
            BinaryPrimitives.WriteUInt32BigEndian(package.AsSpan(info), type);
            BinaryPrimitives.WriteUInt32BigEndian(package.AsSpan(info + 4), (uint)size);
            BinaryPrimitives.WriteUInt32BigEndian(package.AsSpan(info + 8), first);
            if (size >= 8)
            {
                BinaryPrimitives.WriteUInt32BigEndian(package.AsSpan(info + 12), second);
            }

            info += 8 + size;
        }

        Info(2, 0x1F, 0, 4);
        Info(13, 0, (uint)(all.Count * 32));
        Info(14, SfoOffset, (uint)sfo.Length);
        Info(15, KeyBlock, KeyBlockSize);
        sfo.CopyTo(package, SfoOffset);

        // the key: 32 bytes under SceNpDrm's RSA key (PKCS#1 v1.5), the first 16 its AES key, which encrypts the QA
        // digest into the data's key and counter
        using var rsa = RSA.Create(2048);
        byte[] message = RandomNumberGenerator.GetBytes(32);
        rsa.Encrypt(message, RSAEncryptionPadding.Pkcs1).CopyTo(package, KeyBlock + 0x100);
        byte[] dataKey = new byte[16];
        AesUtil.EcbEncrypt(message.AsSpan(0, 16), header.Slice(0x60, 16), dataKey);
        using (var ctr = new AesUtil.Ctr(dataKey))
        {
            ctr.Transform(plain, AesUtil.CounterAt(dataKey, 0));
        }

        plain.CopyTo(package, DataOffset);
        return new Package(package, KeyOf(rsa.ExportParameters(true)));
    }

    /// <summary>An RSA private key in SceNpDrm's form: p, q, dp, dq and qinv, 0x80 little-endian bytes each.</summary>
    private static byte[] KeyOf(RSAParameters parameters)
    {
        byte[] key = new byte[PkgDeveloperKey.Size];
        byte[][] parts = [parameters.P!, parameters.Q!, parameters.DP!, parameters.DQ!, parameters.InverseQ!];
        for (int i = 0; i < parts.Length; i++)
        {
            byte[] part = (byte[])parts[i].Clone();
            Array.Reverse(part);
            part.CopyTo(key, i * 0x80);
        }

        return key;
    }

    private static void Align(MemoryStream stream)
    {
        while (stream.Length % 16 != 0)
        {
            stream.WriteByte(0);
        }
    }

    [Fact]
    public void ADeveloperPackageOpensWithSceNpDrmsKey()
    {
        Package package = BuildTheme();
        using var reader = new PkgReader(new MemoryStream(package.Bytes), () => package.Key);
        Assert.True(reader.IsDeveloperPackage);
        Assert.Equal(0x5D0u, reader.DeveloperKeyOffset);
        Assert.Equal(["sce_sys", "sce_sys/param.sfo", "sce_sys/package", "sce_sys/package/temp.bin", "theme.xml"], reader.Entries.Select(e => e.Name));
        Assert.Equal(PkgKind.VitaTheme, reader.Kind);
        var output = new MemoryStream();
        reader.Extract(reader.Entries.Single(e => e.Name == "theme.xml"), output);
        Assert.Equal(ThemeXml, Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public void ADeveloperPackageWithoutTheFirmwareIsRefusedSayingSo()
    {
        Package package = BuildTheme();
        string message = Assert.Throws<InvalidDataException>(() => new PkgReader(new MemoryStream(package.Bytes), () => null)).Message;
        Assert.Contains("developer package", message);
        Assert.Contains("no firmware", message);
        Assert.Contains("no firmware", Assert.Throws<InvalidDataException>(() => new PkgReader(new MemoryStream(package.Bytes))).Message);
    }

    [Fact]
    public void ADeveloperPackageWithAnotherKeyIsRefusedSayingSo()
    {
        Package package = BuildTheme();
        Package other = BuildTheme();
        Assert.Contains("developer package", Assert.Throws<InvalidDataException>(() => new PkgReader(new MemoryStream(package.Bytes), () => other.Key)).Message);
    }

    [Fact]
    public void TheOtherKindOfDeveloperPackageIsRefusedSayingSo()
    {
        // key byte 0x80 without 0x40: SceNpDrm refuses it (0x80871020) before it asks for any key
        Package package = BuildTheme(keyFlags: 0x80);
        Assert.Contains("developer package", Assert.Throws<InvalidDataException>(() => new PkgReader(new MemoryStream(package.Bytes), () => package.Key)).Message);
    }

    [Fact]
    public void ADeveloperThemeInstallsWithTheLicenceItCarries()
    {
        Package package = BuildTheme();
        string ux0 = FirmwareLayout.Themes.DeviceRoot(_root);
        PkgInfo info = PkgInstaller.Inspect(new MemoryStream(package.Bytes), () => package.Key);
        Assert.True(info.IsDeveloperPackage);
        var log = new List<string>();
        InstalledTitle installed = PkgInstaller.Install(new MemoryStream(package.Bytes), [], ux0, log.Add, developerKey: () => package.Key);
        string themeId = FirmwareLayout.ThemeId(ContentId);
        Assert.Equal(FirmwareLayout.Themes.Host(_root, themeId), installed.Path);
        Assert.Equal(ThemeXml, File.ReadAllText(Path.Combine(installed.Path, "theme.xml")));
        Assert.Equal(new byte[0x200], File.ReadAllBytes(Path.Combine(installed.Path, "sce_sys", "package", "work.bin")));
        Assert.Equal(new byte[0x200], File.ReadAllBytes(FirmwareLayout.ThemeLicenses.Host(_root, themeId, PkgInstaller.AccountRifName)));
        Assert.Contains("pkg: debug package, key from SceNpDrm (entry 0xF @0x5D0)", log);
    }

    [Fact]
    public void ADeveloperThemesFilesAreInstalledAsTheyAreInThePackage()
    {
        // the SDK's tools keep the files in the clear next to a PFS image description (sce_pfs) the console opens with
        // its developer key; the files are installed as they are and the description is left out
        Package package = BuildTheme(files:
        [
            ("theme.xml", Encoding.UTF8.GetBytes(ThemeXml)), ("sce_pfs", null), ("sce_pfs/files.db", new byte[0x400]),
            ("sce_pfs/unicv.db", new byte[0x400]),
        ]);
        string ux0 = FirmwareLayout.Themes.DeviceRoot(_root);
        var log = new List<string>();
        InstalledTitle installed = PkgInstaller.Install(new MemoryStream(package.Bytes), [], ux0, log.Add, developerKey: () => package.Key);
        Assert.Equal(ThemeXml, File.ReadAllText(Path.Combine(installed.Path, "theme.xml")));
        Assert.False(Directory.Exists(Path.Combine(installed.Path, "sce_pfs")));
        Assert.Contains("pkg: debug package, files installed as stored (sce_pfs left out)", log);
    }

    [Fact]
    public void ARetailPackageWithRevisionZeroStillOpensWithTheRetailKey()
    {
        // PkgFixture writes revision 0 with key type 2 and no developer flag: as before, the retail key, no key asked
        byte[] package = PkgFixture.BuildTheme("EP0001-PCSE00000_00-0000000000000001", ("theme.xml", Encoding.UTF8.GetBytes(ThemeXml)));
        using var reader = new PkgReader(new MemoryStream(package), () => throw new InvalidOperationException("no key is asked"));
        Assert.False(reader.IsDeveloperPackage);
        Assert.Contains(reader.Entries, e => e.Name == "theme.xml");
    }
}
