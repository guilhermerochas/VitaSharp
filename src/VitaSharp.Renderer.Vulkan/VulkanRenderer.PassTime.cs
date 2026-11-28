using Silk.NET.Vulkan;
using System.Globalization;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// GPU time per rendering (render pass), summed per surface: the "PERF gpu passes" line and the F8 report's "GPU time
/// by surface" section. The PERF gpu line gives the GPU time of whole command buffers; to attack the biggest cost
/// first (docs/agents/regras.md) the frame has to be split by what the GPU ran. A timestamp is written before each
/// scene rendering begins and after it ends (bottom of the pipe at both ends, like the developer GPU bench: a tiler
/// overlaps the next pass's vertex work with this one's fragments, so a top-of-pipe start would count it twice), into a
/// query pool of the frame's own, and read when the frame's fence has signalled (no wait). The time between renderings
/// (copies, uploads, barriers, the present blit) is the "outside renderings" part, so the line adds up to the frame's
/// GPU time. VITASHARP_GPU_PASS_TIME (default: on in developer builds); off, nothing is created or written.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>What kind of rendering a timed pass is.</summary>
    internal enum PassKind : byte
    {
        /// <summary>The draws of a scene (or the part of one between two breaks).</summary>
        Scene,
        /// <summary>A pass of programmable-blending draws reading their own pixels (VulkanRenderer.SingleFetch.cs).</summary>
        FetchPass,
        /// <summary>An empty multisampled pass that only resolves the samples into the surface.</summary>
        Resolve,
    }

    /// <summary>One surface's renderings over the report's window.</summary>
    internal readonly record struct PassTimeEntry(uint Surface, uint Width, uint Height, int Samples, PassKind Kind, double Ns,
        long Renderings, long MidScene, long ColorLoads, long DepthLoads, long DepthStores);

#if VITASHARP_DEVELOPER
    private const bool IsDeveloperBuild = true;
#else
    private const bool IsDeveloperBuild = false;
