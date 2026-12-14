using System.IO.Compression;
using System.Text;

namespace VitaSharp.Core.SaveState;

/// <summary>What a save state file says about itself (read without decompressing the body: slot lists, thumbnails).</summary>
public sealed class SaveStateHeader
{
    public int FormatVersion;
    /// <summary>Informational version of the emulator that wrote it (shown to the user).</summary>
    public string EmulatorVersion = "";
    /// <summary>Hash of every snapshot layout (<see cref="SnapshotSchema.Hash"/>): a state loads only into a build whose
    /// state layout is the same, whatever its version string.</summary>
    public string Schema = "";
    public string TitleId = "", Title = "", AppVersion = "";
    public DateTime CreatedUtc;
    public double GuestSeconds;
    /// <summary>PNG picture of the screen when the state was saved (may be empty).</summary>
    public byte[] Thumbnail = [];
}

/// <summary>
/// The save state container:
/// <code>
/// "VSSTATE\0" | u32 format version | u32 header length | header | Brotli( { string section name, i32 length, bytes } ... )
/// </code>
/// The header is uncompressed so front-ends list slots cheaply. Every section belongs to one part of the state
/// (memory, kernel objects, one HLE module...); a section a reader does not know is an error (the schema hash makes
/// that impossible for states it accepted).
/// </summary>
public static class SaveStateFile
{
    /// <summary>2: [GenerateSnapshot] data in per-field blocks and a layout table (13/11/2026); 1: positional.</summary>
    public const int FormatVersion = 2;
    private static ReadOnlySpan<byte> Magic => "VSSTATE\0"u8;

    /// <summary>Emulator version string stored in new states (front-ends set it from their assembly).</summary>
    public static string EmulatorVersion { get; set; } = typeof(SaveStateFile).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "unknown";

    /// <summary>Writes the magic, the version and the header; the sections follow through <see cref="SaveStateWriter"/>.</summary>
    public static void WriteHeader(Stream output, SaveStateHeader header)
    {
        var h = new SnapshotWriter();
        h.Write(header.EmulatorVersion);
        h.Write(header.Schema);
        h.Write(header.TitleId);
        h.Write(header.Title);
        h.Write(header.AppVersion);
        h.Write(header.CreatedUtc.Ticks);
        h.Write(header.GuestSeconds);
        h.Write(header.Thumbnail);
        output.Write(Magic);
        Span<byte> word = stackalloc byte[4];
        BitConverter.TryWriteBytes(word, FormatVersion);
        output.Write(word);
        BitConverter.TryWriteBytes(word, h.Length);
        output.Write(word);
        output.Write(h.Data);
    }

    /// <summary>Reads only the header. Throws <see cref="SnapshotException"/> for a file that is no save state, or one
    /// of another format version (with the version that wrote it).</summary>
    public static SaveStateHeader ReadHeader(Stream input)
    {
        Span<byte> head = stackalloc byte[16];
        if (input.ReadAtLeast(head, 16, throwOnEndOfStream: false) < 16 || !head[..8].SequenceEqual(Magic))
        {
            throw new SnapshotException("this file is not a VitaSharp save state");
        }

        int version = BitConverter.ToInt32(head[8..]);
        int len = BitConverter.ToInt32(head[12..]);
        if (len < 0 || len > 64 << 20)
        {
            throw new SnapshotException("the save state header is corrupt");
        }

        byte[] buf = new byte[len];
        input.ReadExactly(buf);
        var r = new SnapshotReader(buf);
        var h = new SaveStateHeader { FormatVersion = version };
        h.EmulatorVersion = r.ReadStringNotNull();
        h.Schema = r.ReadStringNotNull();
        h.TitleId = r.ReadStringNotNull();
        h.Title = r.ReadStringNotNull();
        h.AppVersion = r.ReadStringNotNull();
        h.CreatedUtc = new DateTime(r.ReadInt64(), DateTimeKind.Utc);
        h.GuestSeconds = r.ReadDouble();
        h.Thumbnail = r.ReadBytes() ?? [];
        return h;
    }

    public static SaveStateHeader ReadHeader(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return ReadHeader(stream);
    }

    /// <summary>Why a state with this header cannot be loaded into the running build and title, or null. Shown to the
    /// user as is (title bar, launcher tooltip, Android notice), so in the interface language.</summary>
    public static string? Incompatibility(SaveStateHeader saveStateHeader, string titleId)
    {
        if (IsLegacy(saveStateHeader))
        {
            // format 1 of a build whose layouts this build knows: mapped like format 2 (SnapshotLayouts.Legacy)
        }
        else if (saveStateHeader.FormatVersion != FormatVersion)
        {
            return Localization.Loc.Format("StateOtherFormat", ShortVersion(saveStateHeader.EmulatorVersion), saveStateHeader.FormatVersion, FormatVersion);
        }
        else if (saveStateHeader.Schema != SnapshotSchema.Hash)
        {
            return Localization.Loc.Format("StateOtherVersion", ShortVersion(saveStateHeader.EmulatorVersion));
        }

        if (!string.Equals(saveStateHeader.TitleId, titleId, StringComparison.OrdinalIgnoreCase))
        {
            return Localization.Loc.Format("StateOtherGame", saveStateHeader.TitleId, saveStateHeader.Title, titleId);
        }

        return null;
    }

