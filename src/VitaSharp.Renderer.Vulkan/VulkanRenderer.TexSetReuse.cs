using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// VITASHARP_TEXSET_REUSE=1: a stage whose texture units hold the same descriptors as a stage built earlier in the
/// frame reuses that descriptor set without resolving the textures again. Resolving every unit of every draw (texture
/// cache lookups, render-target overlap searches, region checks) was about 6 ms of the GPU worker's frame in Uncharted
/// on the phone, for ~540 draws that mostly bind the same few materials.
/// <para>
/// Only stages whose units all resolved to cached guest-memory textures or to colour targets other than the one being
/// rendered are kept, each with the targets it read and their <see cref="RenderTarget.Version"/>. A kept set is used
/// again while: the frame's descriptor pools were not reset, nothing released or replaced an image view since
/// (<see cref="_texEpoch"/>), no target it read changed, and none of them is the current scene's target. Depth/stencil
/// sources, scene-start copies, LOD-lowered views and cube emulation are never kept.
/// </para>
/// <para>
/// Sets kept across submits (VITASHARP_TEXSET_PERSIST) are another path: VulkanRenderer.TexSetPersist.cs.
/// </para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private static readonly bool s_texSetReuse = Environment.GetEnvironmentVariable(EnvVars.TexSetReuse) == "1";

    private sealed class ReuseEntry
    {
        public readonly GxmTextureDesc[] Descs = new GxmTextureDesc[16];
        public uint Mask, Cube;
        public int Units;
        public long Serial, Epoch;
        public DescriptorSet Set;
        public readonly ImageView[] Views = new ImageView[16];
        public int ViewCount;
        public readonly (RenderTarget Rt, long Version)[] Deps = new (RenderTarget, long)[16];
        public int DepCount;
    }

    private readonly Dictionary<ulong, ReuseEntry> _reuseV = new(), _reuseF = new();
    /// <summary>Bumped whenever an image view that a kept set may reference is released or replaced.</summary>
    private long _texEpoch;
    /// <summary>Why the epoch moved (report): 0 an image released, 1 a target's sampled view replaced, 2 a reinterpreted alias replaced.</summary>
    private readonly long[] _epochBumps = new long[3];
    private readonly Dictionary<string, long> _releaseSites = new();
    private void BumpTexEpoch(int site)
    {
        _texEpoch++;
        _epochBumps[site]++;
    }
    /// <summary>The colour target the last resolved texture came from (null: not a colour target).</summary>
    private RenderTarget? _texSrcRt;
    /// <summary>The texture cache entry the last resolved guest-memory texture came from.</summary>
    private Texture? _texSrcTex;
    private bool _reuseOk;
    private int _reuseDeps;
    private readonly (RenderTarget Rt, long Version)[] _reuseDepScratch = new (RenderTarget, long)[16];
    private long _statReuseHits, _statReuseMisses, _statReuseRejected;

    private static ulong ReuseKey(GxmTextureDesc[] textures, uint mask, uint cube, int units)
    {
        ulong h = 14695981039346656037UL ^ mask ^ ((ulong)cube << 32) ^ ((ulong)units << 56);
        for (uint m = mask; m != 0; m &= m - 1)
        {
            GxmTextureDesc gxmTextureDesc = textures[System.Numerics.BitOperations.TrailingZeroCount(m)];
            h = (h ^ gxmTextureDesc.W0) * 1099511628211UL;
            h = (h ^ gxmTextureDesc.W1) * 1099511628211UL;
            h = (h ^ gxmTextureDesc.W2) * 1099511628211UL;
            h = (h ^ gxmTextureDesc.W3) * 1099511628211UL;
        }
        return h;
    }

    /// <summary>After resolving one unit: whether the stage can still be kept, and what it depends on.</summary>
    private void NoteReuseSource(ImageView v)
    {
        if (v.Handle == 0)
        {
            return; // the dummy texture: stable
        }

        TexSource kind = _texSrc & TexSource.KindMask;
        if ((_texSrc & (TexSource.SceneStart | TexSource.LodLowered | TexSource.Failed)) != 0)
        {
            _reuseOk = false;
            return;
        }
        if (kind == TexSource.Memory)
        {
            return; // the same image in the whole frame
        }
        if (kind is TexSource.RenderTarget or TexSource.Region or TexSource.Reinterpret or TexSource.RtMipmapped
            && _texSrcRt is { } rt && rt != _renderTarget && _reuseDeps < 16)
        {
            _reuseDepScratch[_reuseDeps++] = (rt, rt.Version);
            return;
        }
        _reuseOk = false;
    }

    private DescriptorSet? ReusedTextureSet(bool vertexStage, GxmTextureDesc[] textures, uint mask, uint cube, int units)
    {
        Dictionary<ulong, ReuseEntry> map = vertexStage ? _reuseV : _reuseF;
        if (!map.TryGetValue(ReuseKey(textures, mask, cube, units), out ReuseEntry? reuseEntry))
        {
            _statReuseMisses++;
            return null;
        }
        if (reuseEntry.Serial != _frameSerial || reuseEntry.Epoch != _texEpoch || reuseEntry.Mask != mask || reuseEntry.Cube != cube || reuseEntry.Units != units)
        {
            _statReuseMisses++;
            return null;
        }
        for (uint m = mask; m != 0; m &= m - 1)
        {
            int i = System.Numerics.BitOperations.TrailingZeroCount(m);
            if (reuseEntry.Descs[i] != textures[i])
            {
                _statReuseMisses++;
                return null;
            }
        }
        for (int i = 0; i < reuseEntry.DepCount; i++)
        {
            (RenderTarget? rt, long ver) = reuseEntry.Deps[i];
            if (rt.Version != ver || rt == _renderTarget)
            {
                _statReuseMisses++;
                return null;
            }
            rt.LastTouchedFrame = FrameCount;
            rt.LastUsedFrame = FrameCount;
        }
        // the views are sampled by this draw (scene-break hazards)
        for (int i = 0; i < reuseEntry.ViewCount; i++)
        {
            NoteSampled(reuseEntry.Views[i]);
        }

        _statReuseHits++;
        return reuseEntry.Set;
    }

    private void StoreReusedSet(bool vertexStage, GxmTextureDesc[] textures, uint mask, uint cube, int units, DescriptorSet set, DescriptorImageInfo* infos)
    {
        if (!_reuseOk)
        {
            if (s_texSetReuse)
            {
                _statReuseRejected++;
            }

            return;
        }
        Dictionary<ulong, ReuseEntry> map = vertexStage ? _reuseV : _reuseF;
        if (map.Count > 4096)
        {
            map.Clear();
        }

        ulong key = ReuseKey(textures, mask, cube, units);
        if (!map.TryGetValue(key, out ReuseEntry? reuseEntry))
        {
            map[key] = reuseEntry = new ReuseEntry();
        }

        reuseEntry.Mask = mask;
        reuseEntry.Cube = cube;
        reuseEntry.Units = units;
        reuseEntry.Serial = _frameSerial;
        reuseEntry.Epoch = _texEpoch;
        reuseEntry.Set = set;
        reuseEntry.ViewCount = 0;
        for (uint m = mask; m != 0; m &= m - 1)
        {
            int i = System.Numerics.BitOperations.TrailingZeroCount(m);
            reuseEntry.Descs[i] = textures[i];
            if (infos[i].ImageView.Handle != 0)
            {
                reuseEntry.Views[reuseEntry.ViewCount++] = infos[i].ImageView;
            }
        }
        reuseEntry.DepCount = _reuseDeps;
        for (int i = 0; i < _reuseDeps; i++)
        {
            reuseEntry.Deps[i] = _reuseDepScratch[i];
        }
    }

    private string TexSetReuseReport() => !s_texSetReuse ? "" :
        $"; texture set reuse (VITASHARP_TEXSET_REUSE): {_statReuseHits / Math.Max(1.0, _workFrames):F0} hits/frame, {_statReuseMisses / Math.Max(1.0, _workFrames):F0} misses, {_statReuseRejected / Math.Max(1.0, _workFrames):F0} not kept"
        + $"; view epoch bumps/frame: {_epochBumps[0] / Math.Max(1.0, _workFrames):F2} released ({string.Join(" ", _releaseSites.OrderByDescending(kv => kv.Value).Take(4).Select(kv => $"{kv.Key} {kv.Value / Math.Max(1.0, _workFrames):F2}"))}), {_epochBumps[1] / Math.Max(1.0, _workFrames):F2} sampled view, {_epochBumps[2] / Math.Max(1.0, _workFrames):F2} alias";
}