#endif

    private static readonly bool s_passTime = PassTimeSwitch(Environment.GetEnvironmentVariable(EnvVars.GpuPassTime), IsDeveloperBuild);

    /// <summary>VITASHARP_GPU_PASS_TIME: "1" on, "0" off, anything else the build's default.</summary>
    internal static bool PassTimeSwitch(string? value, bool developerBuild) => value?.Trim() switch
    {
        "1" => true,
        "0" => false,
        _ => developerBuild,
    };

    /// <summary>Renderings timed per command buffer; more are counted as not timed.</summary>
    private const int MaxTimedPasses = 512;

    private struct PassRecord
    {
        public uint Surface, Width, Height;
        public int Samples;
        public PassKind Kind;
        public bool MidScene, ColorLoad, DepthLoad, DepthStore;
    }

    /// <summary>A frame's timestamp queries of its renderings (two per rendering).</summary>
    private sealed class PassTimeFrame
    {
        public QueryPool Pool;
        public int Count;
        public readonly PassRecord[] Passes = new PassRecord[MaxTimedPasses];
    }

    private sealed class PassAggregate
    {
        public double Ns;
        public long Renderings, MidScene, ColorLoads, DepthLoads, DepthStores;
    }

    private bool _passTimeOn;
    /// <summary>The frame and index of the timed rendering that has begun and not ended (-1 = none).</summary>
    private Frame? _passOpenFrame;
    private int _passOpen = -1;
    /// <summary>The load/store ops of the rendering about to begin, from <see cref="CountOps"/>.</summary>
    private bool _passColorLoad, _passDepthLoad, _passDepthStore;
    private readonly Dictionary<(uint Surface, uint Width, uint Height, int Samples, PassKind Kind), PassAggregate> _passAggregates = new();
    private double _passWindowGpuNs;
    private long _passWindowStartPresent, _passUntimed;
    /// <summary>Timestamps written for renderings since the renderer started (tests: none while the switch is off).</summary>
    internal long PassQueriesWritten { get; private set; }
    private ulong[]? _passResults;
    private ulong _timestampMask = ulong.MaxValue;

    /// <param name="firstPresent">presents counted before this renderer's first one (a dump replay's recorded
    /// numbers): the first window starts there</param>
    private void InitPassTime(bool? option, long firstPresent)
    {
        _passTimeOn = option ?? s_passTime;
        _passWindowStartPresent = Math.Max(0, firstPresent);
    }

    /// <summary>The ops of the rendering that begins next (called by <see cref="CountOps"/>).</summary>
    private void NotePassOps(bool color, AttachmentLoadOp colorLoad, bool depth, AttachmentLoadOp depthLoad, AttachmentStoreOp depthStore)
    {
        _passColorLoad = color && colorLoad == AttachmentLoadOp.Load;
        _passDepthLoad = depth && depthLoad == AttachmentLoadOp.Load;
        _passDepthStore = depth && depthStore == AttachmentStoreOp.Store;
    }

    /// <summary>Start of a frame's command buffer: its rendering queries are reset.</summary>
    private void BeginPassTime(Frame f)
    {
        if (!_passTimeOn || !TimestampsOk())
        {
            return;
        }

        f.PassTimes ??= new PassTimeFrame();
        if (f.PassTimes.Pool.Handle == 0)
        {
            var ci = new QueryPoolCreateInfo { SType = StructureType.QueryPoolCreateInfo, QueryType = QueryType.Timestamp, QueryCount = MaxTimedPasses * 2 };
            if (_vk.CreateQueryPool(_dev, in ci, null, out f.PassTimes.Pool) != Result.Success)
            {
                f.PassTimes.Pool = default;
                _passTimeOn = false;
                return;
            }
        }

        f.PassTimes.Count = 0;
        _vk.CmdResetQueryPool(f.Cmd, f.PassTimes.Pool, 0, MaxTimedPasses * 2);
    }

    /// <summary>Just before a rendering begins in the primary <paramref name="cmd"/> (after its <see cref="CountOps"/>).</summary>
    private void PassTimeBegin(CommandBuffer cmd, uint surface, uint width, uint height, int samples, PassKind kind)
    {
        Frame f = F;
        if (!_passTimeOn || f.PassTimes is not { Pool.Handle: not 0 } passes || f.TimeQuery < 0)
        {
            return;
        }

        // a rendering whose end was not seen is closed here: every query of the frame must be written, or none of
        // its results can be read
        PassTimeEnd(cmd, false);
        if (passes.Count >= MaxTimedPasses)
        {
            _passUntimed++;
            return;
        }

        int index = passes.Count++;
        passes.Passes[index] = new PassRecord
        {
            Surface = surface,
            Width = width,
            Height = height,
            Samples = samples,
            Kind = kind,
            ColorLoad = _passColorLoad,
            DepthLoad = _passDepthLoad,
            DepthStore = _passDepthStore,
        };
        _vk.CmdWriteTimestamp(cmd, PipelineStageFlags.BottomOfPipeBit, passes.Pool, (uint)index * 2);
        PassQueriesWritten++;
        _passOpenFrame = f;
        _passOpen = index;
    }

    /// <summary>Just after the rendering ended in <paramref name="cmd"/>; <paramref name="midScene"/>: it ended before
    /// its scene did (a break).</summary>
    private void PassTimeEnd(CommandBuffer cmd, bool midScene)
    {
        if (_passOpen < 0)
        {
            return;
        }

        int index = _passOpen;
        Frame? f = _passOpenFrame;
        _passOpen = -1;
        _passOpenFrame = null;
        if (f != F || f.PassTimes is not { } passes)
        {
            return;
        }

        passes.Passes[index].MidScene = midScene;
        _vk.CmdWriteTimestamp(cmd, PipelineStageFlags.BottomOfPipeBit, passes.Pool, (uint)index * 2 + 1);
        PassQueriesWritten++;
    }

    /// <summary>End of a frame's command buffer: a rendering still open is closed (see <see cref="PassTimeBegin"/>).</summary>
    private void EndPassTime(Frame f)
    {
        if (_passOpen >= 0 && _passOpenFrame == f)
        {
            PassTimeEnd(f.Cmd, false);
        }

        _passOpen = -1;
        _passOpenFrame = null;
    }

    /// <summary>The frame's fence signalled: its renderings' times are added to the window (no wait: they are ready).</summary>
    private void CompletePassTime(Frame f, double frameGpuNs)
    {
        if (!_passTimeOn)
        {
            return;
        }

        _passWindowGpuNs += frameGpuNs;
        if (f.PassTimes is not { Count: > 0 } passes)
        {
            return;
        }

        int count = passes.Count;
        passes.Count = 0;
        _passResults ??= new ulong[MaxTimedPasses * 2];
        fixed (ulong* results = _passResults)
        {
            if (_vk.GetQueryPoolResults(_dev, passes.Pool, 0, (uint)count * 2, (nuint)(count * 2 * sizeof(ulong)), results, sizeof(ulong), QueryResultFlags.Result64Bit) != Result.Success)
            {
                _passUntimed += count;
                return;
            }
        }

        for (int i = 0; i < count; i++)
        {
            ref PassRecord record = ref passes.Passes[i];
            ulong start = _passResults[i * 2] & _timestampMask, end = _passResults[i * 2 + 1] & _timestampMask;
            double ns = ((end - start) & _timestampMask) * _timePeriodNs;
            (uint Surface, uint Width, uint Height, int Samples, PassKind Kind) key = (record.Surface, record.Width, record.Height, record.Samples, record.Kind);
            if (!_passAggregates.TryGetValue(key, out PassAggregate? aggregate))
            {
                aggregate = new PassAggregate();
                _passAggregates[key] = aggregate;
            }

            aggregate.Ns += ns;
            aggregate.Renderings++;
            aggregate.MidScene += record.MidScene ? 1 : 0;
            aggregate.ColorLoads += record.ColorLoad ? 1 : 0;
            aggregate.DepthLoads += record.DepthLoad ? 1 : 0;
            aggregate.DepthStores += record.DepthStore ? 1 : 0;
        }
    }

    /// <summary>The PERF gpu passes line for the frames since the previous one (the window starts again), or null
    /// when the switch is off.</summary>
    private string? PassTimeReport()
    {
        if (!_passTimeOn)
        {
            return null;
        }

        var entries = new List<PassTimeEntry>(_passAggregates.Count);
        foreach (KeyValuePair<(uint Surface, uint Width, uint Height, int Samples, PassKind Kind), PassAggregate> kv in _passAggregates)
        {
            PassAggregate a = kv.Value;
            entries.Add(new PassTimeEntry(kv.Key.Surface, kv.Key.Width, kv.Key.Height, kv.Key.Samples, kv.Key.Kind, a.Ns, a.Renderings, a.MidScene, a.ColorLoads, a.DepthLoads, a.DepthStores));
        }

        string line = FormatPassTimes(_presentCount - _passWindowStartPresent, _passWindowGpuNs, entries, _passUntimed);
        _passAggregates.Clear();
        _passWindowGpuNs = 0;
        _passUntimed = 0;
        _passWindowStartPresent = _presentCount;
        return line;
    }

    /// <summary>The window's sums as read by the tests: GPU time of the frames with timed renderings, and of the renderings.</summary>
    internal (double GpuNs, double PassNs, int Surfaces) PassTimeTotals()
    {
        double passNs = 0;
        foreach (PassAggregate a in _passAggregates.Values)
        {
            passNs += a.Ns;
        }

        return (_passWindowGpuNs, passNs, _passAggregates.Count);
    }

    /// <summary>
    /// "PERF gpu passes (N presented frames): G ms GPU per frame = renderings R ms (P%, K per frame) + outside
    /// renderings O ms; costliest: 0xADDR WxH Sx kind T ms/frame (renderings, ended mid-scene, colour loads, depth
    /// loads, depth stores per frame), ..." (the five costliest surfaces).
    /// </summary>
    internal static string FormatPassTimes(long frames, double gpuNs, List<PassTimeEntry> entries, long untimed)
    {
        double perFrame = Math.Max(1, frames);
        double passNs = 0;
        long renderings = 0;
        foreach (PassTimeEntry e in entries)
        {
            passNs += e.Ns;
            renderings += e.Renderings;
        }

        entries.Sort((a, b) => b.Ns.CompareTo(a.Ns));
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"PERF gpu passes ({frames} presented frames): {gpuNs / 1e6 / perFrame:F2} ms GPU per frame = renderings {passNs / 1e6 / perFrame:F2} ms ");
        sb.Append(CultureInfo.InvariantCulture, $"({(gpuNs > 0 ? 100 * passNs / gpuNs : 0):F0}%, {renderings / perFrame:F1} per frame) + outside renderings {Math.Max(0, gpuNs - passNs) / 1e6 / perFrame:F2} ms");
        if (untimed > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $" ({untimed} renderings not timed)");
        }

        sb.Append("; costliest:");
        if (entries.Count == 0)
        {
            sb.Append(" none");
        }

        for (int i = 0; i < Math.Min(5, entries.Count); i++)
        {
            PassTimeEntry e = entries[i];
            string kind = e.Kind switch
            {
                PassKind.FetchPass => " fetch pass",
                PassKind.Resolve => " resolve",
                _ => "",
            };
            string surface = e.Surface != 0 ? $"0x{e.Surface:X8}" : "no colour";
            sb.Append(i == 0 ? " " : ", ");
            sb.Append(CultureInfo.InvariantCulture, $"{surface} {e.Width}x{e.Height} {e.Samples}x{kind} {e.Ns / 1e6 / perFrame:F2} ms/frame ");
            sb.Append(CultureInfo.InvariantCulture, $"({e.Renderings / perFrame:F1} renderings, {e.MidScene / perFrame:F1} ended mid-scene; colour loads {e.ColorLoads / perFrame:F1}, depth loads {e.DepthLoads / perFrame:F1}, depth stores {e.DepthStores / perFrame:F1})");
        }

        return sb.ToString();
    }

    private void DestroyPassTime()
    {
        foreach (Frame f in _frames)
        {
            if (f?.PassTimes is { Pool.Handle: not 0 } passes)
            {
                _vk.DestroyQueryPool(_dev, passes.Pool, null);
                passes.Pool = default;
            }
        }
    }
}
