using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Crypto;

namespace VitaSharp.Tests;

/// <summary>
/// Builds a small retail-format Vita .pkg (header, info blocks, PARAM.SFO and the AES-128-CTR data area with the item
/// table, as pkg2zip reads it) without the PFS layer, so the install path can be tested without a real package.
/// </summary>
public static class PkgFixture
{
    private static readonly byte[] s_pkgVita2 = Convert.FromHexString("E31A70C9CE1DD72BF3C0622963F2ECCB");

    public static byte[] Sfo(params (string Key, string Value)[] values)
    {
        var keys = new MemoryStream();
        var data = new MemoryStream();
        var entries = new List<(int KeyOff, int Len, int DataOff)>();
        foreach ((string k, string v) in values)
        {
            int keyOff = (int)keys.Length;
            keys.Write(Encoding.UTF8.GetBytes(k + "\0"));
            byte[] bytes = Encoding.UTF8.GetBytes(v + "\0");
            int dataOff = (int)data.Length;
            data.Write(bytes);
            while (data.Length % 4 != 0)
            {
                data.WriteByte(0);
            }

            entries.Add((keyOff, bytes.Length, dataOff));
        }
        while (keys.Length % 4 != 0)
        {
            keys.WriteByte(0);
        }

        int keyTable = 0x14 + entries.Count * 16, dataTable = keyTable + (int)keys.Length;
        byte[] sfo = new byte[dataTable + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(sfo, 0x46535000);
        BinaryPrimitives.WriteUInt32LittleEndian(sfo.AsSpan(4), 0x101);
        BinaryPrimitives.WriteUInt32LittleEndian(sfo.AsSpan(8), (uint)keyTable);
        BinaryPrimitives.WriteUInt32LittleEndian(sfo.AsSpan(12), (uint)dataTable);
        BinaryPrimitives.WriteUInt32LittleEndian(sfo.AsSpan(16), (uint)entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            Span<byte> e = sfo.AsSpan(0x14 + i * 16);
            BinaryPrimitives.WriteUInt16LittleEndian(e, (ushort)entries[i].KeyOff);
            BinaryPrimitives.WriteUInt16LittleEndian(e[2..], 0x0204);
            BinaryPrimitives.WriteUInt32LittleEndian(e[4..], (uint)entries[i].Len);
            BinaryPrimitives.WriteUInt32LittleEndian(e[8..], (uint)entries[i].Len);
            BinaryPrimitives.WriteUInt32LittleEndian(e[12..], (uint)entries[i].DataOff);
        }
        keys.ToArray().CopyTo(sfo, keyTable);
        data.ToArray().CopyTo(sfo, dataTable);
        return sfo;
    }

    /// <summary>An application package (content type 0x15) with <paramref name="files"/> (a null content is a folder).</summary>
    public static byte[] Build(string contentId, string title, params (string Name, byte[]? Data)[] files)
    {
        string titleId = contentId.Substring(7, 9);
        byte[] sfo = Sfo(("CATEGORY", "gd"), ("CONTENT_ID", contentId), ("TITLE", title), ("TITLE_ID", titleId), ("APP_VER", "01.00"));
        var all = new List<(string Name, byte[]? Data)> { ("sce_sys", null), ("sce_sys/param.sfo", sfo) };
        all.AddRange(files);
        return Package(contentId, 0x15, sfo, all);
    }

    /// <summary>A PS Vita theme package (content type 0x1F) with <paramref name="files"/> (theme.xml, its images and
    /// sounds; a null content is a folder).</summary>
    public static byte[] BuildTheme(string contentId, params (string Name, byte[]? Data)[] files)
    {
        string titleId = contentId.Substring(7, 9);
        byte[] sfo = Sfo(("CATEGORY", "ac"), ("CONTENT_ID", contentId), ("TITLE", "Theme"), ("TITLE_ID", titleId));
        var all = new List<(string Name, byte[]? Data)> { ("sce_sys", null), ("sce_sys/param.sfo", sfo) };
        all.AddRange(files);
        return Package(contentId, 0x1F, sfo, all);
    }

    /// <summary>A PlayStation Mobile package (content type 0x18, no PARAM.SFO block, as pkg2zip reads one) with
    /// <paramref name="files"/> (item names as in the package: "content/Application/app.exe"...).</summary>
    public static byte[] BuildPsm(string contentId, params (string Name, byte[]? Data)[] files) =>
        Package(contentId, 0x18, null, [.. files]);

    private static byte[] Package(string contentId, uint contentType, byte[]? sfo, List<(string Name, byte[]? Data)> all)
    {
        sfo ??= [];

        // the data area: item table, names, then the file contents (16-aligned)
        var area = new MemoryStream();
        area.Write(new byte[all.Count * 32]);
        var nameOffs = new List<(int Off, int Len)>();
        foreach ((string name, byte[]? _) in all)
        {
            byte[] n = Encoding.UTF8.GetBytes(name);
            nameOffs.Add(((int)area.Length, n.Length));
            area.Write(n);
            while (area.Length % 16 != 0)
            {
                area.WriteByte(0);
            }
        }
        var dataOffs = new List<long>();
        foreach ((string _, byte[]? data) in all)
        {
            dataOffs.Add(area.Length);
            if (data == null)
            {
                continue;
            }

            area.Write(data);
            while (area.Length % 16 != 0)
            {
                area.WriteByte(0);
            }
        }
        byte[] plain = area.ToArray();
        for (int i = 0; i < all.Count; i++)
        {
            Span<byte> item = plain.AsSpan(i * 32);
            BinaryPrimitives.WriteUInt32BigEndian(item, (uint)nameOffs[i].Off);
            BinaryPrimitives.WriteUInt32BigEndian(item[4..], (uint)nameOffs[i].Len);
            BinaryPrimitives.WriteUInt64BigEndian(item[8..], (ulong)dataOffs[i]);
            BinaryPrimitives.WriteUInt64BigEndian(item[16..], (ulong)(all[i].Data?.Length ?? 0));
            BinaryPrimitives.WriteUInt32BigEndian(item[24..], all[i].Data == null ? 4u : 3u);
        }

        const int InfoOffset = 0x100;
        int infoCount = sfo.Length > 0 ? 3 : 2;
        int sfoOffset = InfoOffset + infoCount * 16;
        int dataOffset = (sfoOffset + sfo.Length + 15) & ~15;
        byte[] pkg = new byte[dataOffset + plain.Length];
        Span<byte> hdr = pkg.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(hdr, 0x7F504B47);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[8..], InfoOffset);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[0xC..], (uint)infoCount);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[0x14..], (uint)all.Count);
        BinaryPrimitives.WriteUInt64BigEndian(hdr[0x20..], (ulong)dataOffset);
        BinaryPrimitives.WriteUInt64BigEndian(hdr[0x28..], (ulong)plain.Length);
        Encoding.ASCII.GetBytes(contentId).CopyTo(hdr[0x30..]);
        byte[] iv = new byte[16];
        for (int i = 0; i < 16; i++)
        {
            iv[i] = (byte)(0xA0 + i);
        }

        iv.CopyTo(hdr[0x70..]);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[0xE4..], 2);

        void Info(int index, uint type, uint a, uint b)
        {
            Span<byte> block = pkg.AsSpan(InfoOffset + index * 16);
            BinaryPrimitives.WriteUInt32BigEndian(block, type);
            BinaryPrimitives.WriteUInt32BigEndian(block[4..], 8);
            BinaryPrimitives.WriteUInt32BigEndian(block[8..], a);
            BinaryPrimitives.WriteUInt32BigEndian(block[12..], b);
        }
        Info(0, 2, contentType, 0);
        Info(1, 13, 0, (uint)(all.Count * 32));
        if (sfo.Length > 0)
        {
            Info(2, 14, (uint)sfoOffset, (uint)sfo.Length);
            sfo.CopyTo(pkg, sfoOffset);
        }

        byte[] key = new byte[16];
        AesUtil.EcbEncrypt(s_pkgVita2, iv, key);
        using var ctr = new AesUtil.Ctr(key);
        ctr.Transform(plain, AesUtil.CounterAt(iv, 0));
        plain.CopyTo(pkg, dataOffset);
        return pkg;
    }
}