    /// <summary>A format 1 state (positional [GenerateSnapshot] data) of the hand-written layouts this build has, saved by
    /// a build whose layouts this build knows (<see cref="SnapshotLayouts.Legacy"/>).</summary>
    public static bool IsLegacy(SaveStateHeader header)
    {
        return header.FormatVersion == 1 && header.Schema.StartsWith($"{SnapshotSchema.ManualVersion}-", StringComparison.Ordinal)
            && SnapshotLayouts.Legacy(header.Schema) != null;
    }

    /// <summary>"1.0.0+60d6517ede5e..." as "1.0.0+60d6517": the build's commit, short enough for a title bar.</summary>
    public static string ShortVersion(string? v)
    {
        if (string.IsNullOrEmpty(v))
        {
            return Localization.Loc.Get("UnknownVersion");
        }

        int plus = v.IndexOf('+');
        return plus >= 0 && v.Length > plus + 8 ? v[..(plus + 8)] : v;
    }
}

/// <summary>Writes the compressed sections of a save state after its header.</summary>
public sealed class SaveStateWriter : IDisposable
{
    private readonly BrotliStream _z;

    public SaveStateWriter(Stream output, SaveStateHeader header)
    {
        SaveStateFile.WriteHeader(output, header);
        _z = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true);
    }

    /// <summary>Starts a section of <paramref name="length"/> bytes; the caller writes exactly that many to the result.</summary>
    public Stream Begin(string name, long length)
    {
        byte[] nb = Encoding.UTF8.GetBytes(name);
        Span<byte> b = stackalloc byte[12];
        BitConverter.TryWriteBytes(b, nb.Length);
        _z.Write(b[..4]);
        _z.Write(nb);
        BitConverter.TryWriteBytes(b, length);
        _z.Write(b[..8]);
        return _z;
    }

    public void Section(string name, ReadOnlySpan<byte> data) => Begin(name, data.Length).Write(data);
    public void Section(string name, SnapshotWriter w) => Section(name, w.Data);

    public void Dispose() => _z.Dispose();
}

/// <summary>Reads the sections of a save state in file order (<see cref="Next"/>, then the section's bytes).</summary>
public sealed class SaveStateReader : IDisposable
{
    private readonly BrotliStream _z;
    private readonly CutWatch _compressed;
    private long _left;

    public SaveStateHeader Header { get; }

    public SaveStateReader(Stream input)
    {
        Header = SaveStateFile.ReadHeader(input);
        if (Header.FormatVersion != SaveStateFile.FormatVersion && !SaveStateFile.IsLegacy(Header))
        {
            throw new SaveStateIncompatibleException(SaveStateFile.Incompatibility(Header, Header.TitleId)!);
        }

        _compressed = new CutWatch(input);
        _z = new BrotliStream(_compressed, CompressionMode.Decompress, leaveOpen: true);
    }

    /// <summary>Moves to the next section (skipping what is left of the current one); false at the end.</summary>
    public bool Next(out string name, out long length)
    {
        if (_left > 0)
        {
            Skip(_left);
        }

        Span<byte> b = stackalloc byte[8];
        int got = _z.ReadAtLeast(b[..4], 4, throwOnEndOfStream: false);
        name = "";
        length = 0;
        if (got == 0 && !_compressed.Cut)
        {
            return false;
        }

        if (got < 4)
        {
            throw new SnapshotException("the save state is truncated");
        }

        int nl = BitConverter.ToInt32(b);
        if (nl is < 0 or > 4096)
        {
            throw new SnapshotException("the save state is corrupt");
        }

        byte[] nb = new byte[nl];
        Fill(nb);
        Fill(b);
        length = BitConverter.ToInt64(b);
        if (length < 0)
        {
            throw new SnapshotException("the save state is corrupt");
        }

        name = Encoding.UTF8.GetString(nb);
        _left = length;
        return true;
    }

    private void Fill(Span<byte> dst)
    {
        try
        {
            _z.ReadExactly(dst);
        }
        catch (EndOfStreamException)
        {
            throw new SnapshotException("the save state is truncated");
        }
        catch (InvalidDataException)
        {
            throw new SnapshotException("the save state is corrupt");
        }
    }

    /// <summary>Reads the next <paramref name="dst"/>.Length bytes of the current section.</summary>
    public void Read(Span<byte> dst)
    {
        if (dst.Length > _left)
        {
            throw new SnapshotException("the save state is corrupt (section overrun)");
        }

        Fill(dst);
        _left -= dst.Length;
    }

    /// <summary>The rest of the current section.</summary>
    public byte[] ReadAll()
    {
        if (_left > int.MaxValue)
        {
            throw new SnapshotException("the save state is corrupt (section too large)");
        }

        byte[] data = new byte[_left];
        Read(data);
        return data;
    }

    private void Skip(long n)
    {
        byte[] tmp = new byte[(int)Math.Min(n, 1 << 16)];
        while (n > 0)
        {
            int c = (int)Math.Min(n, tmp.Length);
            Read(tmp.AsSpan(0, c));
            n -= c;
        }
    }

    public void Dispose() => _z.Dispose();

    /// <summary>
    /// The compressed bytes of a state, and whether the decompressor asked for more than there are. BrotliStream ends
    /// quietly either way: after the stream's own last block it never reads again, in a file cut short it reads at the end.
    /// Without this a state cut between two sections loaded without the rest.
    /// </summary>
    private sealed class CutWatch(Stream input) : Stream
    {
        /// <summary>The file ended before the compressed data did.</summary>
        public bool Cut { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(Span<byte> buffer)
        {
            int read = input.Read(buffer);
            Cut |= read == 0 && buffer.Length > 0;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
