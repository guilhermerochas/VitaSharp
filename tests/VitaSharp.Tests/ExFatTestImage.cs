using System.Buffers.Binary;

namespace VitaSharp.Tests;

/// <summary>
/// Builds a small exFAT volume holding the given files (paths '/'-separated; their folders are made), as
/// <see cref="Core.Firmware.FsImage"/> reads it: 512-byte sectors and clusters, the FAT right after the boot sector,
/// every file and folder in contiguous clusters (the NoFatChain flag) and the root folder chained through the FAT.
/// For tests that need a synthetic exFAT partition (a game card's gro0), never a real image.
/// </summary>
internal static class ExFatTestImage
{
    private const int ClusterSize = 512;
    private const uint EndOfChain = 0xFFFFFFFF;

    private sealed class Node(string name, bool isDirectory)
    {
        public string Name { get; } = name;
        public bool IsDirectory { get; } = isDirectory;
        public byte[] Data { get; set; } = [];
        public SortedDictionary<string, Node> Children { get; } = new(StringComparer.Ordinal);
        public uint FirstCluster { get; set; }
        public long Size { get; set; }
    }

    public static byte[] Build(IReadOnlyDictionary<string, byte[]> files)
    {
        var root = new Node("", true);
        foreach ((string path, byte[] data) in files)
        {
            string[] parts = path.Split('/');
            Node folder = root;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (!folder.Children.TryGetValue(parts[i], out Node? next))
                {
                    next = new Node(parts[i], true);
                    folder.Children.Add(parts[i], next);
                }

                folder = next;
            }

            folder.Children[parts[^1]] = new Node(parts[^1], false) { Data = data };
        }

        uint nextCluster = 2;
        Allocate(root, ref nextCluster);
        uint clusterCount = nextCluster - 2;
        int fatSectors = (int)(((clusterCount + 2) * 4 + ClusterSize - 1) / ClusterSize);
        int heapSector = 1 + fatSectors;
        byte[] image = new byte[(heapSector + clusterCount) * ClusterSize];
        "EXFAT   "u8.CopyTo(image.AsSpan(3));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x50), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x54), (uint)fatSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x58), (uint)heapSector);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x5C), clusterCount);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x60), root.FirstCluster);
        image[0x6C] = 9;
        image[0x6D] = 0;
        image[510] = 0x55;
        image[511] = 0xAA;

        // the root folder's size is not recorded: its clusters are chained in the FAT
        uint rootClusters = (uint)(root.Size / ClusterSize);
        for (uint c = 0; c < rootClusters; c++)
        {
            uint cluster = root.FirstCluster + c;
            uint next = c + 1 < rootClusters ? cluster + 1 : EndOfChain;
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(ClusterSize + (int)cluster * 4), next);
        }

        Write(root, image, heapSector);
        return image;
    }

    private static void Allocate(Node node, ref uint nextCluster)
    {
        if (node.IsDirectory)
        {
            long entries = 0;
            foreach (Node child in node.Children.Values)
            {
                entries += SetSize(child.Name);
            }

            node.Size = Math.Max(ClusterSize, (entries + ClusterSize - 1) / ClusterSize * ClusterSize);
        }
        else
        {
            node.Size = node.Data.Length;
        }

        long clusters = (node.Size + ClusterSize - 1) / ClusterSize;
        node.FirstCluster = clusters == 0 ? 0 : nextCluster;
        nextCluster += (uint)clusters;
        foreach (Node child in node.Children.Values)
        {
            Allocate(child, ref nextCluster);
        }
    }

    private static int SetSize(string name) => 32 * (2 + (name.Length + 14) / 15);

    private static int ClusterOffset(uint cluster, int heapSector) => (heapSector + (int)(cluster - 2)) * ClusterSize;

    private static void Write(Node node, byte[] image, int heapSector)
    {
        if (!node.IsDirectory)
        {
            if (node.Data.Length > 0)
            {
                node.Data.CopyTo(image, ClusterOffset(node.FirstCluster, heapSector));
            }

            return;
        }

        int at = ClusterOffset(node.FirstCluster, heapSector);
        foreach (Node child in node.Children.Values)
        {
            byte[] set = EntrySet(child);
            set.CopyTo(image, at);
            at += set.Length;
            Write(child, image, heapSector);
        }
    }

    private static byte[] EntrySet(Node node)
    {
        int names = (node.Name.Length + 14) / 15;
        byte[] set = new byte[SetSize(node.Name)];
        set[0] = 0x85;
        set[1] = (byte)(1 + names);
        BinaryPrimitives.WriteUInt16LittleEndian(set.AsSpan(4), (ushort)(node.IsDirectory ? 0x10 : 0x20));
        set[32] = 0xC0;
        set[33] = 0x01 | 0x02; // allocation possible, no FAT chain (contiguous)
        set[35] = (byte)node.Name.Length;
        BinaryPrimitives.WriteUInt64LittleEndian(set.AsSpan(32 + 8), (ulong)node.Size);
        BinaryPrimitives.WriteUInt32LittleEndian(set.AsSpan(32 + 20), node.FirstCluster);
        BinaryPrimitives.WriteUInt64LittleEndian(set.AsSpan(32 + 24), (ulong)node.Size);
        for (int n = 0; n < names; n++)
        {
            int offset = 64 + n * 32;
            set[offset] = 0xC1;
            for (int c = 0; c < 15 && n * 15 + c < node.Name.Length; c++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(set.AsSpan(offset + 2 + c * 2), node.Name[n * 15 + c]);
            }
        }

        return set;
    }
}
