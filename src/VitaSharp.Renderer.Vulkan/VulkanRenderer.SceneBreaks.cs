using Silk.NET.Vulkan;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Fewer scene breaks. A Vita scene is one pass over the tiles; the renderer used to end its Vulkan rendering for every
/// texture upload and copy recorded in the middle of it (Killzone: ~13 renderings per scene), and on tile-based GPUs
/// each break costs a store of the tiles and a load of them again.
/// <para>
/// Scene renderings are recorded into secondary command buffers and begun in the primary only when they end (as on
/// tile-based GPUs, the render-pass path and multisampled scenes; desktop GPUs begin single-sampled renderings
/// directly, see <see cref="DefersSingleSampledRenderings"/>). Until then
/// the primary has not begun the rendering, so work that has to run outside a rendering (an upload, a copy, a layout
/// barrier) can be recorded into the primary directly: it lands before the rendering's begin and the rendering goes
/// on. That is "hoisting", and it is exact when the work
/// <list type="bullet">
/// <item>does not read what the open rendering writes (the scene's colour surface, its samples, depth/stencil or tile
/// word): those reads keep the strict order and end the rendering (<see cref="BeginOutside"/> with <c>reads</c>);</item>
/// <item>does not write an image that a draw already recorded in the open rendering samples (the draw would see the
/// new content). Every sampled view is stamped with the rendering it is bound in (<see cref="NoteSampled"/>); a
/// write into a stamped view ends the rendering.</item>
/// </list>
/// Everything recorded before the hoisted work in the primary (earlier renderings, earlier hoisted work) stays before
/// it, so the order of all other work is unchanged.
/// </para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>VITASHARP_SCENE_BREAKS=strict: no hoisting, and desktop GPUs begin single-sampled renderings directly.</summary>
    private static readonly bool s_strictSceneBreaks = string.Equals(Environment.GetEnvironmentVariable(EnvVars.SceneBreaks)?.Trim(), "strict", StringComparison.OrdinalIgnoreCase);

    /// <summary>VITASHARP_SCENE_BREAKS=defer: desktop GPUs record single-sampled renderings into secondaries too (A/B).</summary>
    private static readonly bool s_deferOnDesktop = string.Equals(Environment.GetEnvironmentVariable(EnvVars.SceneBreaks)?.Trim(), "defer", StringComparison.OrdinalIgnoreCase);

    /// <summary>Single-sampled renderings are recorded into secondaries and begun when they end.</summary>
    private bool DeferredRenderings => DefersSingleSampledRenderings(TiledRenderings, UseRenderPasses, s_strictSceneBreaks, s_deferOnDesktop);

    /// <summary>
    /// Whether single-sampled scene renderings are recorded into secondary command buffers and begun when they end:
    /// on tile-based GPUs and on the render-pass path (fewer loads and stores of the tiles), not on desktop GPUs with
    /// dynamic rendering. There a scene drawn through secondaries lost a strip of its later draws for one frame, the
    /// earlier content showing through (Metal Gear Solid HD Collection: red and dark-blue wedges at the
    /// left edge of the cockpit on a GTX 1650), depending on GPU timing and on where the
    /// draws' data sat in the upload ring; the same scene recorded into the primary was right in every run, and the
    /// validation layer (core and synchronization) reported nothing for either. A desktop GPU keeps nothing in tile
    /// memory, so a scene break costs it little. VITASHARP_SCENE_BREAKS=defer defers on desktop GPUs too (unless strict).
    /// </summary>
    public static bool DefersSingleSampledRenderings(bool tiledRenderings, bool renderPasses, bool strict, bool deferOnDesktop) =>
        tiledRenderings || renderPasses || (deferOnDesktop && !strict);

    /// <summary>Work is being recorded into the primary, before the open (deferred) rendering.</summary>
    private bool _hoisting;
    /// <summary>Serial of the open rendering (bumped when one begins).</summary>
    private long _renderingSerial;
    /// <summary>Image view -> serial of the latest rendering a draw binds it in (an upper bound: the next serial
    /// when no rendering is open, see <see cref="NoteSampled"/>).</summary>
    private readonly Dictionary<ulong, long> _sampledIn = new();

    private long _statRenderings, _statScenes, _statHoisted;
    private readonly Dictionary<string, long> _breakReasons = new(), _hoistReasons = new();

    /// <summary>Breaks by caller, counted by <see cref="BreakCause"/> (the array index), for the PERF gpu line and so
    /// the F8 capture.</summary>
    private readonly Dictionary<string, long[]> _breakCauses = new();

    /// <summary>A draw is about to bind <paramref name="view"/> for sampling. The draw lands in the open rendering or,
    /// if one ends before the draw is recorded, in the next one: the stamp is the later of the two.</summary>
    private void NoteSampled(ImageView view)
    {
        if (view.Handle != 0)
        {
            _sampledIn[view.Handle] = _renderingSerial + 1;
        }
    }

    /// <summary>A draw of the open rendering, or of an ended one that will be begun together with it (merge, see
    /// VulkanRenderer.Tiler.cs), samples <paramref name="view"/>.</summary>
    private bool SampledByOpenRendering(ImageView view) =>
        view.Handle != 0 && _sampledIn.TryGetValue(view.Handle, out long stamp)
        && SampledSince(stamp, _chain.Count > 0, _chainStartSerial, _renderingSerial);

    /// <summary>The stamp of <see cref="NoteSampled"/> reaches the open rendering, or the first of the ended ones that
    /// wait to be begun with it.</summary>
    internal static bool SampledSince(long stamp, bool renderingsPending, long chainStartSerial, long renderingSerial) =>
        stamp >= (renderingsPending ? chainStartSerial : renderingSerial);

    /// <summary>
    /// A scene begins: every draw recorded so far belongs to an earlier rendering, and the next draw to a new one. The
    /// stamp of a draw is an upper bound (the open rendering's serial + 1, see <see cref="NoteSampled"/>), which is the
    /// serial the next rendering would get: without a present in between, the first rendering of this scene looked like
    /// it already sampled what the previous scene sampled. One serial is left out, so those stamps end before it
    /// (FIFA 13: 13-36% of its scenes were split to unpack their own depth, and that unpack read the depth the scene
    /// had drawn so far instead of the depth it began with). Renderings still waiting to be begun keep their stamps:
    /// they are compared with the first one's serial.
    /// </summary>
    private void SeparateSceneStamps()
    {
        _renderingSerial++;
    }

    /// <summary>Pixel rectangles (inclusive) the draws of the open rendering, and of the ended ones waiting to be
    /// begun with it, may have written (their region clips): a copy of another part of the scene's own surface sees
    /// the same pixels before them as after them (post-processing atlases: Killzone draws pass after pass into regions
    /// of one surface, each reading the previous region).</summary>
    private readonly List<(int X0, int Y0, int X1, int Y1)> _drawnRects = new();
    private bool _drawnAll;

    private void ResetDrawn()
    {
        _drawnRects.Clear();
        _drawnAll = false;
    }

    /// <summary>A draw into the scene's surface was recorded in the open rendering.</summary>
    private void NoteDrawn()
    {
        if (_drawnAll)
        {
            return;
        }

        if (_drawMinX <= 0 && _drawMinY <= 0 && _drawMaxX == int.MaxValue && _drawMaxY == int.MaxValue)
        {
            _drawnAll = true;
            return;
        }
        (int _drawMinX, int _drawMinY, int _drawMaxX, int _drawMaxY) r = (_drawMinX, _drawMinY, _drawMaxX, _drawMaxY);
        if (_drawnRects.Count > 0 && _drawnRects[^1] == r)
        {
            return;
        }

        if (_drawnRects.Count >= 64)
        {
            _drawnAll = true;
            return;
        }
        _drawnRects.Add(r);
    }

    /// <summary>The surface rectangle may hold pixels drawn by the open rendering (or the renderings merged with it).</summary>
    private bool DrawnInOpen(uint x, uint y, uint w, uint h)
    {
        if (_drawnAll)
        {
            return true;
        }

        long x1 = (long)x + w - 1, y1 = (long)y + h - 1;
        foreach ((int X0, int Y0, int X1, int Y1) r in _drawnRects)
        {
            if (r.X0 <= x1 && r.X1 >= x && r.Y0 <= y1 && r.Y1 >= y)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Counted for the PERF gpu line: why renderings were ended before their scene did.</summary>
    private void NoteBreak(string caller)
    {
        if (!_rendering)
        {
            return;
        }

        _breakReasons[caller] = _breakReasons.GetValueOrDefault(caller) + 1;
        if (_diagActive != null)
        {
            TraceLine($"[break] {caller} before draw id={NextDrawId}");
        }
    }

    /// <summary>
    /// Work outside the rendering that writes <paramref name="writes"/> (a sampled view; default = none) and reads
    /// <paramref name="reads"/> (a colour surface; null = none, only guest memory). Hoisted before the open rendering
    /// when that is exact (see the class summary), else the rendering ends as <see cref="PauseRendering"/> does.
    /// Dispose the result once the work is recorded.
    /// </summary>
    /// <param name="readRect">the part of <paramref name="reads"/> that is read: when it is the scene's own surface and
    /// no draw of the open rendering touched that part, the work is still hoisted (plain single-sampled scenes only)</param>
    private OutsideScope BeginOutside(ImageView writes = default, RenderTarget? reads = null, bool readsDepth = false, (uint X, uint Y, uint W, uint H)? readRect = null,
        [CallerMemberName] string caller = "")
    {
        if (_hoisting)
        {
            return default; // nested: already in the primary
        }

        bool readsOwn = reads != null && reads == _renderTarget
            && !(readRect is { } rr && !HalfTileOpen && !_multisampled && !_supersampled && !_msaaNoDownscale && _tileCmd.Handle != 0 && !DrawnInOpen(rr.X, rr.Y, rr.W, rr.H));
        if (_rendering && !s_strictSceneBreaks && (_tileCmd.Handle != 0 || (_msCmd.Handle != 0 && !_msDirect))
            && !readsOwn && !readsDepth && !SampledByOpenRendering(writes))
        {
            _hoisting = true;
            _statHoisted++;
            _hoistReasons[caller] = _hoistReasons.GetValueOrDefault(caller) + 1;
            return new OutsideScope(this);
        }
        if (_rendering)
        {
            NoteBreakCause(caller, readsOwn, readsDepth, readRect);
        }

        PauseRendering(reads, caller);
        return default;
    }

    /// <summary>Why work outside the rendering ended it instead of being hoisted (<see cref="BeginOutside"/>).</summary>
    internal enum BreakCause
    {
        /// <summary>It reads the part of the scene's own surface that a draw of the open rendering drew (a feedback
        /// loop: the pixels have to be stored first; Killzone's post-processing atlas).</summary>
        OwnDrawn,
        /// <summary>It reads the scene's own surface otherwise (multisampled or supersampled scene, no rectangle).</summary>
        OwnSurface,
        /// <summary>It reads the scene's depth/stencil.</summary>
        OwnDepth,
        /// <summary>It rewrites a view a draw of the open rendering already samples.</summary>
        RewritesSampledView,
        /// <summary>The open rendering is begun directly (not deferred) or the strict mode is on: nothing is hoisted.</summary>
        NotDeferred,
    }

    private static readonly string[] s_breakCauseNames = ["own-drawn", "own-surface", "own-depth", "rewrites-sampled-view", "not-deferred"];

    /// <summary>The cause of a break, from what <see cref="BeginOutside"/> found (checked in that order).</summary>
    internal static BreakCause ClassifyBreak(bool hoistable, bool readsOwn, bool ownRectDrawn, bool readsDepth)
    {
        if (!hoistable)
        {
            return BreakCause.NotDeferred;
        }

        if (readsOwn)
        {
            return ownRectDrawn ? BreakCause.OwnDrawn : BreakCause.OwnSurface;
        }

        return readsDepth ? BreakCause.OwnDepth : BreakCause.RewritesSampledView;
    }

    private void NoteBreakCause(string caller, bool readsOwn, bool readsDepth, (uint X, uint Y, uint W, uint H)? readRect)
    {
        bool hoistable = !s_strictSceneBreaks && (_tileCmd.Handle != 0 || (_msCmd.Handle != 0 && !_msDirect));
        bool ownRectDrawn = readsOwn && readRect is { } rr && !_multisampled && !_supersampled && !_msaaNoDownscale && _tileCmd.Handle != 0
            && DrawnInOpen(rr.X, rr.Y, rr.W, rr.H);
        CountBreakCause(_breakCauses, caller, ClassifyBreak(hoistable, readsOwn, ownRectDrawn, readsDepth));
    }

    internal static void CountBreakCause(Dictionary<string, long[]> causes, string caller, BreakCause cause)
    {
        if (!causes.TryGetValue(caller, out long[]? counts))
        {
            counts = new long[s_breakCauseNames.Length];
            causes[caller] = counts;
        }

        counts[(int)cause]++;
    }

    private string BreakCauseReport() => FormatBreakCauses(_breakCauses);

    /// <summary>"; break causes: RenderTargetRegion own-drawn 10 rewrites-sampled-view 2, ..." for the PERF gpu line
    /// (the six callers with the most breaks), empty when nothing broke.</summary>
    internal static string FormatBreakCauses(Dictionary<string, long[]> causes)
    {
        if (causes.Count == 0)
        {
            return "";
        }

        var sb = new System.Text.StringBuilder("; break causes:");
        foreach (KeyValuePair<string, long[]> kv in causes.OrderByDescending(kv => kv.Value.Sum()).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(6))
        {
            sb.Append(' ').Append(kv.Key);
            for (int i = 0; i < s_breakCauseNames.Length; i++)
            {
                if (kv.Value[i] != 0)
                {
                    sb.Append(' ').Append(s_breakCauseNames[i]).Append(' ').Append(kv.Value[i]);
                }
            }

            sb.Append(',');
        }

        sb.Length--;
        return sb.ToString();
    }

    private readonly struct OutsideScope(VulkanRenderer? owner) : IDisposable
    {
        public void Dispose()
        {
            owner?._hoisting = false;
        }
    }

    /// <summary>Commands are recorded into the primary between renderings: ended renderings waiting for a merge are
    /// begun first.</summary>
    private CommandBuffer PrimaryTouched()
    {
        _primaryTouches++;
        // a command for a frame that was submitted in between (a sync point submits the frame early; per-scene
        // writebacks and transfer callbacks record after it): the next frame's command buffer begins first. Recording
        // into a buffer that was never begun was caught by the validation layer on the Mali-G57 (barriers and
        // writeback copies), where the driver crashed in vkEndCommandBuffer about once in three F1 2011 race loads.
        if (!F.Recording)
        {
            Log.WarnOnce("cmd-not-recording", $"[gpu] commands recorded after the frame was submitted: a new frame begins first ({CallerChain()})");
            BeginFrameIfNeeded();
        }
        // ended renderings waiting to be merged with the next one are begun before anything else goes in
        if (_chain.Count > 0)
        {
            FlushChain(false);
        }

        return F.Cmd;
    }

    private long _primaryTouches;

    /// <summary>The two callers of PrimaryTouched, from the stack trace text (StackFrame.GetMethod is not trim-safe).</summary>
    private static string CallerChain()
    {
        string[] lines = new System.Diagnostics.StackTrace(2, false).ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "?" : string.Join(" <- ", lines.Take(2).Select(l => l.StartsWith("at ") ? l[3..] : l));
    }

    private static string TopReasons(Dictionary<string, long> d) =>
        d.Count == 0 ? "none" : string.Join(", ", d.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key} {kv.Value}"));

    /// <summary>"renderings: N in M scenes (R per scene), hoisted H (...), breaks (...)" for the PERF gpu line.</summary>
    private string SceneBreakReport() =>
        $"renderings {_statRenderings - _statMerged} in {_statScenes} scenes ({(double)(_statRenderings - _statMerged) / Math.Max(1, _statScenes):F2} per scene{(s_strictSceneBreaks ? ", strict" : "")}; " +
        $"{_statMerged} more merged into the previous one), hoisted {_statHoisted} ({TopReasons(_hoistReasons)}), mid-scene breaks: {TopReasons(_breakReasons)}" + BreakCauseReport() + DeferredPresentReport() +
        $"; own-depth unpacks {_statOwnDepthUnpacks}, {_statOwnDepthUnpackBreaks} of them ended the rendering" +
        (FloatBitsJoin ? $"; float draws kept in a raw rendering {_statFloatBitsDraws}" : "");
}
