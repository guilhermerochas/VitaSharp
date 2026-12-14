using System.Text;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>What made the renderer read a texture's memory again and hash it.</summary>
public enum TextureCheckReason
{
    /// <summary>The written pages are not tracked (VITASHARP_TEXDIRTY=0).</summary>
    NoTracking,
    /// <summary>No texture of this address, size and format yet.</summary>
    FirstTime,
    /// <summary>Asked for by the renderer: a transfer into the memory, a decoder picture, an encode that is ready, a failed
    /// upload.</summary>
    Forced,
    /// <summary>The contents came from another process's memory.</summary>
    OtherProcess,
    /// <summary>A page inside the texture was written after the last check (or the only page it has, or both its ends).</summary>
    PageWritten,
    /// <summary>Only the first or the last page of a texture of three pages or more was written, where other data may lie.</summary>
    EdgePage,
    /// <summary>Nothing was written after the last check: the sweep that check used found the pages written, and they count
    /// once more (the one sweep of grace of <see cref="DirtyPages"/>).</summary>
    Grace,
    /// <summary>Only the palette's pages were written.</summary>
    Palette,
    /// <summary>Not written: checked all the same (VITASHARP_TEXDIRTY=verify).</summary>
    Verify,
}

/// <summary>
/// VITASHARP_TEXHASH_STATS=1: the PERF texhash line (log and F8 report). The GPU worker hashes the memory of every texture
/// whose pages may have changed (FIFA 13 on a phone: 36.5 a frame, 1.9 MB, for 0.09 uploads); this says why each hash was
/// made and how many ended in an upload. It changes nothing in what is hashed. One renderer's, written by its GPU worker.
/// </summary>
public sealed class TextureCheckStats
{
    private static readonly string[] s_names =
        ["no tracking", "first time", "forced", "other process", "page written", "only an edge page", "grace sweep", "palette", "verify"];

    private const int Reasons = 9;

    /// <summary>Per reason: hashes, bytes, uploads, images taken back from the content cache, pages, pages written since.</summary>
    private const int Hashes = 0, Bytes = 1, Uploads = 2, Restored = 3, Pages = 4, Written = 5, Columns = 6;

    private readonly long[] _counts = new long[Reasons * Columns];
    private readonly long[] _reported = new long[Reasons * Columns];
    private long _reportedFrames;

    /// <summary>The switch at start.</summary>
    public static bool Enabled { get; } = Environment.GetEnvironmentVariable(EnvVars.TexhashStats)?.Trim() == "1";

    /// <summary>The reason of a check, in the order the renderer asks: the first that holds.</summary>
    public static TextureCheckReason Classify(bool known, bool forced, bool otherProcess, in DirtyPages.Writes texture, in DirtyPages.Writes palette)
    {
        if (!DirtyPages.Enabled)
        {
            return TextureCheckReason.NoTracking;
        }

        if (!known)
        {
            return TextureCheckReason.FirstTime;
        }

        if (forced)
        {
            return TextureCheckReason.Forced;
        }

        if (otherProcess)
        {
            return TextureCheckReason.OtherProcess;
        }

        if (texture.Later > 0)
        {
            bool edge = texture.Pages > 2 && texture.Later == 1 && !texture.Inside;
            return edge ? TextureCheckReason.EdgePage : TextureCheckReason.PageWritten;
        }

        if (palette.Later > 0)
        {
            return TextureCheckReason.Palette;
        }

        return texture.Grace + palette.Grace > 0 ? TextureCheckReason.Grace : TextureCheckReason.Verify;
    }

    public long HashesFor(TextureCheckReason reason) => _counts[(int)reason * Columns + Hashes];

    public long UploadsFor(TextureCheckReason reason) => _counts[(int)reason * Columns + Uploads];

    public long BytesFor(TextureCheckReason reason) => _counts[(int)reason * Columns + Bytes];

    /// <summary>A texture's memory was hashed.</summary>
    public void Hashed(TextureCheckReason reason, long bytes, in DirtyPages.Writes texture)
    {
        int row = (int)reason * Columns;
        _counts[row + Hashes]++;
        _counts[row + Bytes] += bytes;
        _counts[row + Pages] += texture.Pages;
        _counts[row + Written] += texture.Later;
    }

    /// <summary>The contents had changed: uploaded, or an image kept for them taken back.</summary>
    public void Changed(TextureCheckReason reason, bool fromCache) => _counts[(int)reason * Columns + (fromCache ? Restored : Uploads)]++;

    /// <summary>The line for the frames since the last one; <paramref name="frames"/>: the renderer's frames so far.</summary>
    public string Line(long frames)
    {
        long window = Math.Max(1, frames - _reportedFrames);
        _reportedFrames = frames;
        Span<long> since = stackalloc long[Reasons * Columns];
        Span<long> sum = stackalloc long[Columns];
        sum.Clear(); // stackalloc is not zeroed under SkipLocalsInit
        for (int i = 0; i < since.Length; i++)
        {
            long now = Volatile.Read(ref _counts[i]);
            since[i] = now - _reported[i];
            _reported[i] = now;
            sum[i % Columns] += since[i];
        }

        double perFrame = 1.0 / window;
        var text = new StringBuilder();
        text.Append($"PERF texhash (per frame, last {window} frames): {sum[Hashes] * perFrame:F2} hashes, {sum[Bytes] * perFrame / 1024:F0} KB, ");
        text.Append($"{sum[Uploads] * perFrame:F2} uploaded, {sum[Restored] * perFrame:F2} taken back from the content cache; why (hashes / KB / uploaded, pages written of pages hashed):");
        for (int reason = 0; reason < Reasons; reason++)
        {
            Span<long> row = since.Slice(reason * Columns, Columns);
            if (row[Hashes] == 0)
            {
                continue;
            }

            text.Append($" {s_names[reason]} {row[Hashes] * perFrame:F2} / {row[Bytes] * perFrame / 1024:F0} / {row[Uploads] * perFrame:F2}, {row[Written] * perFrame:F1} of {row[Pages] * perFrame:F1};");
        }

        return text.ToString();
    }
}
