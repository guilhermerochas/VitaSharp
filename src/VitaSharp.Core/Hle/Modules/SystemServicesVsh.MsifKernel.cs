using System.Buffers.Binary;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

// SceMsifForDriver (os0:kd/msif.skprx 3.74, read in the module, study only): the memory card slot's interface, used by
// SceSdstor (probe, media check, access mode, sector reads and writes), SceVshBridge and SceCoredump (the card's
// information block) and SceMagicGate (the card's authentication). The sector calls take 512-byte sectors and a
// word-aligned buffer (else 0x803D0002; a NULL buffer or no sectors 0x803D0001). The module turns the card driver's
// codes into its own through a table (codes outside it are 0x803D0000). The emulated unit has its memory card
// inserted (ux0:): probe, media check and access mode succeed and the information block reports the capacity of the
// card the emulator serves (DeviceCapacity, the same source as sceAppMgrGetDevInfo). The card's contents are served at
// the file level; with an image file backing the card at the block level (VITASHARP_MEMCARD_IMAGE,
// HostServices.MemoryCardImage) the capacity is the image's and the raw sector reads, writes and erases work on it (an
// erase leaves zeros; a range past its end fails as a failed card command). Without an image those, and always the
// card's authentication protocol, fail as a failed card command does (the module's generic 0x803D0000).
public sealed partial class SystemServicesVsh
{
    /// <summary>SceMsif: a NULL pointer or a zero count (0x803D0001).</summary>
    const int MSIF_ERR_INVALID_ARGUMENT = unchecked((int)0x803D0001);

    /// <summary>SceMsif: a buffer that is not word-aligned (0x803D0002).</summary>
    const int MSIF_ERR_ALIGNMENT = unchecked((int)0x803D0002);

    /// <summary>SceMsif: a card command that failed (a driver code outside the module's table, 0x803D0000).</summary>
    const int MSIF_ERR_DEVICE = unchecked((int)0x803D0000);

    /// <summary>The information block: 15 words.</summary>
    const uint MsifMediaInfoSize = 0x3C;

    /// <summary>The card kind the block reports (2: the kind whose capacity is blocks times block size).</summary>
    const uint MsifCardKind = 2;

    /// <summary>The sector size (512) and the card's erase block (32 KiB) of the information block.</summary>
    const uint MsifSectorSize = 0x200, MsifBlockSize = 0x8000;

    [SnapshotMissing] // states of builds before it: the flag clear
    bool _msifFlag;

    /// <summary>The bytes of the inserted card: the capacity of the ux0: the emulator serves.</summary>
    ulong MsifCardBytes()
    {
        if (Emu.Host.MemoryCardImage is { } image)
        {
            return (ulong)image.SectorCount * MsifSectorSize;
        }

        string? host = Emu.Vfs.Resolve("ux0:");
        ulong total = host == null ? DeviceCapacity.MaxBytes : DeviceCapacity.Of(host).Total;
        return total & ~(ulong)(MsifSectorSize - 1);
    }

    /// <summary>ksceMsifInit(): probes the card in the slot: inserted; 0.</summary>
    [Hle(Nid = 0x4EA579EF, Library = "SceMsifForDriver")]
    int ksceMsifInit()
    {
        return 0;
    }

    /// <summary>ksceMsifGetMediaInfo(void *info): NULL 0x803D0001; the card's block: kind, capacity (twice, the
    /// whole and the user area, in bytes), sector size 512, erase block, attribute words 0; 0.</summary>
    [Hle(Nid = 0xD0307849, Library = "SceMsifForDriver")]
    int ksceMsifGetMediaInfo(uint info)
    {
        if (info == 0)
        {
            return MSIF_ERR_INVALID_ARGUMENT;
        }

        MsifMediaInfo().CopyTo(GuestMemory.Span(info, (int)MsifMediaInfoSize));
        return 0;
    }

