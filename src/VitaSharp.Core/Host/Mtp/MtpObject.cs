using System.Buffers.Binary;
using System.Text;

namespace VitaSharp.Core.Host.Mtp;

/// <summary>MTP's description of a file (the ObjectInfo dataset), with the members the Content Manager's copies use.</summary>
internal sealed record MtpObject(ushort Format, uint Size, string Name, uint Parent = 0, uint Width = 0, uint Height = 0)
{
    public const ushort Undefined = 0x3000, Folder = 0x3001, Jpeg = 0x3801, Mp3 = 0x3009, Mp4 = 0xB982;

    /// <summary>Where the name is in the dataset: its length in characters, its end included, then UTF-16.</summary>
    public const int NameOffset = 0x34;

    private const int FormatOffset = 4, SizeOffset = 8, WidthOffset = 0x1A, HeightOffset = 0x1E, ParentOffset = 0x26;

    /// <summary>The format a dataset tells.</summary>
    public static ushort FormatOf(ReadOnlySpan<byte> dataset) => BinaryPrimitives.ReadUInt16LittleEndian(dataset[FormatOffset..]);

    public byte[] ToDataset()
    {
        // the name is its length in characters (its end included) and UTF-16; the two dates after it are empty
        byte[] name = Encoding.Unicode.GetBytes(Name + '\0');
        byte[] dataset = new byte[NameOffset + 1 + name.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(dataset, MtpInitiator.DefaultStorage);
        BinaryPrimitives.WriteUInt16LittleEndian(dataset.AsSpan(FormatOffset), Format);
        BinaryPrimitives.WriteUInt32LittleEndian(dataset.AsSpan(SizeOffset), Size);
        BinaryPrimitives.WriteUInt32LittleEndian(dataset.AsSpan(WidthOffset), Width);
        BinaryPrimitives.WriteUInt32LittleEndian(dataset.AsSpan(HeightOffset), Height);
        BinaryPrimitives.WriteUInt32LittleEndian(dataset.AsSpan(ParentOffset), Parent);
        dataset[NameOffset] = (byte)(Name.Length + 1);
        name.CopyTo(dataset, NameOffset + 1);
        return dataset;
    }

    public static MtpObject FromDataset(ReadOnlySpan<byte> dataset)
    {
        int characters = Math.Max(0, dataset[NameOffset] - 1);
        return new MtpObject(
            FormatOf(dataset),
            BinaryPrimitives.ReadUInt32LittleEndian(dataset[SizeOffset..]),
            Encoding.Unicode.GetString(dataset.Slice(NameOffset + 1, characters * 2)),
            BinaryPrimitives.ReadUInt32LittleEndian(dataset[ParentOffset..]),
            BinaryPrimitives.ReadUInt32LittleEndian(dataset[WidthOffset..]),
            BinaryPrimitives.ReadUInt32LittleEndian(dataset[HeightOffset..]));
    }
}
