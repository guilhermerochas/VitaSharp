using Silk.NET.Vulkan;
using System.Numerics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Memory;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// VITASHARP_TEXSET_PERSIST=1: texture descriptor sets kept across submits and frames. Without it the first draw of every
/// material after each of a frame's pool resets allocates and writes its set again (FIFA 13 on a Mali-G57: 457 sets and
/// 1437 descriptor writes a frame on the GPU worker, the phone's bottleneck).
/// <para>
/// A kept set only saves the allocation and the writes, never a decision: each use resolves the stage's units as a draw
/// without it does. A colour target is resolved on every use (its newest scene, the CPU's writes over it, its region or
/// alias copy and its read barrier), a guest-memory texture once per frame and set of targets, through the unit memo.
/// The set is bound again when every unit gives the view it was written with; otherwise it is built anew. Whatever a
/// resolve releases or replaces moves <see cref="_texEpoch"/>, and no set written before that is bound again. The scene's
/// own target, depth and stencil sources, deferred transfers, LOD-lowered views, 2D textures read as cubes and units that
/// resolved to nothing are never kept.
/// </para>
/// <para>
/// The sets come from one pool of <see cref="KeptTexSetLimit"/> that is never reset. A set that no stage uses any more is
/// written again for another one once the frames that may bind it are done, so textures that change every frame neither
/// grow the pool nor allocate. A full pool forgets the stages not drawn in the last frames; until their sets are free the
/// draws take theirs from the frame's pool. (Ryujinx's DescriptorSetCache and yuzu's descriptor update queue keep their
/// sets the same way: by age, reused after the GPU's last use.)
/// </para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Sets in the pool of kept texture sets, vertex and fragment stages together.</summary>
    internal const int KeptTexSetLimit = 4096;
    /// <summary>A full pool forgets the stages that were not drawn for this many frames.</summary>
    private const int KeptTexSetIdleFrames = 2;

    private readonly bool _texSetPersist;
    /// <summary><see cref="KeptTexSetLimit"/>, or less in the tests of a full pool.</summary>
    private readonly int _keptTexSetLimit;

    /// <summary>A descriptor set of the kept pool and the number of stages that bind it.</summary>
    private sealed class KeptTexSet
    {
        public DescriptorSet Set;
        public int Users;
        /// <summary><see cref="_frameSerial"/> when the last stage let it go: frames up to it may bind the set.</summary>
        public long RetiredSerial;
    }

    /// <summary>A unit of a kept stage: what it resolved to when the set was written.</summary>
    private struct KeptUnit
    {
        public int Unit;
        public TexSource Source;
        public ImageView View;
        public Sampler Sampler;
        /// <summary>The texture cache entry of a guest-memory texture; null for a colour target and for memory written
        /// over one (whose <see cref="_texSrcTex"/> is null too).</summary>
        public Texture? Memory;
    }

    private sealed class KeptStage
    {
        public readonly GxmTextureDesc[] Descs = new GxmTextureDesc[16];
        public readonly KeptUnit[] Resolved = new KeptUnit[16];
        public int ResolvedCount;
        public uint Mask;
        public uint Cube;
        public int Units;
        public long Epoch;
        public KeptTexSet? Set;
        public long LastUsedFrame;
        /// <summary>The frame, target set and address space its memory textures were last checked in.</summary>
        public long CheckedFrame = -1;
        public long CheckedTargets;
        public int CheckedSpace;
    }

    private readonly Dictionary<ulong, KeptStage> _keptStagesV = new();
    private readonly Dictionary<ulong, KeptStage> _keptStagesF = new();
    /// <summary>Forgotten stages, used again for new ones.</summary>
    private readonly Stack<KeptStage> _spareKeptStages = new();
    /// <summary>Sets no stage uses, oldest first: free once the frames that may bind them are done.</summary>
    private readonly Queue<KeptTexSet> _retiredTexSetsV = new();
    private readonly Queue<KeptTexSet> _retiredTexSetsF = new();
    private readonly KeptUnit[] _keptUnitScratch = new KeptUnit[16];
    private int _keptUnitCount;
    private DescriptorPool _keptTexSetPool;
    private int _keptTexSetCount;
    private long _keptSweepSerial = -1;
    private long _statKeptHits;
    private long _statKeptMisses;
    private long _statKeptAllocated;
    private long _statKeptRewritten;
    private long _statKeptRejected;
    private long _statKeptChecks;
    private long _statKeptSweeps;
    private long _statKeptPoolFull;

    /// <summary>Kept sets that exist (bound by a stage or waiting to be written again) and how many stages were served by
    /// one without a write (tests).</summary>
    internal int KeptTexSetCount => _keptTexSetCount;

    internal long KeptTexSetHits => _statKeptHits;

    /// <summary>Texture descriptor sets written (kept or from a frame's pool), since the renderer started (tests).</summary>
    internal long TextureSetsWritten => _statTexSetsWritten;

    /// <summary>Whether the texture sets are kept (<see cref="_texSetPersist"/>) when this renderer runs Execute (tests).</summary>
    internal bool KeepsTextureSets => _texSetPersist;

    private long _statTexSetsWritten;

    /// <summary>The log line (F8) of the mode the renderer took: kept or not, and whether by the phone's default or by the
    /// option/VITASHARP_TEXSET_PERSIST.</summary>
    internal static string KeptTexSetModeLine(bool kept, bool asked)
    {
        string source = asked ? "VITASHARP_TEXSET_PERSIST/option" : "default: on on the phone, except on a Qualcomm GPU";
        return $"Texture descriptor sets kept across submits: {(kept ? "on" : "off")} ({source})";
    }

    /// <summary>The renderer's PERF line (F8), kept sets on or off: texture descriptor sets written per frame (FIFA 13's
    /// match wrote 456 a frame without the kept sets).</summary>
    internal static string TextureSetsWrittenReport(long written, double frames, bool kept)
    {
        return FormattableString.Invariant($"; texture sets written {written / Math.Max(1.0, frames):F1}/frame (kept sets {(kept ? "on" : "off")})");
    }

    /// <summary>After resolving one unit of a stage: what it gave, or that the stage cannot be kept.</summary>
    private void NoteKeptUnit(int unit, in DescriptorImageInfo info, ImageView view)
    {
        TexSource kind = _texSrc & TexSource.KindMask;
        bool memory = kind == TexSource.Memory && _texSrcTex != null;
        bool target = kind is TexSource.RenderTarget or TexSource.Region or TexSource.Reinterpret or TexSource.RtMipmapped
            && _texSrcRt != null && _texSrcRt != _renderTarget;
        // resolved on every use, as a target is: the surface under it may be rendered again
        bool memoryOverTarget = kind == TexSource.MemoryOverTarget;
        if (view.Handle == 0 || (_texSrc & ~TexSource.KindMask) != 0 || !(memory || target || memoryOverTarget))
        {
            _reuseOk = false;
            return;
        }

        ref KeptUnit keptUnit = ref _keptUnitScratch[_keptUnitCount++];
        keptUnit.Unit = unit;
        keptUnit.Source = _texSrc;
        keptUnit.View = view;
        keptUnit.Sampler = info.Sampler;
        keptUnit.Memory = memory ? _texSrcTex : null;
    }

    /// <summary>The kept set of a stage whose units still resolve to the views it was written with, or null.</summary>
    private DescriptorSet? KeptTextureSet(bool vertexStage, GxmTextureDesc[] textures, uint mask, uint cube, int units)
    {
        Dictionary<ulong, KeptStage> stages = vertexStage ? _keptStagesV : _keptStagesF;
        if (!stages.TryGetValue(ReuseKey(textures, mask, cube, units), out KeptStage? stage)
            || !BindsTheSame(stage, textures, mask, cube, units) || !StillResolves(stage, textures))
        {
            _statKeptMisses++;
            return null;
        }

        stage.LastUsedFrame = FrameCount;
        _statKeptHits++;
        return stage.Set!.Set;
    }

    private static bool BindsTheSame(KeptStage stage, GxmTextureDesc[] textures, uint mask, uint cube, int units)
    {
        if (stage.Mask != mask || stage.Cube != cube || stage.Units != units)
        {
            return false;
        }

        for (uint remaining = mask; remaining != 0; remaining &= remaining - 1)
        {
            int unit = BitOperations.TrailingZeroCount(remaining);
            if (stage.Descs[unit] != textures[unit])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Resolves the stage's units as a draw without kept sets does: whether each gives the view the set holds.</summary>
    private bool StillResolves(KeptStage stage, GxmTextureDesc[] textures)
    {
        if (stage.Epoch != _texEpoch)
        {
            return false;
        }

        int space = AddressSpace.Current?.Id ?? 0;
        bool memoryChecked = stage.CheckedFrame == FrameCount && stage.CheckedTargets == _targetGen && stage.CheckedSpace == space;
        for (int i = 0; i < stage.ResolvedCount; i++)
        {
            ref KeptUnit keptUnit = ref stage.Resolved[i];
            if (keptUnit.Memory is { } memory && (memoryChecked || MemoryUnitUnchanged(textures[keptUnit.Unit], in keptUnit)))
            {
                memory.LastUsedFrame = FrameCount;
            }
            else
            {
                _statKeptChecks++;
                GxmTextureDesc desc = textures[keptUnit.Unit];
                (ImageView view, ImageLayout _) = ResolveTextureOrSkip(desc, false);
                bool ownTarget = _texSrcRt != null && _texSrcRt == _renderTarget;
                if (view.Handle != keptUnit.View.Handle || _texSrc != keptUnit.Source || _texSrcTex != keptUnit.Memory || ownTarget)
                {
                    return false;
                }

                if (s_unitMemoOn && keptUnit.Memory is { } checkedMemory)
                {
                    _unitMemo[UnitMemoSlot(desc, false)] = new UnitMemo(desc, false, FrameCount, _texEpoch, _targetGen, SpaceIdOf(desc.DataAddress), view, keptUnit.Sampler, checkedMemory);
                }
            }

            NoteSampled(keptUnit.View);
        }

        // a resolve above may have replaced the view of another unit
        if (stage.Epoch != _texEpoch)
        {
            return false;
        }

        stage.CheckedFrame = FrameCount;
        stage.CheckedTargets = _targetGen;
        stage.CheckedSpace = space;
        return true;
    }

    /// <summary>Whether a draw of this frame already resolved the unit to the same texture (the unit memo).</summary>
    private bool MemoryUnitUnchanged(in GxmTextureDesc desc, in KeptUnit keptUnit)
    {
        ref readonly UnitMemo memo = ref _unitMemo[UnitMemoSlot(desc, false)];
        return s_unitMemoOn && memo.Hit(desc, false, FrameCount, _texEpoch, _targetGen) && memo.Space == SpaceIdOf(desc.DataAddress)
            && memo.View.Handle == keptUnit.View.Handle;
    }

    /// <summary>Keeps the stage just resolved and the set written for it.</summary>
    private void KeepTextureSet(bool vertexStage, GxmTextureDesc[] textures, uint mask, uint cube, int units, KeptTexSet? set)
    {
        if (!_reuseOk || set == null)
        {
            _statKeptRejected++;
            return;
        }

        Dictionary<ulong, KeptStage> stages = vertexStage ? _keptStagesV : _keptStagesF;
        ulong key = ReuseKey(textures, mask, cube, units);
        if (!stages.TryGetValue(key, out KeptStage? stage))
        {
            if (stages.Count >= _keptTexSetLimit)
            {
                ForgetIdleKeptStages();
            }

            if (stages.Count >= _keptTexSetLimit)
            {
                RetireUnusedTexSet(set, vertexStage);
                _statKeptRejected++;
                return;
            }

            if (!_spareKeptStages.TryPop(out stage))
            {
                stage = new KeptStage();
            }

            stages.Add(key, stage);
        }

        set.Users++;
        ReleaseKeptTexSet(stage, vertexStage);
        stage.Set = set;
        stage.Mask = mask;
        stage.Cube = cube;
        stage.Units = units;
        stage.Epoch = _texEpoch;
        stage.LastUsedFrame = FrameCount;
        stage.CheckedFrame = FrameCount;
        stage.CheckedTargets = _targetGen;
        stage.CheckedSpace = AddressSpace.Current?.Id ?? 0;
        for (uint remaining = mask; remaining != 0; remaining &= remaining - 1)
        {
            int unit = BitOperations.TrailingZeroCount(remaining);
            stage.Descs[unit] = textures[unit];
        }

        Array.Copy(_keptUnitScratch, stage.Resolved, _keptUnitCount);
        stage.ResolvedCount = _keptUnitCount;
    }

    /// <summary>A set to write for a stage that will be kept: one no frame uses any more, else a new one; null when the pool
    /// is full (the draw takes its set from the frame's pool).</summary>
    private KeptTexSet? TakeKeptTexSet(DescriptorSetLayout layout, bool vertexStage)
    {
        Queue<KeptTexSet> retired = vertexStage ? _retiredTexSetsV : _retiredTexSetsF;
        // a frame slot is begun again only after its last submit retired: s_framesInFlight serials later
        if (retired.TryPeek(out KeptTexSet? oldest) && _frameSerial - oldest.RetiredSerial >= s_framesInFlight)
        {
            _statKeptRewritten++;
            return retired.Dequeue();
        }

        if (_keptTexSetCount >= _keptTexSetLimit)
        {
            _statKeptPoolFull++;
            ForgetIdleKeptStages();
            return null;
        }

        if (_keptTexSetPool.Handle == 0)
        {
            var size = new DescriptorPoolSize(DescriptorType.CombinedImageSampler, (uint)_keptTexSetLimit * 16);
            var poolInfo = new DescriptorPoolCreateInfo { SType = StructureType.DescriptorPoolCreateInfo, MaxSets = (uint)_keptTexSetLimit, PoolSizeCount = 1, PPoolSizes = &size };
            _vk.CreateDescriptorPool(_dev, in poolInfo, null, out _keptTexSetPool).Ok("kept texture set pool");
        }

        var allocateInfo = new DescriptorSetAllocateInfo { SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = _keptTexSetPool, DescriptorSetCount = 1, PSetLayouts = &layout };
        if (_vk.AllocateDescriptorSets(_dev, in allocateInfo, out DescriptorSet set) != Result.Success)
        {
            _statKeptPoolFull++;
            ForgetIdleKeptStages();
            return null;
        }

        _statSets++;
        _statKeptAllocated++;
        _keptTexSetCount++;
        return new KeptTexSet { Set = set };
    }

    private void ReleaseKeptTexSet(KeptStage stage, bool vertexStage)
    {
        if (stage.Set is not { } set)
        {
            return;
        }

        stage.Set = null;
        set.Users--;
        RetireUnusedTexSet(set, vertexStage);
    }

    private void RetireUnusedTexSet(KeptTexSet set, bool vertexStage)
    {
        if (set.Users > 0)
        {
            return;
        }

        set.RetiredSerial = _frameSerial;
        (vertexStage ? _retiredTexSetsV : _retiredTexSetsF).Enqueue(set);
    }

    /// <summary>Forgets the stages that were not drawn lately or hold a replaced view, at most once per submit.</summary>
    private void ForgetIdleKeptStages()
    {
        if (_keptSweepSerial == _frameSerial)
        {
            return;
        }

        _keptSweepSerial = _frameSerial;
        _statKeptSweeps++;
        ForgetIdleKeptStages(_keptStagesV, vertexStage: true);
        ForgetIdleKeptStages(_keptStagesF, vertexStage: false);
    }

    private void ForgetIdleKeptStages(Dictionary<ulong, KeptStage> stages, bool vertexStage)
    {
        foreach ((ulong key, KeptStage stage) in stages)
        {
            if (stage.Epoch == _texEpoch && FrameCount - stage.LastUsedFrame < KeptTexSetIdleFrames)
            {
                continue;
            }

            stages.Remove(key); // (a removal does not end the enumeration)
            ReleaseKeptTexSet(stage, vertexStage);
            Array.Clear(stage.Resolved); // no reference to a texture that may be gone
            _spareKeptStages.Push(stage);
        }
    }

    private void DestroyKeptTexSets()
    {
        if (_keptTexSetPool.Handle != 0)
        {
            _vk.DestroyDescriptorPool(_dev, _keptTexSetPool, null);
        }

        _keptTexSetPool = default;
        _keptTexSetCount = 0;
        _keptStagesV.Clear();
        _keptStagesF.Clear();
        _spareKeptStages.Clear();
        _retiredTexSetsV.Clear();
        _retiredTexSetsF.Clear();
        _texSetV.Serial = -1;
        _texSetF.Serial = -1;
    }

    /// <summary>The kept sets' part of the renderer's PERF line (F8): sets bound again and written per frame, and how many
    /// exist (a number that keeps growing would be a leak).</summary>
    private string KeptTexSetReport()
    {
        if (!_texSetPersist)
        {
            return "";
        }

        double frames = Math.Max(1.0, _workFrames);
        int waiting = _retiredTexSetsV.Count + _retiredTexSetsF.Count;
        return $"; kept texture sets (VITASHARP_TEXSET_PERSIST): {_statKeptHits / frames:F0} reused/frame, {(_statKeptAllocated + _statKeptRewritten) / frames:F1} written/frame ({_statKeptAllocated / frames:F2} new, {_statKeptRewritten / frames:F2} in a set no longer used), " +
            $"{_statKeptMisses / frames:F1} misses, {_statKeptRejected / frames:F1} not kept, {_statKeptChecks / frames:F0} units resolved again/frame; " +
            $"{_keptTexSetCount} of {_keptTexSetLimit} sets exist ({_keptTexSetCount - waiting} in use by {_keptStagesV.Count + _keptStagesF.Count} stages, {waiting} free or waiting for the GPU), {_statKeptSweeps} sweeps, {_statKeptPoolFull} draws with the pool full; " +
            $"view epoch bumps/frame: {_epochBumps[0] / frames:F2} released, {_epochBumps[1] / frames:F2} sampled view, {_epochBumps[2] / frames:F2} alias";
    }
}
