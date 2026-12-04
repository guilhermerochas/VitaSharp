using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// SYSTEM_INFO2 0x102D v0x10 (os0:bootimage SceCoredump 3.74, read in the module, study only), of a dump with the mask 0xF:
// a crash archive (CAF, 0x8101136c) with what the process and the shell show. The note's size is set before the archive is
// made (0x8100f61c), from the pictures' sizes, and zeros fill it. The archive:
//   0x30 bytes (0x81006744): "\0\0FACECS", 2, 0, the segment count, where the first segment starts, the size of them all.
//   0x40 per segment (0x81006800): its index, where it starts, its size, 1, the cipher key's id 0x10000001, the 16-byte IV.
//   0x30 per segment: its index, then its HMAC (key 1).
//   0x20: the HMAC of all of the above (key 1).
//   the segments: {0, the framebuffer's memory block, width, height, pixel format} and the rows without the pitch's rest,
//     compressed (gzip) and encrypted in whole 16-byte blocks: the module drops the bytes after the last one (0x8100cc2c).
public sealed partial class VshBridge
{
    internal const uint NoteSystemInfo2 = 0x102D;

    const int PictureHeaderSize = 0x14, CafFixedSize = 0x50, CafSegmentSize = 0x70, PictureNoteReserve = 0x200, AesBlock = 16;
    const uint PictureHmacKey = 1, PictureCipherKey = 0x10000001;

    private byte[] SystemInfo2(Emulator process)
    {
        byte[][] pictures = [ProcessPicture(process, out _), ProcessPicture(ShellProcess(), out _)];
        byte[] archive = CafArchive(pictures);
        int size = CafFixedSize + pictures.Length * CafSegmentSize + pictures.Sum(p => p.Length - PictureHeaderSize) + PictureNoteReserve;
        byte[] body = new byte[Math.Max(size, archive.Length)];
        archive.CopyTo(body, 0);
        return body;
    }

    private Emulator? ShellProcess() => Emu.Vita.Processes.FirstOrDefault(p => p.IsShell);

    /// <summary>The picture a process shows, after its 0x14-byte header; without one only the header, zeros. A row that is not
    /// mapped ends it (<paramref name="complete"/> false).</summary>
    private static byte[] ProcessPicture(Emulator? process, out bool complete)
    {
        complete = false;
        if (process?.Hle.Modules.OfType<Display>().FirstOrDefault()?.Current is not { } frame)
        {
            return new byte[PictureHeaderSize];
        }

        int row = (int)frame.Width * 4;
        byte[] picture = new byte[PictureHeaderSize + row * (int)frame.Height];
        // +4 the framebuffer's memory block: VitaSharp's display keeps none
        BinaryPrimitives.WriteUInt32LittleEndian(picture.AsSpan(8), frame.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(picture.AsSpan(0xC), frame.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(picture.AsSpan(0x10), (uint)frame.Format);
        using (AddressSpace.Use(process.Space))
        {
            for (int y = 0; y < (int)frame.Height; y++)
            {
                uint source = frame.Address + (uint)y * frame.Pitch * 4;
                if (!GuestMemory.IsMapped(source) || !GuestMemory.IsMapped(source + (uint)row - 1))
                {
                    return picture;
                }

                GuestMemory.ReadSpan(source, row).CopyTo(picture.AsSpan(PictureHeaderSize + y * row));
            }
        }

        complete = true;
        return picture;
    }

    /// <summary>A crash archive with the segments compressed and encrypted; its keys are those of the ksceCoredumpCaf
    /// calls.</summary>
    private static byte[] CafArchive(byte[][] segments)
    {
        int headerSize = CafFixedSize + segments.Length * CafSegmentSize;
        using var file = new MemoryStream();
        file.Write(new byte[headerSize]);
        byte[] header = new byte[headerSize];
        "\0\0FACECS"u8.CopyTo(header);
        using var cipher = Aes.Create();
        cipher.Key = CafKey(PictureCipherKey, "caf aes")[..AesBlock];
        for (int i = 0; i < segments.Length; i++)
        {
            byte[] compressed = Compress(segments[i]);
            ReadOnlySpan<byte> data = compressed.AsSpan(0, compressed.Length / AesBlock * AesBlock);
            byte[] initial = RandomNumberGenerator.GetBytes(AesBlock);
            Span<byte> record = header.AsSpan(0x30 + i * 0x40, 0x40);
            BinaryPrimitives.WriteInt64LittleEndian(record, i);
            BinaryPrimitives.WriteInt64LittleEndian(record[8..], file.Position);
            BinaryPrimitives.WriteInt64LittleEndian(record[0x10..], data.Length);
            BinaryPrimitives.WriteInt64LittleEndian(record[0x18..], 1);
            BinaryPrimitives.WriteInt64LittleEndian(record[0x20..], PictureCipherKey);
            initial.CopyTo(record[0x28..]);
            Span<byte> signature = header.AsSpan(0x30 + segments.Length * 0x40 + i * 0x30, 0x30);
            BinaryPrimitives.WriteInt64LittleEndian(signature, i);
            HMACSHA256.HashData(CafKey(PictureHmacKey, "caf segment"), data, signature[8..]);
            file.Write(cipher.EncryptCbc(data, initial, PaddingMode.None));
        }

        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), 2);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(0x18), segments.Length);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(0x20), headerSize);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(0x28), file.Length - headerSize);
        HMACSHA256.HashData(CafKey(PictureHmacKey, "caf header"), header.AsSpan(0, headerSize - 0x20), header.AsSpan(headerSize - 0x20));
        file.Position = 0;
        file.Write(header);
        return file.ToArray();
    }

    private static byte[] Compress(byte[] data)
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest))
        {
            gzip.Write(data);
        }

        return compressed.ToArray();
    }
}
