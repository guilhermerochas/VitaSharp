using System.Globalization;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// GXM transfers (sceGxmTransferCopy, sceGxmTransferFill, sceGxmTransferDownscale) that write the memory of a scene's
/// colour, depth or stencil surface, and what the next scene on that surface does with it. On the Vita a scene's depth
/// and stencil live in the tile buffer: a scene without SCE_GXM_DEPTH_STENCIL_FORCE_LOAD starts from the surface's
/// background and never reads the memory a transfer wrote, one with it reads exactly that memory. Fed in submission
/// order by the GXM module (the GPU's order); a fixed table of surfaces seen in scenes, of transfer rows (one per
/// source, destination, size and format) and of transfers still waiting for a scene, so the hot path does not
/// allocate. Every F8 capture writes the rows to context.txt (<see cref="ContextPrefix"/>, at the start and the stop:
/// also when it has no GPU dump) and report.txt's "Transfers into surfaces" shows the recording's share
/// (<see cref="ReportSection"/>).
/// </summary>
public static class SurfaceTransfers
{
    /// <summary>The prefix of a transfer row's line in a recording's context.txt.</summary>
    public const string ContextPrefix = "surface-transfer: ";

    /// <summary>The transfer function.</summary>
    public enum Operation : byte
    {
        Copy,
        Fill,
        Downscale,
    }

    /// <summary>Which part of a scene the destination memory is.</summary>
    public enum SurfaceKind : byte
    {
        Color,
        Depth,
        Stencil,
    }

    private const int MaxSurfaces = 32;
    private const int MaxRows = 64;
    private const int MaxPending = 32;
    /// <summary>SCE_GXM_DEPTH_STENCIL_FORMAT_D16: two bytes per sample; the other depth formats take four.</summary>
    private const uint DepthFormatD16 = 0x02444000;

    private struct Surface
    {
        public uint Start;
        public uint End;
        public SurfaceKind Kind;
        public uint Width;
        public uint Height;
        public long LastScene;
    }

    private struct Row
    {
        public Operation Operation;
        public uint Source;
        public uint Destination;
        public uint Width;
        public uint Height;
        public uint Format;
        public uint SourceType;
        public uint DestinationType;
        public SurfaceKind Kind;
        public uint SurfaceWidth;
        public uint SurfaceHeight;
        public long Count;
        public long Frames;
        public long LastFrame;
        public long Loaded;
        public long Discarded;
        public long Drawn;
        public long Superseded;
    }

    private struct Pending
    {
        public int Row;
        public uint Start;
        public uint End;
    }

    private static readonly Lock s_lock = new();
    private static readonly Surface[] s_surfaces = new Surface[MaxSurfaces];
    private static readonly Row[] s_rows = new Row[MaxRows];
    private static readonly Pending[] s_pending = new Pending[MaxPending];
    private static int s_surfaceCount;
    private static int s_rowCount;
    private static int s_pendingCount;
    private static long s_scenes;
    private static long s_rowOverflow;

    /// <summary>Forgets everything (tests).</summary>
    internal static void Clear()
    {
        lock (s_lock)
        {
            s_surfaceCount = 0;
            s_rowCount = 0;
            s_pendingCount = 0;
            s_scenes = 0;
            s_rowOverflow = 0;
        }
    }

