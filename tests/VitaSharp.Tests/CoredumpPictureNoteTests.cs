using System.IO.Compression;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// SYSTEM_INFO2 of a .psp2dmp (SceCoredump 3.74, 0x8101136c): a crash archive with the process's and the shell's pictures,
/// opened here with the ksceCoredumpCaf calls. Only a dump with the mask 0xF has it. Before, no dump did.
/// </summary>
[Collection("guest")]
public sealed class CoredumpPictureNoteTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Width = 480, Height = 272, Pitch = 512;

    private readonly HleHarness _harness = new(fixture, "coredumppic");

    public void Dispose() => _harness.Dispose();

    private VshBridge Bridge => _harness.Module<VshBridge>();

    private List<(string Name, uint Type, byte[] Descriptor)> Notes(uint mask)
    {
        string folder = Path.Combine(_harness.Root, "cores-picture");
        Bridge.CoredumpDirectory = folder;
        uint request = _harness.Alloc(0x40);
        GuestMemory.W32(request, 0x14);
        GuestMemory.W32(request + 4, mask);
        Assert.Equal(0, Call(Bridge, "ksceCoredump_A7D214A7", 0, 0u, _harness.Alloc(0x10), request));
        Bridge.WaitForCoredumps();
        return VshBridge.ReadCoreNotes(File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "psp2core-*.psp2dmp"))));
    }

    /// <summary>A picture of noise on the screen: the rows without the pitch's rest.</summary>
    private byte[] ShowPicture()
    {
        byte[] pixels = new byte[Pitch * Height * 4];
        new Random(1).NextBytes(pixels.AsSpan(0, pixels.Length / 2));
        uint picture = _harness.Alloc((uint)pixels.Length);
        pixels.CopyTo(GuestMemory.Span(picture, pixels.Length));
        uint frame = _harness.Alloc(0x18);
        uint[] words = [0x18, picture, Pitch, 0, Width, Height];
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(frame + (uint)i * 4, words[i]);
        }

        _harness.OnGuest(_ => Assert.Equal(0, Call(_harness.Module<Display>(), "sceDisplaySetFrameBuf", frame, 1u)));
        return Enumerable.Range(0, Height).SelectMany(y => pixels.AsSpan(y * Pitch * 4, Width * 4).ToArray()).ToArray();
    }

    private uint Copy(ReadOnlySpan<byte> data)
    {
        uint address = _harness.Alloc((uint)Math.Max(data.Length, 0x20));
        data.CopyTo(GuestMemory.Span(address, data.Length));
        return address;
    }

    /// <summary>A segment of the archive, decrypted, its signature checked and decompressed.</summary>
    private byte[] Segment(byte[] archive, int index)
    {
        ReadOnlySpan<byte> record = archive.AsSpan(0x30 + index * 0x40, 0x40);
        Assert.Equal((long)index, BitConverter.ToInt64(record));
        Assert.Equal((1L, 0x10000001L), (BitConverter.ToInt64(record[0x18..]), BitConverter.ToInt64(record[0x20..])));
        int offset = (int)BitConverter.ToInt64(record[8..]);
        int size = (int)BitConverter.ToInt64(record[0x10..]);
        Assert.Equal(0, size % 16);
        int context = Call(Bridge, "ksceCoredumpCafContextCreate");
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafSegmentInit", context, 1u, 2, 0x10000001u, Copy(record.Slice(0x28, 16)), 0x10u));
        uint data = Copy(archive.AsSpan(offset, size));
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafSegmentTransform", context, data, data, (uint)size));
        uint digest = _harness.Alloc(0x20);
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafSegmentFinal", context, digest, 0x20u));
        ReadOnlySpan<byte> signature = archive.AsSpan(0x30 + 2 * 0x40 + index * 0x30, 0x30);
        Assert.Equal((long)index, BitConverter.ToInt64(signature));
        Assert.Equal(GuestMemory.ReadSpan(digest, 0x20).ToArray(), signature.Slice(8, 0x20).ToArray());
        Call(Bridge, "ksceCoredumpCafContextDestroy", context);

        using var gzip = new GZipStream(new MemoryStream(GuestMemory.ReadSpan(data, size).ToArray()), CompressionMode.Decompress);
        using var plain = new MemoryStream();
        byte[] part = new byte[16];
        try
        {
            for (int read = gzip.Read(part); read > 0; read = gzip.Read(part))
            {
                plain.Write(part, 0, read);
            }
        }
        catch (InvalidDataException)
        {
            // the archive has no bytes after the last whole block: the end of the compressed data is missing
        }

        return plain.ToArray();
    }

    [Fact]
    public void TheProcessesPicture()
    {
        byte[] rows = ShowPicture();
        (string name, uint _, byte[] descriptor) = Assert.Single(Notes(0xF), n => n.Type == 0x102D);
        Assert.Equal(("SYSTEM_INFO2", 0x10u), (name, BitConverter.ToUInt32(descriptor)));
        Assert.Equal(0x130 + rows.Length + 0x200, descriptor.Length - 4);

        byte[] archive = descriptor[4..];
        Assert.Equal("\0\0FACECS"u8.ToArray(), archive[..8]);
        Assert.Equal([2L, 0L, 2L, 0x130L], Enumerable.Range(1, 4).Select(i => BitConverter.ToInt64(archive, i * 8)));
        int context = Call(Bridge, "ksceCoredumpCafContextCreate");
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafHeaderInit", context, 1u));
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafHeaderTransform", context, Copy(archive.AsSpan(0, 0x110)), 0x110u));
        uint digest = _harness.Alloc(0x20);
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafHeaderFinal", context, digest, 0x20u));
        Assert.Equal(GuestMemory.ReadSpan(digest, 0x20).ToArray(), archive[0x110..0x130]);

        byte[] process = Segment(archive, 0);
        Assert.Equal([0u, 0u, (uint)Width, (uint)Height, 0u], Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(process, i * 4)));
        int compared = rows.Length / 2 + 0x1000; // past the noise
        Assert.Equal(rows[..compared], process[0x14..(0x14 + compared)]);
        long end = BitConverter.ToInt64(archive, 0x30 + 0x40 + 8) + BitConverter.ToInt64(archive, 0x30 + 0x40 + 0x10);
        Assert.Equal(end - 0x130, BitConverter.ToInt64(archive, 0x28));
        Assert.All(archive[(int)end..], b => Assert.Equal(0, b));
    }

    /// <summary>Without pictures the archive has two empty ones; another mask has no note.</summary>
    [Theory]
    [InlineData(0xFu, true)]
    [InlineData(1u, false)]
    [InlineData(0x1EF0u, false)]
    public void OnlyADumpWithTheMaskHasTheNote(uint mask, bool expected)
    {
        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes(mask);
        int index = notes.FindIndex(n => n.Type == 0x102D);
        Assert.Equal(expected, index >= 0);
        if (expected)
        {
            Assert.Equal(4 + 0x130 + 0x200, notes[index].Descriptor.Length);
            Assert.Equal((0x102Cu, 0x2001u), (notes[index - 1].Type, notes[index + 1].Type));
        }
    }
}
