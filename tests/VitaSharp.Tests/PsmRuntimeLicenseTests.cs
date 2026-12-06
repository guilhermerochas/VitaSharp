using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Crypto;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Package;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The licence an application's SELFs are decrypted with: the one of its own content. A licence holds the key of the
/// content its content ID names, so a folder with several licences gives each application the one that names it. The
/// licence folder of a PSM title built with Unity (ux0:license/app/&lt;PSM id&gt;) holds its own runtime's licence
/// (the runtime is another PS Vita application, with its own content ID) and can also hold the PSM title's licence:
/// that one opens nothing of the runtime (Front Wars: with the title's licence added there, sorted first, the runtime's
/// eboot.bin failed with "SELF metadata info padding mismatch (wrong key)"). The SELFs here are synthetic NPDRM
/// executables encrypted with synthetic keys, as the console's format lays them out; no real key or licence.
/// </summary>
[Collection("guest")]
public sealed class PsmRuntimeLicenseTests(GuestMemoryFixture fixture) : IDisposable
{
    private const string PsmTitle = "NPXX00001";
    private const string RuntimeTitle = "PCSX99990";
    private const string RuntimeContent = "XX0000-PCSX99990_00-RUNTIME000000000";
    private const string GameContent = "XX0000-NPXX00001_00-GAME000000000000";
    private const string VitaTitle = "PCSX99991";
    private const string VitaContent = "XX0000-PCSX99991_00-VITAGAME00000000";

    private static readonly byte[] s_runtimeKey = Enumerable.Range(0, 16).Select(i => (byte)(0x11 * (i + 1))).ToArray();
    private static readonly byte[] s_otherKey = Enumerable.Range(0, 16).Select(i => (byte)(0xC0 + i)).ToArray();
    private static readonly byte[] s_segment = Encoding.ASCII.GetBytes("synthetic segment of the program.");

    private readonly HleHarness _harness = new(fixture, "psmrtlic");

    public void Dispose() => _harness.Dispose();