    /// <summary>
    /// A scene begins (sceGxmBeginScene/Ex, in submission order): the transfers waiting on its surfaces get their
    /// verdict (its depth/stencil force-loads them or starts from the background; its colour is drawn over), and its
    /// surfaces become known for the transfers that follow. <paramref name="colorBytesPerPixel"/> is the colour
    /// format's pixel size.
    /// </summary>
    public static void NoteScene(BeginSceneCommand scene, uint colorBytesPerPixel)
    {
        lock (s_lock)
        {
            s_scenes++;
            uint rows = scene.Multisample != 0 ? scene.Height * 2 : scene.Height;
            if (scene.Color is { Data: not 0 } color)
            {
                uint size = color.StrideInPixels * color.Height * Math.Max(colorBytesPerPixel, 1);
                ResolvePending(color.Data, size, SceneVerdict.Drawn);
                Remember(color.Data, size, SurfaceKind.Color, scene.Width, scene.Height);
            }

            if (scene.Depth is { } depth)
            {
                uint depthSize = depth.StrideInSamples * rows * (depth.Format == DepthFormatD16 ? 2u : 4u);
                uint stencilSize = depth.StrideInSamples * rows;
                SceneVerdict verdict = depth.ForceLoad ? SceneVerdict.Loaded : SceneVerdict.Discarded;
                if (depth.LoadDepthData != 0)
                {
                    ResolvePending(depth.LoadDepthData, depthSize, verdict);
                }

                if (depth.LoadStencilData != 0)
                {
                    ResolvePending(depth.LoadStencilData, stencilSize, verdict);
                }

                if (depth.DepthData != 0)
                {
                    Remember(depth.DepthData, depthSize, SurfaceKind.Depth, scene.Width, scene.Height);
                }

                if (depth.StencilData != 0)
                {
                    Remember(depth.StencilData, stencilSize, SurfaceKind.Stencil, scene.Width, scene.Height);
                }

                if (depth.LoadsFromOtherSurface && depth.LoadDepthData != 0)
                {
                    Remember(depth.LoadDepthData, depthSize, SurfaceKind.Depth, scene.Width, scene.Height);
                }
            }
        }
    }

    /// <summary>
    /// A transfer (in submission order) writes <paramref name="writeSize"/> bytes from <paramref name="destination"/>:
    /// counted when that memory is a surface an earlier scene used, and kept waiting for the next scene on it.
    /// <paramref name="frame"/> is the display's frame count (frames the row happened in).
    /// </summary>
    public static void NoteTransfer(Operation operation, uint source, uint sourceType, uint destination, uint destinationType,
        uint writeSize, uint width, uint height, uint format, long frame)
    {
        lock (s_lock)
        {
            int surface = FindSurface(destination, writeSize);
            if (surface < 0)
            {
                return;
            }

            int row = FindRow(operation, source, destination, width, height, format, sourceType, destinationType);
            if (row < 0)
            {
                if (s_rowCount == MaxRows)
                {
                    s_rowOverflow++;
                    return;
                }

                row = s_rowCount++;
                ref Surface target = ref s_surfaces[surface];
                s_rows[row] = new Row
                {
                    Operation = operation,
                    Source = source,
                    Destination = destination,
                    Width = width,
                    Height = height,
                    Format = format,
                    SourceType = sourceType,
                    DestinationType = destinationType,
                    Kind = target.Kind,
                    SurfaceWidth = target.Width,
                    SurfaceHeight = target.Height,
                    LastFrame = -1,
                };
                // once per row (the table is bounded): the log says it even without a capture
                Log.Info($"[gxm] transfer into a scene surface: {Describe(in s_rows[row])}");
            }

            ref Row entry = ref s_rows[row];
            entry.Count++;
            if (entry.LastFrame != frame)
            {
                entry.LastFrame = frame;
                entry.Frames++;
            }

            AddPending(row, destination, destination + Math.Max(writeSize, 1));
        }
    }

    private enum SceneVerdict : byte
    {
        Loaded,
        Discarded,
        Drawn,
    }

    private static void ResolvePending(uint start, uint size, SceneVerdict verdict)
    {
        uint end = start + Math.Max(size, 1);
        int kept = 0;
        for (int i = 0; i < s_pendingCount; i++)
        {
            Pending pending = s_pending[i];
            if (pending.Start < end && start < pending.End)
            {
                ref Row row = ref s_rows[pending.Row];
                switch (verdict)
                {
                    case SceneVerdict.Loaded:
                        row.Loaded++;
                        break;
                    case SceneVerdict.Discarded:
                        row.Discarded++;
                        break;
                    default:
                        row.Drawn++;
                        break;
                }

                continue;
            }

            s_pending[kept++] = pending;
        }

        s_pendingCount = kept;
    }

    private static void AddPending(int row, uint start, uint end)
    {
        for (int i = 0; i < s_pendingCount; i++)
        {
            if (s_pending[i].Start == start && s_pending[i].End == end)
            {
                // the same memory written again before any scene used it: the earlier transfer is gone
                s_rows[s_pending[i].Row].Superseded++;
                s_pending[i].Row = row;
                return;
            }
        }

        if (s_pendingCount == MaxPending)
        {
            s_rows[s_pending[0].Row].Superseded++;
            Array.Copy(s_pending, 1, s_pending, 0, MaxPending - 1);
            s_pendingCount--;
        }

        s_pending[s_pendingCount++] = new Pending { Row = row, Start = start, End = end };
    }

