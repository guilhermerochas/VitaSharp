using VitaSharp.Core.Package;

namespace VitaSharp.Core.Host;

/// <summary>
/// A raw image file as the backing of an emulated block device (the internal eMMC under SceSdif, the memory card under
/// SceMsif, the game card slot): 512-byte sectors, as many as the file holds. Reads and writes go straight to the file
/// (the image is the device's contents, kept between runs). Out-of-range accesses are refused here; the caller answers
/// them as the card would.
/// <para>
/// A game card image (.vci or .psv, <see cref="GameCardImage"/>) is a card in the slot: the device is the raw card behind
/// the file's header, as large as the header says (a trimmed image's missing sectors are zeros), with the card's keys
/// for the card authentication (<see cref="Card"/>). The file is a preservation copy and is never written: the
/// device's writes stay in memory for the session, as a card that is removed and dumped again would not have them.
/// </para>
/// </summary>
public sealed class BlockImage : IDisposable
{
    public const int SectorSize = 0x200;

    private readonly FileStream? _file;
    /// <summary>Guards the file and the written sectors (a blank device locks its shared sectors).</summary>
    private readonly object _lock;

    /// <summary>Where the device's sector 0 is in the file (0, or after a card image's header).</summary>
    private readonly long _dataOffset;

    /// <summary>The device's size in sectors.</summary>
    private readonly long _sectorCount;

    /// <summary>A card image's sectors written in this session (sector number to its 0x200 bytes); null otherwise.</summary>
    private readonly Dictionary<long, byte[]>? _written;

    private BlockImage(FileStream file, GameCardImage? card)
    {
        _lock = new object();
        _file = file;
        Card = card;
        if (card == null)
        {
            _sectorCount = file.Length / SectorSize;
            return;
        }

        _dataOffset = card.ImageOffset;
        long stored = Math.Max(0, file.Length - card.ImageOffset) / SectorSize;
        _sectorCount = card.Trimmed ? Math.Max(stored, card.DeviceSize / SectorSize) : stored;
        _written = [];
    }

    /// <summary>A device of <paramref name="sectorCount"/> sectors that no file backs: it reads as zeros and keeps its
    /// writes in <paramref name="written"/> (the raw side of a partition served from a host folder).</summary>
    private BlockImage(long sectorCount, Dictionary<long, byte[]> written)
    {
        _lock = written;
        _sectorCount = sectorCount;
        _written = written;
    }

    /// <summary>A device of <paramref name="sectorCount"/> sectors that no file backs: zeros, and the sectors written to
    /// it kept in <paramref name="written"/> (by sector number; shared, so another view sees them).</summary>
    public static BlockImage Blank(long sectorCount, Dictionary<long, byte[]> written) => new(sectorCount, written);

    /// <summary>The device's size in sectors (the file's length, whole sectors only; a card image's card).</summary>
    public long SectorCount => _sectorCount;

    /// <summary>The header of a game card image (its format and the card's keys); null for a plain raw image.</summary>
    public GameCardImage? Card { get; }

    /// <summary>Opens <paramref name="path"/>: a game card image (.vci or .psv header) for reading only, any other
    /// file for reading and writing (it must exist).</summary>
    public static BlockImage Open(string path)
    {
        if (GameCardImage.IsCardImage(path))
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                return new BlockImage(file, GameCardImage.Read(file));
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        return new BlockImage(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read), card: null);
    }

    /// <summary>The image the variable <paramref name="variable"/> names, or null (unset, or the file cannot be opened:
    /// logged).</summary>
    public static BlockImage? FromEnvironment(string variable)
    {
        string? path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Open(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Util.Log.Warn($"[sectors] {variable}: the image cannot be opened ({e.Message}); the device stays without one");
            return null;
        }
    }

    /// <summary>True when sectors [<paramref name="sector"/>, + <paramref name="count"/>) are inside the device.</summary>
    public bool Contains(ulong sector, ulong count) => count <= (ulong)SectorCount && sector <= (ulong)SectorCount - count;

    /// <summary>Reads whole sectors from <paramref name="sector"/> into <paramref name="data"/>.</summary>
    public void Read(ulong sector, Span<byte> data) => ReadAt((long)sector * SectorSize, data);

    /// <summary>Writes whole sectors from <paramref name="sector"/>.</summary>
    public void Write(ulong sector, ReadOnlySpan<byte> data) => WriteAt((long)sector * SectorSize, data);

    /// <summary>Reads bytes at <paramref name="offset"/> (a byte offset in the device) into <paramref name="data"/>;
    /// the caller keeps the range inside the device.</summary>
    public void ReadAt(long offset, Span<byte> data)
    {
        lock (_lock)
        {
            if (_written == null)
            {
                _file!.Position = offset;
                _file.ReadExactly(data);
                return;
            }

            // a card image: what the file stores, zeros past a trimmed end, then this session's writes (a blank
            // device stores nothing)
            long stored = _file == null ? 0 : Math.Clamp(_file.Length - _dataOffset - offset, 0, data.Length);
            if (stored > 0)
            {
                _file!.Position = _dataOffset + offset;
                _file.ReadExactly(data[..(int)stored]);
            }

            data[(int)stored..].Clear();
            if (_written.Count == 0)
            {
                return;
            }

            for (long sector = offset / SectorSize; sector * SectorSize < offset + data.Length; sector++)
            {
                if (!_written.TryGetValue(sector, out byte[]? written))
                {
                    continue;
                }

                long start = Math.Max(offset, sector * SectorSize);
                long end = Math.Min(offset + data.Length, (sector + 1) * SectorSize);
                written.AsSpan((int)(start - sector * SectorSize), (int)(end - start)).CopyTo(data[(int)(start - offset)..]);
            }
        }
    }

    /// <summary>Writes bytes at <paramref name="offset"/> (a byte offset in the device).</summary>
    public void WriteAt(long offset, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (_written == null)
            {
                _file!.Position = offset;
                _file.Write(data);
                _file.Flush();
                return;
            }

            for (long sector = offset / SectorSize; sector * SectorSize < offset + data.Length; sector++)
            {
                if (!_written.TryGetValue(sector, out byte[]? contents))
                {
                    contents = new byte[SectorSize];
                    long stored = _file == null ? 0 : Math.Clamp(_file.Length - _dataOffset - sector * SectorSize, 0, SectorSize);
                    if (stored > 0)
                    {
                        _file!.Position = _dataOffset + sector * SectorSize;
                        _file.ReadExactly(contents.AsSpan(0, (int)stored));
                    }

                    _written[sector] = contents;
                }

                long start = Math.Max(offset, sector * SectorSize);
                long end = Math.Min(offset + data.Length, (sector + 1) * SectorSize);
                data.Slice((int)(start - offset), (int)(end - start)).CopyTo(contents.AsSpan((int)(start - sector * SectorSize)));
            }
        }
    }

    public void Dispose() => _file?.Dispose();
}