    /// <summary>An NPDRM application SELF (key revision 0) with one encrypted segment (<see cref="s_segment"/>),
    /// encrypted for the klicensee <paramref name="klicensee"/> as the console's format has it: the metadata info is
    /// AES-CBC with the metadata key, then with the klicensee decrypted by the NPDRM key; the section keys after it
    /// with the info's key; the segment AES-CTR with a section key. With <paramref name="contentId"/>, the header has the
    /// NPDRM control info (type 5) naming that content, as an NPDRM SELF of the console does.</summary>
    internal static byte[] NpdrmSelf(byte[] klicensee, string? contentId = null)
    {
        const int HeaderLength = 0x400;
        const int SelfHeader = 32;
        const int AppInfo = 0x80;
        const int ElfHeader = 0xA0;
        const int ProgramHeaders = 0xE0;
        const int SegmentInfos = 0x100;
        const int ControlInfos = 0x120;
        const int NpdrmControlInfoSize = 0x110;
        int metadataOffset = contentId == null ? 0x140 : ControlInfos + NpdrmControlInfoSize + 0x10;
        byte[] file = new byte[HeaderLength + s_segment.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(file, 0x00454353);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), 3);
        file[8] = 0x40;
        file[9] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(10), (ushort)SceType.SELF);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(12), (uint)metadataOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(16), HeaderLength);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(24), (ulong)s_segment.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(SelfHeader + 24), AppInfo);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(SelfHeader + 32), ElfHeader);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(SelfHeader + 40), ProgramHeaders);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(SelfHeader + 56), SegmentInfos);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(SelfHeader + 72), ControlInfos);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(AppInfo + 12), (uint)SelfType.APP);
        if (contentId != null)
        {
            // NPDRM control info: type 5, its size, no next one; magic, finalized, DRM type, padding, the content ID
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(ControlInfos), 5);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(ControlInfos + 4), NpdrmControlInfoSize);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(ControlInfos + 16), 0x7F44524D);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(ControlInfos + 20), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(ControlInfos + 24), 3);
            Encoding.ASCII.GetBytes(contentId).CopyTo(file, ControlInfos + 32);
        }


        // ELF header with one loadable segment
        file[ElfHeader] = 0x7F;
        "ELF"u8.CopyTo(file.AsSpan(ElfHeader + 1));
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(ElfHeader + 44), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(ProgramHeaders), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(ProgramHeaders + 16), (uint)s_segment.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(ProgramHeaders + 20), (uint)s_segment.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(SegmentInfos), HeaderLength);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(SegmentInfos + 8), (ulong)s_segment.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(SegmentInfos + 16), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(SegmentInfos + 24), 1);

        // the segment, AES-CTR with the section key
        byte[] sectionKey = Enumerable.Range(0, 16).Select(i => (byte)(0x40 + i)).ToArray();
        byte[] sectionIv = Enumerable.Range(0, 16).Select(i => (byte)(0x90 + i)).ToArray();
        byte[] encrypted = (byte[])s_segment.Clone();
        using (var ctr = new AesUtil.Ctr(sectionKey))
        {
            ctr.Transform(encrypted, sectionIv.ToArray());
        }

        encrypted.CopyTo(file, HeaderLength);

        // metadata info: key, 16 zero bytes, iv, 16 zero bytes
        byte[] infoKey = Enumerable.Range(0, 16).Select(i => (byte)(0x20 + i)).ToArray();
        byte[] infoIv = Enumerable.Range(0, 16).Select(i => (byte)(0x70 + i)).ToArray();
        byte[] info = new byte[64];
        infoKey.CopyTo(info, 0);
        infoIv.CopyTo(info, 32);
        KeyEntry metadataKey = SelfKeys.Find(SelfKeys.Set0, KeyType.METADATA, SceType.SELF, 0, 0, SelfType.APP)!;
        byte[] byMetadataKey = new byte[64];
        AesUtil.CbcEncrypt(BinaryHelpers.FromHex(metadataKey.Key), BinaryHelpers.FromHex(metadataKey.Iv), info, byMetadataKey);
        KeyEntry npdrmKey = SelfKeys.Find(SelfKeys.Set0, KeyType.NPDRM, SceType.SELF, 0, 0, SelfType.APP)!;
        byte[] npdrmIv = BinaryHelpers.FromHex(npdrmKey.Iv);
        byte[] titleKey = new byte[16];
        AesUtil.CbcDecrypt(BinaryHelpers.FromHex(npdrmKey.Key), npdrmIv, klicensee, titleKey);
        AesUtil.CbcEncrypt(titleKey, npdrmIv, byMetadataKey, file.AsSpan(metadataOffset + 48, 64));

        // metadata header, one section (segment 0, AES-CTR with keys 0 and 1), the two keys
        byte[] rest = new byte[(HeaderLength - metadataOffset - 48 - 64) & ~15];
        BinaryPrimitives.WriteUInt32LittleEndian(rest.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(rest.AsSpan(16), 2);
        Span<byte> section = rest.AsSpan(32, 48);
        BinaryPrimitives.WriteUInt64LittleEndian(section, HeaderLength);
        BinaryPrimitives.WriteUInt64LittleEndian(section[8..], (ulong)s_segment.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(section[16..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(section[20..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(section[32..], 3);
        BinaryPrimitives.WriteUInt32LittleEndian(section[36..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(section[40..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(section[44..], 1);
        sectionKey.CopyTo(rest, 32 + 48);
        sectionIv.CopyTo(rest, 32 + 48 + 16);
        AesUtil.CbcEncrypt(infoKey, infoIv, rest, file.AsSpan(metadataOffset + 48 + 64, rest.Length));
        return file;
    }

    /// <summary>A PS Vita licence (content ID at 0x10, klicensee at 0x50).</summary>
    private static byte[] VitaLicence(string contentId, byte[] klicensee)
    {
        byte[] rif = new byte[0x200];
        Encoding.ASCII.GetBytes(contentId).CopyTo(rif, 0x10);
        klicensee.CopyTo(rif, 0x50);
        return rif;
    }

    /// <summary>A PSM title's licence (0x400 bytes; the account at 0x10, its content ID at 0x50, the key after): no PS
    /// Vita content key at 0x50.</summary>
    private static byte[] PsmLicence(string contentId)
    {
        byte[] rif = new byte[0x400];
        "PSM licence"u8.CopyTo(rif);
        BinaryPrimitives.WriteUInt64LittleEndian(rif.AsSpan(0x10), 0x0123456789ABCDEFUL);
        Encoding.ASCII.GetBytes(contentId).CopyTo(rif, 0x50);
        return rif;
    }

    private string Fs => _harness.Root;

    /// <summary>A PS Vita application folder with an eboot.bin encrypted for <paramref name="klicensee"/> and its
    /// param.sfo (CONTENT_ID <paramref name="contentId"/>; null: none).</summary>
    private static string Application(string dir, string titleId, string? contentId, byte[] klicensee)
    {
        Directory.CreateDirectory(Path.Combine(dir, "sce_sys"));
        File.WriteAllBytes(Path.Combine(dir, "eboot.bin"), NpdrmSelf(klicensee));
        (string, string)[] values = contentId == null
            ? [("TITLE_ID", titleId), ("CATEGORY", "gd")]
            : [("TITLE_ID", titleId), ("CONTENT_ID", contentId), ("CATEGORY", "gd")];
        File.WriteAllBytes(Path.Combine(dir, "sce_sys", "param.sfo"), PkgFixture.Sfo(values));
        return dir;
    }

    private string LicenceFolder(string titleId)
    {
        string dir = Path.Combine(Fs, "ux0", "license", "app", titleId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>The own runtime of a PSM title (ux0:psm/&lt;id&gt;/runtime) with its licence where the promote keeps it.</summary>
    private string PsmRuntime()
    {
        string runtime = Application(Path.Combine(Fs, "ux0", "psm", PsmTitle, "runtime"), RuntimeTitle, RuntimeContent, s_runtimeKey);
        File.WriteAllBytes(Path.Combine(LicenceFolder(PsmTitle), "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(RuntimeContent, s_runtimeKey));
        return runtime;
    }

    private static byte[] Decrypt(string appDir, string? licence) =>
        SelfDecryptor.ToElf(File.ReadAllBytes(Path.Combine(appDir, "eboot.bin")), licence == null ? null : PkgInstaller.ReadKlicensee(licence));

    private static void AssertDecrypts(string appDir, string? licence) =>
        Assert.True(Decrypt(appDir, licence).AsSpan().IndexOf(s_segment) > 0, "the segment comes out in plaintext");

    [Fact]
    public void TheSyntheticSelfOpensOnlyWithItsOwnKlicensee()
    {
        string dir = Application(Path.Combine(Fs, "ux0", "app", VitaTitle), VitaTitle, VitaContent, s_runtimeKey);
        string good = Path.Combine(LicenceFolder(VitaTitle), "good.rif");
        string other = Path.Combine(LicenceFolder(VitaTitle), "other.rif");
        File.WriteAllBytes(good, VitaLicence(VitaContent, s_runtimeKey));
        File.WriteAllBytes(other, VitaLicence(VitaContent, s_otherKey));

        AssertDecrypts(dir, good);
        InvalidDataException e = Assert.Throws<InvalidDataException>(() => Decrypt(dir, other));
        Assert.Contains("padding mismatch", e.InnerException?.Message);
    }

    [Fact]
    public void ThePsmTitlesLicenceNextToItsRuntimesIsNotUsedForTheRuntime()
    {
        string runtime = PsmRuntime();
        // the title's own licence, named for the account, sorts before the runtime's
        File.WriteAllBytes(Path.Combine(LicenceFolder(PsmTitle), "27c9783aef960c9e137aec8dd853bf79.rif"), PsmLicence(GameContent));

        string? licence = TitleLicense.FindFile(Fs, runtime, RuntimeTitle, RuntimeContent);

        Assert.Equal("6488b73b912a753a492e2714e9b38bc7.rif", Path.GetFileName(licence));
        AssertDecrypts(runtime, licence);
    }

    [Fact]
    public void TheEmulatorLoadsThePsmRuntimeWithTheRuntimesLicenceAndLogsWhichOne()
    {
        string runtime = PsmRuntime();
        File.WriteAllBytes(Path.Combine(LicenceFolder(PsmTitle), "27c9783aef960c9e137aec8dd853bf79.rif"), PsmLicence(GameContent));

        // the synthetic program is no loadable module: what matters is the key it got and that it decrypted
        Exception? failure = Record.Exception(() => _harness.Emu.LoadTitle(runtime, "eboot.bin"));

        Assert.False(failure is InvalidDataException { Message: "Unable to decrypt SELF metadata" }, failure?.ToString());
        Assert.Equal(s_runtimeKey, _harness.Emu.Klicensee);
        Assert.StartsWith("6488b73b912a753a492e2714e9b38bc7.rif in ux0:license/app/" + PsmTitle, _harness.Emu.KlicenseeSource);
        Assert.Contains("names the application's content", _harness.Emu.KlicenseeSource);
    }

    [Fact]
    public void APsmRuntimeWhoseFolderHasOnlyItsOwnLicenceKeepsIt()
    {
        // the title's licence only in its RO/License: the runtime as before
        string runtime = PsmRuntime();
        string roLicense = Path.Combine(Fs, "ux0", "psm", PsmTitle, "RO", "License");
        Directory.CreateDirectory(roLicense);
        File.WriteAllBytes(Path.Combine(roLicense, "title.rif"), PsmLicence(GameContent));

        string? licence = TitleLicense.FindFile(Fs, runtime, RuntimeTitle, RuntimeContent);

        Assert.Equal("6488b73b912a753a492e2714e9b38bc7.rif", Path.GetFileName(licence));
        Assert.Equal(licence, TitleLicense.FindFile(Fs, runtime, RuntimeTitle));
        AssertDecrypts(runtime, licence);
    }

    [Fact]
    public void AVitaGamesOnlyLicenceIsUsedWhateverItsContentId()
    {
        string dir = Application(Path.Combine(Fs, "ux0", "app", VitaTitle), VitaTitle, VitaContent, s_runtimeKey);
        // a licence whose content ID differs from the param.sfo (another region's label): the first one, as before
        File.WriteAllBytes(Path.Combine(LicenceFolder(VitaTitle), "6488b73b912a753a492e2714e9b38bc7.rif"),
            VitaLicence("XX0000-PCSX99991_00-OTHERLABEL000000", s_runtimeKey));

        string? licence = TitleLicense.FindFile(Fs, dir, VitaTitle, VitaContent);

        Assert.Equal(TitleLicense.FindFile(Fs, dir, VitaTitle), licence);
        AssertDecrypts(dir, licence);
    }

    [Fact]
    public void AVitaGamesLicenceIsChosenOverAnAddOnsInTheSameFolder()
    {
        string dir = Application(Path.Combine(Fs, "ux0", "app", VitaTitle), VitaTitle, VitaContent, s_runtimeKey);
        string folder = LicenceFolder(VitaTitle);
        File.WriteAllBytes(Path.Combine(folder, "0000addon.rif"), VitaLicence("XX0000-PCSX99991_00-ADDON00000000000", s_otherKey));
        File.WriteAllBytes(Path.Combine(folder, "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(VitaContent, s_runtimeKey));

        string? licence = TitleLicense.FindFile(Fs, dir, VitaTitle, VitaContent);

        Assert.Equal("6488b73b912a753a492e2714e9b38bc7.rif", Path.GetFileName(licence));
        AssertDecrypts(dir, licence);
    }

    [Fact]
    public void WorkBinAndApplicationsWithoutContentIdKeepTheOldChoice()
    {
        string dir = Application(Path.Combine(Fs, "ux0", "app", VitaTitle), VitaTitle, null, s_runtimeKey);
        string folder = LicenceFolder(VitaTitle);
        File.WriteAllBytes(Path.Combine(folder, "0000first.rif"), VitaLicence(VitaContent, s_runtimeKey));
        File.WriteAllBytes(Path.Combine(folder, "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(VitaContent, s_otherKey));

        Assert.Equal("0000first.rif", Path.GetFileName(TitleLicense.FindFile(Fs, dir, VitaTitle, "")));
        Assert.Equal("0000first.rif", Path.GetFileName(TitleLicense.FindFile(Fs, dir, VitaTitle, null)));

        // a work.bin in the application wins, as before
        string workBin = Path.Combine(dir, "sce_sys", "package", "work.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(workBin)!);
        File.WriteAllBytes(workBin, VitaLicence(VitaContent, s_runtimeKey));
        Assert.Equal(workBin, TitleLicense.FindFile(Fs, dir, VitaTitle, VitaContent));
        AssertDecrypts(dir, workBin);
    }

    // The licence of the content the SELF names (its NPDRM control info), not of the application's param.sfo: a PSM
    // title's own runtime is another application, and its eboot.bin names the runtime's content. Front Wars: the
    // licence that named the content of the runtime folder's param.sfo did not open the runtime's eboot.bin.

    /// <summary>The own runtime of a PSM title whose eboot.bin names <see cref="RuntimeContent"/> while its param.sfo
    /// names <paramref name="paramContent"/>.</summary>
    private string PsmRuntimeWithSelfContent(string paramContent)
    {
        string dir = Path.Combine(Fs, "ux0", "psm", PsmTitle, "runtime");
        Application(dir, RuntimeTitle, paramContent, s_runtimeKey);
        File.WriteAllBytes(Path.Combine(dir, "eboot.bin"), NpdrmSelf(s_runtimeKey, RuntimeContent));
        return dir;
    }

    [Fact]
    public void TheSelfsNpdrmHeaderNamesItsContent()
    {
        Assert.Equal(RuntimeContent, SelfDecryptor.NpdrmContentId(NpdrmSelf(s_runtimeKey, RuntimeContent)));
        Assert.Equal("", SelfDecryptor.NpdrmContentId(NpdrmSelf(s_runtimeKey)));
        Assert.Equal("", SelfDecryptor.NpdrmContentId([0x7F, (byte)'E', (byte)'L', (byte)'F']));
        // the control info does not change the decryption
        string dir = PsmRuntimeWithSelfContent(RuntimeContent);
        string licence = Path.Combine(LicenceFolder(PsmTitle), "6488b73b912a753a492e2714e9b38bc7.rif");
        File.WriteAllBytes(licence, VitaLicence(RuntimeContent, s_runtimeKey));
        AssertDecrypts(dir, licence);
    }

    [Fact]
    public void TheLicenceOfTheSelfsContentIsChosenOverTheOneOfTheApplicationsParamSfo()
    {
        // the folder holds X (the SELF's content, its key) and Y (the param.sfo's content, another key)
        string runtime = PsmRuntimeWithSelfContent(GameContent);
        string folder = LicenceFolder(PsmTitle);
        File.WriteAllBytes(Path.Combine(folder, "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(GameContent, s_otherKey));
        File.WriteAllBytes(Path.Combine(folder, "ffff0000runtime.rif"), VitaLicence(RuntimeContent, s_runtimeKey));

        string? licence = TitleLicense.FindFileForSelf(Fs, runtime, RuntimeTitle, RuntimeContent, GameContent);

        Assert.Equal("ffff0000runtime.rif", Path.GetFileName(licence));
        AssertDecrypts(runtime, licence);
    }

    [Fact]
    public void TheLicenceOfTheSelfsContentIsFoundInTheFolderOfThatContentsTitle()
    {
        // the application's folder has only the title's licence; the runtime's is where the firmware keeps a content's
        string runtime = PsmRuntimeWithSelfContent(GameContent);
        File.WriteAllBytes(Path.Combine(LicenceFolder(PsmTitle), "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(GameContent, s_otherKey));
        File.WriteAllBytes(Path.Combine(LicenceFolder(RuntimeTitle), "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(RuntimeContent, s_runtimeKey));

        string? licence = TitleLicense.FindFileForSelf(Fs, runtime, RuntimeTitle, RuntimeContent, GameContent);

        Assert.Equal(Path.Combine(LicenceFolder(RuntimeTitle), "6488b73b912a753a492e2714e9b38bc7.rif"), licence);
        AssertDecrypts(runtime, licence);
    }

    [Fact]
    public void WithoutALicenceOfTheSelfsContentTheOldChoiceStays()
    {
        string runtime = PsmRuntimeWithSelfContent(GameContent);
        string folder = LicenceFolder(PsmTitle);
        File.WriteAllBytes(Path.Combine(folder, "0000first.rif"), VitaLicence(VitaContent, s_otherKey));
        File.WriteAllBytes(Path.Combine(folder, "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(GameContent, s_runtimeKey));

        // no licence names the SELF's content: the one of the application's CONTENT_ID, then the first one, as before
        Assert.Equal(TitleLicense.FindFile(Fs, runtime, RuntimeTitle, GameContent), TitleLicense.FindFileForSelf(Fs, runtime, RuntimeTitle, RuntimeContent, GameContent));
        Assert.Equal(TitleLicense.FindFile(Fs, runtime, RuntimeTitle, "XX0000-PCSX99990_00-NOTHERE000000000"),
            TitleLicense.FindFileForSelf(Fs, runtime, RuntimeTitle, RuntimeContent, "XX0000-PCSX99990_00-NOTHERE000000000"));
        // a SELF without NPDRM content ID (fake SELF, older dump): as before
        Assert.Equal(TitleLicense.FindFile(Fs, runtime, RuntimeTitle, GameContent), TitleLicense.FindFileForSelf(Fs, runtime, RuntimeTitle, "", GameContent));
        Assert.Equal(TitleLicense.FindFile(Fs, runtime, RuntimeTitle, null), TitleLicense.FindFileForSelf(Fs, runtime, RuntimeTitle, null, null));
    }

    [Fact]
    public void AWorkBinStaysTheLicenceWhateverTheSelfNames()
    {
        string dir = Application(Path.Combine(Fs, "ux0", "app", VitaTitle), VitaTitle, VitaContent, s_runtimeKey);
        File.WriteAllBytes(Path.Combine(dir, "eboot.bin"), NpdrmSelf(s_runtimeKey, VitaContent));
        File.WriteAllBytes(Path.Combine(LicenceFolder(VitaTitle), "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(VitaContent, s_otherKey));
        string workBin = Path.Combine(dir, "sce_sys", "package", "work.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(workBin)!);
        File.WriteAllBytes(workBin, VitaLicence(VitaContent, s_runtimeKey));

        Assert.Equal(workBin, TitleLicense.FindFileForSelf(Fs, dir, VitaTitle, VitaContent, VitaContent));
    }

    [Fact]
    public void AVitaGameWhoseSelfNamesItsParamSfoContentKeepsItsLicence()
    {
        string dir = Application(Path.Combine(Fs, "ux0", "app", VitaTitle), VitaTitle, VitaContent, s_runtimeKey);
        File.WriteAllBytes(Path.Combine(dir, "eboot.bin"), NpdrmSelf(s_runtimeKey, VitaContent));
        string folder = LicenceFolder(VitaTitle);
        File.WriteAllBytes(Path.Combine(folder, "0000addon.rif"), VitaLicence("XX0000-PCSX99991_00-ADDON00000000000", s_otherKey));
        File.WriteAllBytes(Path.Combine(folder, "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(VitaContent, s_runtimeKey));

        string? licence = TitleLicense.FindFileForSelf(Fs, dir, VitaTitle, VitaContent, VitaContent);

        Assert.Equal(TitleLicense.FindFile(Fs, dir, VitaTitle, VitaContent), licence);
        AssertDecrypts(dir, licence);
    }

    [Fact]
    public void TheEmulatorDecryptsThePsmRuntimeWithTheLicenceOfItsSelfsContentAndLogsTheCandidates()
    {
        string runtime = PsmRuntimeWithSelfContent(GameContent);
        string folder = LicenceFolder(PsmTitle);
        File.WriteAllBytes(Path.Combine(folder, "6488b73b912a753a492e2714e9b38bc7.rif"), VitaLicence(GameContent, s_otherKey));
        File.WriteAllBytes(Path.Combine(folder, "ffff0000runtime.rif"), VitaLicence(RuntimeContent, s_runtimeKey));

        Exception? failure = Record.Exception(() => _harness.Emu.LoadTitle(runtime, "eboot.bin"));

        Assert.False(failure is InvalidDataException { Message: "Unable to decrypt SELF metadata" }, failure?.ToString());
        Assert.Equal(s_runtimeKey, _harness.Emu.Klicensee);
        Assert.Equal("ffff0000runtime.rif in ux0:license/app/" + PsmTitle + " (names the SELF's content)", _harness.Emu.KlicenseeSource);

        // the log line (also in the F8 capture) names the SELF's content and each candidate's, never a key
        string?[] recent = new string?[Log.RecentLineCount];
        int count = Log.CopyRecentLines(recent);
        string? line = recent.Take(count).LastOrDefault(l => l != null && l.Contains($"Licence of {RuntimeTitle}", StringComparison.Ordinal));
        Assert.NotNull(line);
        Assert.Contains($"SELF content {RuntimeContent}", line);
        Assert.Contains($"application CONTENT_ID {GameContent}", line);
        Assert.Contains($"6488b73b912a753a492e2714e9b38bc7.rif in {PsmTitle} {GameContent}", line);
        Assert.Contains($"ffff0000runtime.rif in {PsmTitle} {RuntimeContent}", line);
        Assert.DoesNotContain(Convert.ToHexString(s_runtimeKey), line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToHexString(s_otherKey), line, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A free PS Vita licence as the console has it (flags 0x000D at +6, no account at +8): the field at +0x50
    /// is the key bound by the secure processor, never the klicensee itself.</summary>
    private static byte[] FreeLicence(string contentId, byte[] boundKey)
    {
        byte[] rif = VitaLicence(contentId, boundKey);
        BinaryPrimitives.WriteUInt16BigEndian(rif.AsSpan(0), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(rif.AsSpan(6), 0x000D);
        return rif;
    }

    [Fact]
    public void TheDecryptFailureWithAFreeLicenceSaysItsKeyIsTheSecureProcessors()
    {
        // Front Wars: the runtime's own licence names its content, but it is the free one: its key is bound by the
        // secure processor, and the +0x50 field opens nothing
        string runtime = PsmRuntimeWithSelfContent(RuntimeContent);
        string licence = Path.Combine(LicenceFolder(PsmTitle), "6488b73b912a753a492e2714e9b38bc7.rif");
        File.WriteAllBytes(licence, FreeLicence(RuntimeContent, s_otherKey));

        Exception? failure = Record.Exception(() => _harness.Emu.LoadTitle(runtime, "eboot.bin"));

        Assert.IsType<InvalidDataException>(failure);
        string?[] recent = new string?[Log.RecentLineCount];
        int count = Log.CopyRecentLines(recent);
        string? line = recent.Take(count).LastOrDefault(l => l != null && l.Contains("Unable to decrypt SELF metadata with the key of the licence", StringComparison.Ordinal));
        Assert.NotNull(line);
        Assert.Contains("6488b73b912a753a492e2714e9b38bc7.rif in ux0:license/app/" + PsmTitle + " (names the SELF's content)", line);
        Assert.Contains("it is a free licence (flags 0x000D, without an account)", line);
        Assert.DoesNotContain(Convert.ToHexString(s_otherKey), line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OnlyAFreeLicenceWithoutAccountGetsTheSecureProcessorNote()
    {
        string folder = LicenceFolder(VitaTitle);
        string free = Path.Combine(folder, "free.rif");
        string clear = Path.Combine(folder, "clear.rif");
        string account = Path.Combine(folder, "account.rif");
        File.WriteAllBytes(free, FreeLicence(VitaContent, s_otherKey));
        File.WriteAllBytes(clear, VitaLicence(VitaContent, s_runtimeKey));
        byte[] withAccount = FreeLicence(VitaContent, s_otherKey);
        BinaryPrimitives.WriteUInt64BigEndian(withAccount.AsSpan(8), 0x0123456789ABCDEFUL);
        File.WriteAllBytes(account, withAccount);

        Assert.StartsWith("; it is a free licence", VitaSharp.Core.Emulator.SecureProcessorKeyNote(free));
        Assert.Equal("", VitaSharp.Core.Emulator.SecureProcessorKeyNote(clear));
        Assert.Equal("", VitaSharp.Core.Emulator.SecureProcessorKeyNote(account));
        Assert.Equal("", VitaSharp.Core.Emulator.SecureProcessorKeyNote(null));
        Assert.Equal("", VitaSharp.Core.Emulator.SecureProcessorKeyNote(Path.Combine(folder, "missing.rif")));
    }
}