    private static void Remember(uint start, uint size, SurfaceKind kind, uint width, uint height)
    {
        uint end = start + Math.Max(size, 1);
        int oldest = 0;
        for (int i = 0; i < s_surfaceCount; i++)
        {
            ref Surface surface = ref s_surfaces[i];
            if (surface.Start == start && surface.Kind == kind)
            {
                surface.End = end;
                surface.Width = width;
                surface.Height = height;
                surface.LastScene = s_scenes;
                return;
            }

            if (surface.LastScene < s_surfaces[oldest].LastScene)
            {
                oldest = i;
            }
        }

        int slot = s_surfaceCount < MaxSurfaces ? s_surfaceCount++ : oldest;
        s_surfaces[slot] = new Surface { Start = start, End = end, Kind = kind, Width = width, Height = height, LastScene = s_scenes };
    }

    private static int FindSurface(uint start, uint size)
    {
        uint end = start + Math.Max(size, 1);
        int best = -1;
        for (int i = 0; i < s_surfaceCount; i++)
        {
            ref Surface surface = ref s_surfaces[i];
            if (surface.Start < end && start < surface.End && (best < 0 || surface.LastScene > s_surfaces[best].LastScene))
            {
                best = i;
            }
        }

        return best;
    }

    private static int FindRow(Operation operation, uint source, uint destination, uint width, uint height, uint format, uint sourceType, uint destinationType)
    {
        for (int i = 0; i < s_rowCount; i++)
        {
            ref Row row = ref s_rows[i];
            if (row.Operation == operation && row.Source == source && row.Destination == destination && row.Width == width
                && row.Height == height && row.Format == format && row.SourceType == sourceType && row.DestinationType == destinationType)
            {
                return i;
            }
        }

        return -1;
    }

    private static string OperationName(Operation operation) => operation switch
    {
        Operation.Fill => "fill",
        Operation.Downscale => "downscale",
        _ => "copy",
    };

    private static string KindName(SurfaceKind kind) => kind switch
    {
        SurfaceKind.Depth => "depth",
        SurfaceKind.Stencil => "stencil",
        _ => "colour",
    };

    /// <summary>SceGxmTransferType: linear, tiled or swizzled.</summary>
    private static string TypeName(uint type) => type switch
    {
        0x00400000 => "tiled",
        0x00800000 => "swizzled",
        _ => "linear",
    };

    private static string Describe(in Row row)
    {
        string source = row.Operation == Operation.Fill ? "fill" : $"0x{row.Source:X8} {TypeName(row.SourceType)}";
        return $"{OperationName(row.Operation)} {source} -> 0x{row.Destination:X8} {TypeName(row.DestinationType)}, {row.Width}x{row.Height} format 0x{row.Format:X8}, into the {KindName(row.Kind)} of a {row.SurfaceWidth}x{row.SurfaceHeight} scene";
    }

