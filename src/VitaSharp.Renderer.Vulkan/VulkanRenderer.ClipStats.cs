using Silk.NET.Vulkan;
using System.Globalization;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// F8 capture: primitives before and after clipping and fragments, per draw and summed per scene, from Vulkan pipeline
/// statistics queries (input assembly primitives, clipping invocations, clipping primitives, fragment shader
/// invocations; the counters RenderDoc shows in its pipeline statistics and Ryujinx exposes for the guest's counter
/// queries). Found on the B15 Zero Time Dilemma bug: whole draws vanished at the near plane and nothing in the capture
/// said so. Every draw is wrapped in a query of its own (inside its rendering, like the replay's cost queries), read
/// when its frame's fence signalled (no wait) and summed per scene target; every <see cref="ClipLinePresents"/>
/// presents the window becomes one "[clip]" line of the detailed log, which the capture's report.txt turns into its
/// "Clipping and fragments" section, with the draws that kept no primitive after clipping (fully clipped) named by
/// present and draw id (the drawring/ ids). On while the detailed log is (a capture records or keeps its pre-roll, or
/// --debug-mode); off, a draw reads one flag and nothing is created or allocated. A device without the
/// pipelineStatisticsQuery feature (SwiftShader, some mobile drivers) logs once that nothing is measured.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Draw pieces measured per frame; more are counted as not measured.</summary>
    private const uint ClipQueriesPerFrame = 8192;
    /// <summary>Counters per query (the four statistics below, in bit order).</summary>
    private const int ClipCounters = 4;
    private const QueryPipelineStatisticFlags ClipStatistics = QueryPipelineStatisticFlags.InputAssemblyPrimitivesBit
        | QueryPipelineStatisticFlags.ClippingInvocationsBit | QueryPipelineStatisticFlags.ClippingPrimitivesBit
        | QueryPipelineStatisticFlags.FragmentShaderInvocationsBit;
    /// <summary>Presents per "[clip]" line (two seconds at 30 fps: a 10-15 s capture gets several).</summary>
    internal const int ClipLinePresents = 60;
    /// <summary>Fully clipped draws named per line.</summary>
    private const int ClipNamedDraws = 8;

    /// <summary>One measured draw: where it was drawn and its queries (one per piece of the draw).</summary>
    private struct ClipDraw
    {
        public long Present, Scene;
        public int Id, FirstQuery, Queries;
        public uint Surface, Width, Height;
        /// <summary>The draw's vertex program (VulkanRenderer.ClipZw.cs measures its later draws when this one is fully clipped).</summary>
        public ulong Vs;
        /// <summary>The fragment program writes its own depth (DEPTHF) / its pipeline enables depth clamp.</summary>
        public bool WritesDepth, DepthClamped;
    }

    /// <summary>A frame's statistics queries and the draws they belong to.</summary>
    private sealed class ClipFrame
    {
        public QueryPool Pool;
        public uint Used;
        public int DrawCount;
        public readonly ClipDraw[] Draws = new ClipDraw[ClipQueriesPerFrame];
        public readonly ulong[] Results = new ulong[ClipQueriesPerFrame * ClipCounters];
    }

    /// <summary>The counts of one scene target (or of the whole window).</summary>
    internal sealed class ClipCounts
    {
        public long Scenes, Draws, PrimitivesIn, ClipIn, ClipOut, Fragments, ZeroFragmentDraws, FullyClippedDraws;
        /// <summary>Draws whose fragment program writes its own depth (DEPTHF) and, of those, the ones whose pipeline
        /// clamps depth instead of clipping at the near plane (VkCore.FragmentDepthClamp). Zero Time Dilemma on Mali:
        /// its DEPTHF rooms were drawn without depth clamp and clipped away, and no line said so.</summary>
        public long DepthDraws, DepthClampedDraws;
        public long LastScene = -1;

        public void AddDepthDraw(bool clamped)
        {
            DepthDraws++;
            if (clamped)
            {
                DepthClampedDraws++;
            }
        }

        public void Add(ulong primitivesIn, ulong clipIn, ulong clipOut, ulong fragments)
        {
            Draws++;
            PrimitivesIn += (long)primitivesIn;
            ClipIn += (long)clipIn;
            ClipOut += (long)clipOut;
            Fragments += (long)fragments;
            if (primitivesIn > 0 && fragments == 0)
            {
                ZeroFragmentDraws++;
                if (clipOut == 0)
                {
                    FullyClippedDraws++;
                }
            }
        }
    }

    /// <summary>The frame being recorded writes statistics queries (decided when its command buffer begins).</summary>
    private bool _clipOn;
    private readonly bool? _clipOption;
    private uint _clipOpen = uint.MaxValue;
    private int _clipDrawFirst = -1, _clipDrawCount;
    /// <summary>The "not supported" line was logged in this detailed-log period.</summary>
    private bool _clipNoticeGiven;
    private long _clipWindowStart = -1, _clipUnmeasured;
    private readonly ClipCounts _clipTotal = new();
    private readonly Dictionary<(uint Surface, uint Width, uint Height), ClipCounts> _clipScenes = new();
    private readonly (long Present, int Id, uint Surface)[] _clipNamed = new (long, int, uint)[ClipNamedDraws];
    private int _clipNamedCount;

    /// <summary>Statistics queries begun since the renderer started (tests: none while off).</summary>
    internal long ClipQueriesWritten { get; private set; }

    /// <summary>The device counts pipeline statistics (tests: the software devices differ).</summary>
    internal bool ClipStatsSupported => _core.PipelineStatisticsQuery;

    /// <summary>The last "[clip]" line (tests).</summary>
    internal string? LastClipLine { get; private set; }

    /// <summary>Whether the clip statistics run: the renderer option when set, else while the detailed log is on.</summary>
    internal static bool ClipStatsActive(bool? option, bool detailedLog) => option ?? detailedLog;

    /// <summary>Start of a frame's command buffer: the statistics queries of the frame are reset when they run.</summary>
    private void ResetClipStats(Frame f)
    {
        _clipOn = false;
        if (!ClipStatsActive(_clipOption, DebugMode.Enabled))
        {
            if (_clipNoticeGiven || _clipWindowStart >= 0)
            {
                FlushClipStats();
                _clipNoticeGiven = false;
            }

            return;
        }

        if (!_core.PipelineStatisticsQuery)
        {
            if (!_clipNoticeGiven)
            {
                _clipNoticeGiven = true;
                LastClipLine = "[clip] not measured: the GPU driver has no pipeline statistics queries (pipelineStatisticsQuery), so primitives before/after clipping and fragments per scene are not in this capture";
                Log.Info(LastClipLine);
            }

            return;
        }

        f.Clip ??= new ClipFrame();
        if (f.Clip.Pool.Handle == 0)
        {
            var ci = new QueryPoolCreateInfo
            {
                SType = StructureType.QueryPoolCreateInfo,
                QueryType = QueryType.PipelineStatistics,
                QueryCount = ClipQueriesPerFrame,
                PipelineStatistics = ClipStatistics,
            };
            if (_vk.CreateQueryPool(_dev, in ci, null, out f.Clip.Pool) != Result.Success)
            {
                f.Clip.Pool = default;
                if (!_clipNoticeGiven)
                {
                    _clipNoticeGiven = true;
                    LastClipLine = "[clip] not measured: the pipeline statistics query pool could not be created";
                    Log.Info(LastClipLine);
                }

                return;
            }
        }

        _vk.CmdResetQueryPool(f.Cmd, f.Clip.Pool, 0, ClipQueriesPerFrame);
        f.Clip.Used = 0;
        f.Clip.DrawCount = 0;
        _clipOn = true;
        _clipNoticeGiven = true;
        if (_clipWindowStart < 0)
        {
            _clipWindowStart = _presentCount;
        }
    }

    /// <summary>Before the draw commands of one piece of a draw (inside its rendering, in the command buffer it is
    /// recorded into: begun and ended there, so no query is active across a secondary command buffer).</summary>
    private void BeginClipQuery(CommandBuffer cmd)
    {
        ClipFrame clip = F.Clip!;
        if (clip.Used >= ClipQueriesPerFrame)
        {
            _clipUnmeasured++;
            return;
        }

        _clipOpen = clip.Used++;
        if (_clipDrawFirst < 0)
        {
            _clipDrawFirst = (int)_clipOpen;
        }

        _clipDrawCount++;
        _vk.CmdBeginQuery(cmd, clip.Pool, _clipOpen, 0);
        ClipQueriesWritten++;
    }

    private void EndClipQuery(CommandBuffer cmd)
    {
        if (_clipOpen == uint.MaxValue)
        {
            return;
        }

        _vk.CmdEndQuery(cmd, F.Clip!.Pool, _clipOpen);
        _clipOpen = uint.MaxValue;
    }

    /// <summary>After the draw was recorded: which draw and scene its queries belong to.</summary>
    private void ClipNoteDraw(bool writesDepth, bool depthClamped)
    {
        ClipFrame clip = F.Clip!;
        if (_clipDrawCount > 0 && clip.DrawCount < clip.Draws.Length)
        {
            ref ClipDraw draw = ref clip.Draws[clip.DrawCount++];
            draw.Present = _presentCount + 1;
            draw.Id = _drawSerial;
            draw.Scene = _sceneSerial;
            draw.Surface = _renderTarget?.Address ?? _depth?.Address ?? 0;
            draw.Width = _renderTarget?.Width ?? _depth?.Width ?? 0;
            draw.Height = _renderTarget?.Height ?? _depth?.Height ?? 0;
            draw.FirstQuery = _clipDrawFirst;
            draw.Queries = _clipDrawCount;
            draw.Vs = _clipDrawVs;
            draw.WritesDepth = writesDepth;
            draw.DepthClamped = depthClamped;
        }

        _clipDrawFirst = -1;
        _clipDrawCount = 0;
    }

    /// <summary>The frame's fence signalled: its draws' counts are added to the window (no wait: they are ready).</summary>
    private void CompleteClipStats(Frame f)
    {
        if (f.Clip is not { } clip || clip.Used == 0)
        {
            return;
        }

        uint used = clip.Used;
        int draws = clip.DrawCount;
        clip.Used = 0;
        clip.DrawCount = 0;
        fixed (ulong* results = clip.Results)
        {
            if (_vk.GetQueryPoolResults(_dev, clip.Pool, 0, used, (nuint)(used * ClipCounters * sizeof(ulong)), results, ClipCounters * sizeof(ulong), QueryResultFlags.Result64Bit) != Result.Success)
            {
                _clipUnmeasured += draws;
                return;
            }
        }

        for (int i = 0; i < draws; i++)
        {
            ref ClipDraw draw = ref clip.Draws[i];
            ulong primitivesIn = 0, clipIn = 0, clipOut = 0, fragments = 0;
            for (int q = draw.FirstQuery; q < draw.FirstQuery + draw.Queries; q++)
            {
                int at = q * ClipCounters;
                primitivesIn += clip.Results[at];
                clipIn += clip.Results[at + 1];
                clipOut += clip.Results[at + 2];
                fragments += clip.Results[at + 3];
            }

            (uint Surface, uint Width, uint Height) key = (draw.Surface, draw.Width, draw.Height);
            if (!_clipScenes.TryGetValue(key, out ClipCounts? scene))
            {
                scene = new ClipCounts();
                _clipScenes[key] = scene;
            }

            if (scene.LastScene != draw.Scene)
            {
                scene.LastScene = draw.Scene;
                scene.Scenes++;
                _clipTotal.Scenes++;
            }

            scene.Add(primitivesIn, clipIn, clipOut, fragments);
            _clipTotal.Add(primitivesIn, clipIn, clipOut, fragments);
            if (draw.WritesDepth)
            {
                scene.AddDepthDraw(draw.DepthClamped);
                _clipTotal.AddDepthDraw(draw.DepthClamped);
            }

            if (primitivesIn > 0 && fragments == 0 && clipOut == 0)
            {
                ClipZwNoteFullyClipped(draw.Vs);
                if (_clipNamedCount < ClipNamedDraws)
                {
                    _clipNamed[_clipNamedCount++] = (draw.Present, draw.Id, draw.Surface);
                }
            }
        }

        if (_presentCount - _clipWindowStart >= ClipLinePresents)
        {
            FlushClipStats();
        }
    }

    /// <summary>Logs the window's "[clip]" line (when anything was measured) and starts a new window.</summary>
    internal void FlushClipStats()
    {
        if (_clipWindowStart >= 0 && (_clipTotal.Draws > 0 || _clipUnmeasured > 0))
        {
            var scenes = new List<(uint Surface, uint Width, uint Height, ClipCounts Counts)>(_clipScenes.Count);
            foreach (KeyValuePair<(uint Surface, uint Width, uint Height), ClipCounts> kv in _clipScenes)
            {
                scenes.Add((kv.Key.Surface, kv.Key.Width, kv.Key.Height, kv.Value));
            }

            LastClipLine = FormatClipLine(_clipWindowStart + 1, _presentCount, _clipTotal, scenes, _clipNamed.AsSpan(0, _clipNamedCount), _clipUnmeasured);
            Log.Info(LastClipLine);
        }

        _clipScenes.Clear();
        _clipTotal.Scenes = _clipTotal.Draws = _clipTotal.PrimitivesIn = _clipTotal.ClipIn = _clipTotal.ClipOut = 0;
        _clipTotal.Fragments = _clipTotal.ZeroFragmentDraws = _clipTotal.FullyClippedDraws = 0;
        _clipTotal.DepthDraws = _clipTotal.DepthClampedDraws = 0;
        _clipTotal.LastScene = -1;
        _clipNamedCount = 0;
        _clipUnmeasured = 0;
        _clipWindowStart = _clipOn ? _presentCount : -1;
    }

    /// <summary>
    /// "[clip] presents #A-#B: D draws in S scenes measured; primitives in P, into clipping C, out of clipping O,
    /// fragments F; draws with 0 fragments Z (fully clipped K: p#present/id@0xSURFACE ...; R rasterized with no
    /// fragment)[; depthf draws N (clamped M)]; by scene target: 0xSURFACE WxH: ..." (the six targets with the most
    /// fully clipped, then 0-fragment draws; "depthf draws" only when a program wrote its own depth: the draws whose
    /// fragment program writes the depth (DEPTHF) and how many of them clamp depth instead of clipping at the near
    /// plane). The fixed phrases are read back by the capture report (CaptureAnalyzer.ClipLines).
    /// </summary>
    internal static string FormatClipLine(long firstPresent, long lastPresent, ClipCounts total,
        List<(uint Surface, uint Width, uint Height, ClipCounts Counts)> scenes, ReadOnlySpan<(long Present, int Id, uint Surface)> named, long unmeasured)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"[clip] presents #{firstPresent}-#{lastPresent}: {total.Draws} draws in {total.Scenes} scenes measured");
        if (unmeasured > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $" ({unmeasured} not measured)");
        }

        sb.Append(CultureInfo.InvariantCulture, $"; primitives in {total.PrimitivesIn}, into clipping {total.ClipIn}, out of clipping {total.ClipOut}, fragments {total.Fragments}");
        sb.Append(CultureInfo.InvariantCulture, $"; draws with 0 fragments {total.ZeroFragmentDraws} (fully clipped {total.FullyClippedDraws}");
        for (int i = 0; i < named.Length; i++)
        {
            sb.Append(i == 0 ? ": " : " ");
            sb.Append(CultureInfo.InvariantCulture, $"p{named[i].Present}#{named[i].Id}@0x{named[i].Surface:X8}");
        }

        if (total.FullyClippedDraws > named.Length)
        {
            sb.Append(" ...");
        }

        sb.Append(CultureInfo.InvariantCulture, $"; {total.ZeroFragmentDraws - total.FullyClippedDraws} rasterized with no fragment)");
        AppendDepthDraws(sb, "; ", total);
        scenes.Sort((a, b) =>
        {
            int byClipped = b.Counts.FullyClippedDraws.CompareTo(a.Counts.FullyClippedDraws);
            if (byClipped != 0)
            {
                return byClipped;
            }

            int byZero = b.Counts.ZeroFragmentDraws.CompareTo(a.Counts.ZeroFragmentDraws);
            return byZero != 0 ? byZero : b.Counts.Fragments.CompareTo(a.Counts.Fragments);
        });
        sb.Append("; by scene target:");
        if (scenes.Count == 0)
        {
            sb.Append(" none");
        }

        for (int i = 0; i < Math.Min(6, scenes.Count); i++)
        {
            (uint surface, uint width, uint height, ClipCounts c) = scenes[i];
            sb.Append(i == 0 ? " " : ", ");
            sb.Append(CultureInfo.InvariantCulture, $"0x{surface:X8} {width}x{height} {c.Scenes} scenes {c.Draws} draws: in {c.PrimitivesIn}, clipping {c.ClipIn} -> {c.ClipOut}, fragments {c.Fragments}, 0-fragment draws {c.ZeroFragmentDraws} (fully clipped {c.FullyClippedDraws})");
            AppendDepthDraws(sb, ", ", c);
        }

        if (scenes.Count > 6)
        {
            sb.Append(CultureInfo.InvariantCulture, $", +{scenes.Count - 6} more targets");
        }

        return sb.ToString();
    }

    /// <summary>"depthf draws N (clamped M)" after <paramref name="separator"/>, when a draw's program wrote its depth.</summary>
    private static void AppendDepthDraws(StringBuilder sb, string separator, ClipCounts counts)
    {
        if (counts.DepthDraws == 0)
        {
            return;
        }

        sb.Append(separator);
        sb.Append(CultureInfo.InvariantCulture, $"depthf draws {counts.DepthDraws} (clamped {counts.DepthClampedDraws})");
    }

    private void DestroyClipStats(Frame f)
    {
        if (f.Clip is { Pool.Handle: not 0 } clip)
        {
            _vk.DestroyQueryPool(_dev, clip.Pool, null);
            clip.Pool = default;
        }

        f.Clip = null;
    }
}