    internal byte[] MsifMediaInfo()
    {
        ulong bytes = MsifCardBytes();
        byte[] info = new byte[MsifMediaInfoSize];
        BinaryPrimitives.WriteUInt32LittleEndian(info, MsifCardKind);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(8), bytes);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(0x10), bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x18), MsifSectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x20), MsifBlockSize);
        return info;
    }

    /// <summary>The checks of a sector transfer: a NULL buffer or no sectors 0x803D0001, an unaligned buffer
    /// 0x803D0002; then the card command: on the card's image when one backs it (a range past its end 0x803D0000),
    /// else it fails (0x803D0000).</summary>
    int MsifTransfer(uint sector, uint buffer, uint sectors, bool write)
    {
        if (sectors == 0 || buffer == 0)
        {
            return MSIF_ERR_INVALID_ARGUMENT;
        }

        if ((buffer & 3) != 0)
        {
            return MSIF_ERR_ALIGNMENT;
        }

        if (Emu.Host.MemoryCardImage is not { } image || !image.Contains(sector, sectors))
        {
            return MSIF_ERR_DEVICE;
        }

        const uint ChunkSectors = 128;
        for (uint done = 0; done < sectors; done += ChunkSectors)
        {
            uint chunk = Math.Min(ChunkSectors, sectors - done);
            int bytes = (int)(chunk * MsifSectorSize);
            uint address = buffer + done * MsifSectorSize;
            if (write)
            {
                image.Write(sector + done, GuestMemory.ReadSpan(address, bytes));
            }
            else
            {
                image.Read(sector + done, GuestMemory.Span(address, bytes));
            }
        }

        return 0;
    }

    /// <summary>ksceMsifReadSector(int sector, void *buffer, int count): from the card's image, else the command fails
    /// (0x803D0000).</summary>
    [Hle(Nid = 0x58654AA3, Library = "SceMsifForDriver")]
    int ksceMsifReadSector(uint sector, uint buffer, uint count)
    {
        int result = MsifTransfer(sector, buffer, count, write: false);
        LogSectorAccess("msif read (memory card)", sector, count, result);
        return result;
    }

    /// <summary>ksceMsifWriteSector(int sector, const void *buffer, int count): to the card's image, else the command
    /// fails (0x803D0000).</summary>
    [Hle(Nid = 0x329035EF, Library = "SceMsifForDriver")]
    int ksceMsifWriteSector(uint sector, uint buffer, uint count)
    {
        int result = MsifTransfer(sector, buffer, count, write: true);
        LogSectorAccess("msif write (memory card)", sector, count, result);
        return result;
    }

    /// <summary>ksceMsifEraseSector(int sector, int count): no sectors 0x803D0001; on the card's image the sectors
    /// read back as zeros (a range past its end 0x803D0000); without an image the command fails (0x803D0000).</summary>
    [Hle(Nid = 0x0F86BEEA, Library = "SceMsifForDriver")]
    int ksceMsifEraseSector(uint sector, uint count)
    {
        int result;
        if (count == 0)
        {
            result = MSIF_ERR_INVALID_ARGUMENT;
        }
        else if (Emu.Host.MemoryCardImage is not { } image || !image.Contains(sector, count))
        {
            result = MSIF_ERR_DEVICE;
        }
        else
        {
            byte[] zeros = new byte[128 * MsifSectorSize];
            for (uint done = 0; done < count; done += 128)
            {
                uint chunk = Math.Min(128u, count - done);
                image.Write(sector + done, zeros.AsSpan(0, (int)(chunk * MsifSectorSize)));
            }

            result = 0;
        }

        LogSectorAccess("msif erase (memory card)", sector, count, result);
        return result;
    }

    /// <summary>ksceMsifSetAccessMode(int mode): 0 or 1 (else 0x803D0001); 0.</summary>
    [Hle(Nid = 0x6EDE7DBA, Library = "SceMsifForDriver")]
    int ksceMsifSetAccessMode(uint mode)
    {
        return mode > 1 ? MSIF_ERR_INVALID_ARGUMENT : 0;
    }

    /// <summary>ksceMsifAuthenticate(void *result): the card's authentication protocol, which needs the card's own
    /// answers; the command fails (0x803D0000).</summary>
    [Hle(Nid = 0x718BDFDE, Library = "SceMsifForDriver", Default = true)]
    int ksceMsifAuthenticate(uint result)
    {
        return MSIF_ERR_DEVICE;
    }

    /// <summary>ksceMsifSetFlag(): sets the flag kept for the caller; 0.</summary>
    [Hle(Nid = 0x4B751CE6, Library = "SceMsifForDriver")]
    int ksceMsifSetFlag()
    {
        _msifFlag = true;
        return 0;
    }

    /// <summary>ksceMsifClearFlag(): clears the flag; 0.</summary>
    [Hle(Nid = 0x75848756, Library = "SceMsifForDriver")]
    int ksceMsifClearFlag()
    {
        _msifFlag = false;
        return 0;
    }

    /// <summary>ksceMsifGetFlag(): the flag (1/0).</summary>
    [Hle(Nid = 0x491E25B5, Library = "SceMsifForDriver")]
    int ksceMsifGetFlag()
    {
        return _msifFlag ? 1 : 0;
    }

    /// <summary>ksceMsifGetLastTransferTime(): the time the last transfer took (microseconds, 64-bit); none: 0.</summary>
    [Hle(Nid = 0x855E1E38, Library = "SceMsifForDriver", ReturnsValue = true)]
    ulong ksceMsifGetLastTransferTime()
    {
        return 0;
    }

    /// <summary>ksceMsifCheckMedia(): after the module's 25 ms wait the slot reports the card inserted; 0.</summary>
    [Hle(Nid = 0xF997286B, Library = "SceMsifForDriver")]
    int ksceMsifCheckMedia()
    {
        return 0;
    }
}