    /// <summary>
    /// context.txt lines, tab separated: "surface-transfer: op\tsource\tsource type\tdestination\tdestination type\t
    /// WxH\tformat\tsurface kind\tscene WxH\tcount\tframes\tloaded\tdiscarded\tdrawn\tsuperseded\twaiting"; then
    /// "surface-transfer: overflow\tN" when rows did not fit.
    /// </summary>
    public static List<string> ContextLines()
    {
        var lines = new List<string>();
        lock (s_lock)
        {
            for (int i = 0; i < s_rowCount; i++)
            {
                ref Row row = ref s_rows[i];
                int waiting = 0;
                for (int p = 0; p < s_pendingCount; p++)
                {
                    if (s_pending[p].Row == i)
                    {
                        waiting++;
                    }
                }

                lines.Add(string.Join('\t',
                    ContextPrefix + OperationName(row.Operation),
                    row.Operation == Operation.Fill ? "-" : $"0x{row.Source:X8}",
                    TypeName(row.SourceType),
                    $"0x{row.Destination:X8}",
                    TypeName(row.DestinationType),
                    $"{row.Width}x{row.Height}",
                    $"0x{row.Format:X8}",
                    KindName(row.Kind),
                    $"{row.SurfaceWidth}x{row.SurfaceHeight}",
                    Number(row.Count), Number(row.Frames), Number(row.Loaded), Number(row.Discarded), Number(row.Drawn),
                    Number(row.Superseded), Number(waiting)));
            }

            if (s_rowOverflow > 0)
            {
                lines.Add($"{ContextPrefix}overflow\t{Number(s_rowOverflow)}");
            }
        }

        return lines;
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private const int KeyFields = 9;
    private const int CounterFields = 7;

    /// <summary>
    /// report.txt's "Transfers into surfaces" from a recording's context.txt lines: each row's counts during the
    /// recording (the stop's minus the start's; the stop's alone when the start has none), most frequent first, with
    /// what the next scene on the surface did. Empty when no transfer wrote a scene's surface.
    /// </summary>
    public static List<string> ReportSection(IEnumerable<string> start, IEnumerable<string> stop)
    {
        Dictionary<string, long[]> before = Rows(start, out _);
        Dictionary<string, long[]> after = Rows(stop, out long overflow);
        if (after.Count == 0)
        {
            after = before;
            before = new Dictionary<string, long[]>(StringComparer.Ordinal);
        }

        var rows = new List<(string Key, long[] Counts)>();
        foreach (KeyValuePair<string, long[]> pair in after)
        {
            long[] counts = (long[])pair.Value.Clone();
            if (before.TryGetValue(pair.Key, out long[]? earlier))
            {
                for (int i = 0; i < CounterFields - 1; i++)
                {
                    counts[i] = Math.Max(0, counts[i] - earlier[i]);
                }
            }

            if (counts[0] > 0)
            {
                rows.Add((pair.Key, counts));
            }
        }

        var lines = new List<string>();
        if (rows.Count == 0)
        {
            return lines;
        }

        rows.Sort((a, b) => b.Counts[0].CompareTo(a.Counts[0]));
        lines.Add("Transfers into surfaces (sceGxmTransferCopy/Fill/Downscale writing a scene's colour, depth or stencil memory during the recording; "
            + "on the Vita a depth/stencil scene reads that memory only with FORCE_LOAD, else it starts from the background; context.txt \"surface-transfer:\"):");
        foreach ((string key, long[] counts) in rows)
        {
            string[] f = key.Split('\t');
            string source = f[0] == "fill" ? "fill" : $"{f[1]} ({f[2]})";
            var verdicts = new List<string>();
            if (counts[2] > 0)
            {
                verdicts.Add($"FORCE_LOAD (reads it) {counts[2]}");
            }

            if (counts[3] > 0)
            {
                verdicts.Add($"discards it (background, no FORCE_LOAD) {counts[3]}");
            }

            if (counts[4] > 0)
            {
                verdicts.Add($"draws over the colour {counts[4]}");
            }

            if (counts[5] > 0)
            {
                verdicts.Add($"written again before any scene {counts[5]}");
            }

            if (counts[6] > 0)
            {
                verdicts.Add($"no scene yet {counts[6]}");
            }

            lines.Add($"  {f[0]} {source} -> {f[3]} ({f[4]}), {f[5]} format {f[6]}, into the {f[7]} of a {f[8]} scene: {counts[0]} times in {counts[1]} frames; next scene on it: {(verdicts.Count > 0 ? string.Join(", ", verdicts) : "none")}");
        }

        if (overflow > 0)
        {
            lines.Add($"  ({overflow} more transfers into surfaces did not fit the table of {MaxRows} rows)");
        }

        return lines;
    }

    private static Dictionary<string, long[]> Rows(IEnumerable<string> context, out long overflow)
    {
        overflow = 0;
        var rows = new Dictionary<string, long[]>(StringComparer.Ordinal);
        foreach (string line in context)
        {
            if (!line.StartsWith(ContextPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string[] fields = line[ContextPrefix.Length..].Split('\t');
            if (fields.Length == 2 && fields[0] == "overflow")
            {
                long.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out overflow);
                continue;
            }

            if (fields.Length < KeyFields + CounterFields)
            {
                continue;
            }

            long[] counts = new long[CounterFields];
            for (int i = 0; i < CounterFields; i++)
            {
                long.TryParse(fields[KeyFields + i], NumberStyles.Integer, CultureInfo.InvariantCulture, out counts[i]);
            }

            rows[string.Join('\t', fields, 0, KeyFields)] = counts;
        }

        return rows;
    }
}
