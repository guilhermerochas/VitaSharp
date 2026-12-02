using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Compat.Psp;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The open boot's first stage (docs/notes/psp-compat.md, "Open boot"): the reader of the Vita's PSP flash0 package
/// (pcff) as SceCompat's InitEx leaves it at PSP 0x8B000000: the {name, data, size} table, each <c>~PSP</c> header
/// (attribute, decrypted size, file size, tag) and the F8 lines (<c>pcff:</c>, <c>pcff problem:</c>, the
/// <c>boot: open stage=pcff</c> stage). Every package is synthetic, built here (nothing of the firmware).
/// </summary>
public sealed class PcffPackageTests
{
    private const uint KernelTag = 0x4C94A1F0, UserTag = 0x457B9AF0, VshTag = 0x457B90F0;

    /// <summary>A <c>~PSP</c> file: the 0x150-byte header (attribute, decrypted size, file size, tag) and a payload.</summary>
    internal static byte[] PspModule(uint tag, int payload = 0x40, ushort attribute = 0x1007, int? fileSizeField = null)
    {
        byte[] file = new byte[PcffPackage.HeaderSize + payload];
        BinaryPrimitives.WriteUInt32LittleEndian(file, PcffPackage.PspMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(PcffPackage.AttributeOffset), attribute);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(PcffPackage.DecryptedSizeOffset), (uint)payload * 2);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(PcffPackage.FileSizeOffset), (uint)(fileSizeField ?? file.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(PcffPackage.TagOffset), tag);
        return file;
    }

    /// <summary>A package as SceSblFwLoader leaves it: the table (one entry per file, then a zero entry), the names, then
    /// the files 0x40-aligned, all pointers PSP addresses from 0x8B000000.</summary>
    internal static byte[] Package(params (string Name, byte[] Data)[] files)
    {
        int namesAt = (files.Length + 1) * PcffPackage.EntrySize;
        int cursor = namesAt;
        int[] nameOffsets = new int[files.Length];
        for (int i = 0; i < files.Length; i++)
        {
            nameOffsets[i] = cursor;
            cursor += files[i].Name.Length + 1;
        }

        int[] dataOffsets = new int[files.Length];
        for (int i = 0; i < files.Length; i++)
        {
            cursor = (cursor + 0x3F) & ~0x3F;
            dataOffsets[i] = cursor;
            cursor += files[i].Data.Length;
        }

        byte[] image = new byte[cursor];
        for (int i = 0; i < files.Length; i++)
        {
            Span<byte> entry = image.AsSpan(i * PcffPackage.EntrySize);
            BinaryPrimitives.WriteUInt32LittleEndian(entry, PcffPackage.BaseAddress + (uint)nameOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], PcffPackage.BaseAddress + (uint)dataOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], (uint)files[i].Data.Length);
            Encoding.ASCII.GetBytes(files[i].Name).CopyTo(image, nameOffsets[i]);
            files[i].Data.CopyTo(image, dataOffsets[i]);
        }

        return image;
    }

    /// <summary>A valid package: the boot config and a kernel module with the kernel tag, a user library, the one
    /// public-tag module and a plain file. Every file read, the modules counted per tag, the boot stage ok.</summary>
    [Fact]
    public void AValidTableListsEveryFileAndCountsTheTags()
    {
        byte[] font = [0, 0, 0x88, 1, 2, 3];
        byte[] image = Package(
            ("/kd/pspbtcnf.bin", PspModule(KernelTag)),
            ("/kd/sysmem.prx", PspModule(KernelTag, 0x80)),
            ("/kd/libaac.prx", PspModule(UserTag, attribute: 0x0006)),
            ("/vsh/module/hvauth_r.prx", PspModule(VshTag)),
            ("/font/ltn0.pgf", font));

        var package = PcffPackage.Read(image);

        Assert.Equal(PcffProblem.None, package.Problem);
        Assert.Equal(5, package.Files.Count);
        Assert.Equal(4, package.Modules);
        PcffFile sysmem = package.Files[1];
        Assert.Equal("/kd/sysmem.prx", sysmem.Name);
        Assert.True(sysmem.IsModule);
        Assert.Equal(KernelTag, sysmem.Tag);
        Assert.Equal((ushort)0x1007, sysmem.Attribute);
        Assert.Equal(0x100u, sysmem.DecryptedSize);
        Assert.Equal((uint)(PcffPackage.HeaderSize + 0x80), sysmem.Size);
        Assert.Equal((ushort)0x0006, package.Files[2].Attribute);
        PcffFile plain = package.Files[4];
        Assert.False(plain.IsModule);
        Assert.Equal(6u, plain.Size);
        Assert.Equal(PcffPackage.BaseAddress, plain.Address & 0xFF000000);
        Assert.Equal(
            [$"pcff: 4 modules in 5 files (0x{image.Length:X} bytes), tags {{0x4C94A1F0 kernel x2, 0x457B9AF0 user x1, 0x457B90F0 vsh x1}}"],
            package.DiagnosticLines());
        Assert.Equal("stage=pcff module=- tag=- result=ok files=5 modules=4", package.BootStage());
    }

    /// <summary>An entry whose data runs past the loaded package (the image cut short), an entry whose name points
    /// past it, and a table without its end: each is "truncated" with the entry and where it ends.</summary>
    [Fact]
    public void AnEntryPastTheEndOfThePackageIsTruncated()
    {
        byte[] full = Package(("/kd/pspbtcnf.bin", PspModule(KernelTag)), ("/kd/loadcore.prx", PspModule(KernelTag)));
        byte[] cut = full.AsSpan(0, full.Length - 0x10).ToArray();

        var package = PcffPackage.Read(cut);

        Assert.Equal(PcffProblem.Truncated, package.Problem);
        Assert.Equal("/kd/loadcore.prx", package.ProblemFile!.Value.Name);
        Assert.Equal(2, package.Files.Count);
        Assert.Equal(1, package.Modules); // the cut module's header is not read
        Assert.Equal(PcffProblem.None, package.Files[0].Problem);
        IReadOnlyList<string> lines = package.DiagnosticLines();
        Assert.StartsWith("pcff: 1 modules in 2 files", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("pcff problem: entry 1 \"/kd/loadcore.prx\" truncated: data 0x8B", lines[1], StringComparison.Ordinal);
        Assert.Contains($"is past the end of the package (0x{PcffPackage.BaseAddress + (uint)cut.Length:X8})", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("stage=pcff module=/kd/loadcore.prx tag=- result=truncated (data 0x8B", package.BootStage(), StringComparison.Ordinal);

        // a name pointer inside the package's range but past what was loaded
        byte[] badName = Package(("/kd/sysmem.prx", PspModule(KernelTag)));
        BinaryPrimitives.WriteUInt32LittleEndian(badName, PcffPackage.BaseAddress + 0x100000);
        var noName = PcffPackage.Read(badName);
        Assert.Equal(PcffProblem.Truncated, noName.Problem);
        Assert.Equal("pcff problem: entry 0 \"\" truncated: name at 0x8B100000 is outside the package or not terminated", noName.DiagnosticLines()[1]);
        Assert.StartsWith("stage=pcff module=- tag=- result=truncated", noName.BootStage(), StringComparison.Ordinal);

        // the table itself cut before its end entry
        byte[] table = Package(("/kd/a.prx", PspModule(KernelTag)), ("/kd/b.prx", PspModule(KernelTag)));
        var endless = PcffPackage.Read(table.AsSpan(0, PcffPackage.EntrySize + 4));
        Assert.Equal(PcffProblem.Truncated, endless.Problem);
        Assert.Equal("pcff problem: table truncated: entry 1: the table runs past the end of the package (0x10 bytes)", endless.DiagnosticLines()[^1]);
    }

    /// <summary>A file with the <c>~PSP</c> magic but shorter than the header, or whose header's file size differs
    /// from the table's, or whose decrypted size is 0: "bad-header", with the sizes.</summary>
    [Fact]
    public void AnInvalidPspHeaderIsReported()
    {
        byte[] shortModule = PspModule(KernelTag).AsSpan(0, 0x20).ToArray();
        var tooShort = PcffPackage.Read(Package(("/kd/sysmem.prx", shortModule)));
        Assert.Equal(PcffProblem.BadHeader, tooShort.Problem);
        Assert.Equal("pcff problem: entry 0 \"/kd/sysmem.prx\" bad-header: ~PSP file of 0x20 bytes, shorter than its 0x150-byte header", tooShort.DiagnosticLines()[1]);
        Assert.Equal("stage=pcff module=/kd/sysmem.prx tag=- result=bad-header (~PSP file of 0x20 bytes, shorter than its 0x150-byte header)", tooShort.BootStage());

        var wrongSize = PcffPackage.Read(Package(
            ("/kd/pspbtcnf.bin", PspModule(KernelTag)),
            ("/kd/loadcore.prx", PspModule(KernelTag, fileSizeField: 0x1234))));
        Assert.Equal(PcffProblem.BadHeader, wrongSize.Problem);
        Assert.Equal("pcff problem: entry 1 \"/kd/loadcore.prx\" bad-header: ~PSP header file size 0x1234 differs from the table's 0x190", wrongSize.DiagnosticLines()[1]);
        Assert.StartsWith("stage=pcff module=/kd/loadcore.prx tag=0x4C94A1F0 result=bad-header", wrongSize.BootStage(), StringComparison.Ordinal);

        byte[] noDecryptedSize = PspModule(KernelTag);
        BinaryPrimitives.WriteUInt32LittleEndian(noDecryptedSize.AsSpan(PcffPackage.DecryptedSizeOffset), 0);
        var empty = PcffPackage.Read(Package(("/kd/init.prx", noDecryptedSize)));
        Assert.Equal(PcffProblem.BadHeader, empty.Problem);
        Assert.Equal("pcff problem: entry 0 \"/kd/init.prx\" bad-header: ~PSP header decrypted size is 0", empty.DiagnosticLines()[1]);
    }

    /// <summary>A module whose tag is none of the pcff's: "unknown-tag" with the tag, counted as unknown; the first
    /// problem in table order decides the boot line, and every problem file gets its line.</summary>
    [Fact]
    public void AnUnknownTagIsReportedWithItsValue()
    {
        var package = PcffPackage.Read(Package(
            ("/kd/pspbtcnf.bin", PspModule(KernelTag)),
            ("/kd/odd.prx", PspModule(0x12345678)),
            ("/kd/short.prx", PspModule(KernelTag).AsSpan(0, 0x10).ToArray())));

        Assert.Equal(PcffProblem.UnknownTag, package.Problem);
        Assert.Equal(
            [
                $"pcff: 3 modules in 3 files (0x{package.LoadedSize:X} bytes), tags {{0x4C94A1F0 kernel x1, 0x12345678 unknown x1}}",
                "pcff problem: entry 1 \"/kd/odd.prx\" unknown-tag: unknown tag 0x12345678",
                "pcff problem: entry 2 \"/kd/short.prx\" bad-header: ~PSP file of 0x10 bytes, shorter than its 0x150-byte header",
            ],
            package.DiagnosticLines());
        Assert.Equal("stage=pcff module=/kd/odd.prx tag=0x12345678 result=unknown-tag (unknown tag 0x12345678)", package.BootStage());
        Assert.Null(PcffPackage.TagRole(0x12345678));
        Assert.Equal("kernel", PcffPackage.TagRole(KernelTag));
    }

    /// <summary>A package whose first word is not a pointer into it (an image without a table), and one SceSblFwLoader
    /// did not load: no file lines, the reason in the pcff line and the boot stage.</summary>
    [Fact]
    public void NoTableOrNotLoadedSaysWhy()
    {
        byte[] image = new byte[0x100];
        BinaryPrimitives.WriteUInt32LittleEndian(image, 0x46465350);
        var package = PcffPackage.Read(image);
        Assert.Equal(PcffProblem.NoTable, package.Problem);
        Assert.Empty(package.Files);
        Assert.Equal(["pcff: not read: no file table at 0x8B000000 (first name pointer 0x46465350)"], package.DiagnosticLines());
        Assert.Equal("stage=pcff module=- tag=- result=no-table (no file table at 0x8B000000 (first name pointer 0x46465350))", package.BootStage());

        var tiny = PcffPackage.Read(new byte[4]);
        Assert.Equal(PcffProblem.NoTable, tiny.Problem);

        var failed = PcffPackage.NotLoaded(unchecked((int)0x80020004));
        Assert.Equal(["pcff: not read: SceSblFwLoader failed (0x80020004)"], failed.DiagnosticLines());
        Assert.Equal("stage=pcff module=- tag=- result=not-loaded (SceSblFwLoader failed (0x80020004))", failed.BootStage());
        Assert.Equal(["pcff: not read: InitEx has not loaded it"], PcffPackage.NotLoaded(0).DiagnosticLines());
    }
}
