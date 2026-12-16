using Silk.NET.Vulkan;
using System.Numerics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

public sealed unsafe partial class VulkanRenderer
{
    private sealed class Texture
    {
        public Image Image;
        public ImageView View;
        public ImageMemoryPool.Allocation Mem;
        public ulong Hash;
        public long CheckedFrame = -1;
        public uint DataStart, DataSize;
        public long LastUsedFrame;
        /// <summary>Dirty-page epoch the contents were last validated at (<see cref="DirtyPages"/>).</summary>
        public uint Stamp;
        /// <summary>Set by GPU transfers into the texture's memory: re-check regardless of the dirty pages.</summary>
        public bool ForceCheck;
        /// <summary><see cref="AddressSpace.Id"/> of the process whose memory the contents were read from (0 for CDRAM
        /// and kernel memory, the same in every space): private memory at the same address is another process's data.</summary>
        public int SpaceId;
        /// <summary>How often the contents changed after the first upload (the content cache keeps images from the second
        /// change on: VulkanRenderer.TexContentCache.cs).</summary>
        public int Changes;
        /// <summary>Levels uploaded as ASTC placeholders while their encode runs in the background
        /// (<see cref="AstcTranscoder.Mode"/>, placeholder mode); null when the image holds the real contents.</summary>
        public ulong[]? AstcPending;
        /// <summary>Upload the same contents again: the placeholders' encodes are ready.</summary>
        public bool AstcRefine;
        /// <summary>The format <see cref="Image"/> was created with (Undefined until the first upload decided it).</summary>
        public Format ImageFormat;
        /// <summary>Provisional mode: RGBA8 bytes of the uncompressed image shown while the ASTC encode of its levels
        /// (<see cref="AstcPending"/>) runs; 0 when the image holds the final format.</summary>
        public long ProvisionalBytes;
    }

    /// <summary>The id the texture cache keeps for data at <paramref name="addr"/> read now (see <see cref="Texture.SpaceId"/>).</summary>
    private static int SpaceIdOf(uint addr) => GuestMemory.IsSharedAddress(addr) ? 0 : AddressSpace.Current?.Id ?? 0;

    /// <summary>Texture cache counters (PERF texcache line).</summary>
    private long _texChecks, _texSkipped, _texHashed, _texHashedBytes, _texHashTicks, _texUploads, _texMissed;
    /// <summary>Time in texture uploads (decode, transcode, staging), and uploads of a content uploaded before.</summary>
    private long _texUploadTicks, _texUploadRepeats;
    /// <summary>Textures uploaded again because the background ASTC encodes of their placeholders were ready.</summary>
    private long _texAstcRefines;
    /// <summary>Contents uploaded so far (for the repeated-upload count), sized once: a video uploads new contents every
    /// frame, and growing the set was a steady allocation on the GPU worker.</summary>
    private HashSet<ulong>? _uploadedContents;
    private const int MaxUploadedContents = 1 << 14;
    private long _sweptFrame = -1;
    private long _sweepTicks;

    /// <summary>VITASHARP_TEXHASH_STATS: why each texture was hashed (null: not counted; tests set it before the first
    /// draw).</summary>
    internal TextureCheckStats? TextureChecks { get; set; } = TextureCheckStats.Enabled ? new TextureCheckStats() : null;

    private string TextureCheckReport() => TextureChecks is { } checks ? "\n" + checks.Line(FrameCount) : "";

    /// <summary>Folds the CPU/HLE page dirty table into page versions, once per frame (GPU worker thread).</summary>
    private void SweepDirtyPages()
    {
        if (_sweptFrame == FrameCount)
        {
            return;
        }

        _sweptFrame = FrameCount;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        DirtyPages.Sweep();
        _sweepTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
    }

    /// <summary>One-line texture cache report: how much guest memory was re-hashed per frame and how much was skipped.</summary>
    public string? Report() => TextureCacheReport() + TextureCheckReport() + "\n" + GpuTimeReport() + (PassTimeReport() is { } passTimes ? "\n" + passTimes : "") + "\n" + SyncReport() + ReplayReport() + DrawRingReport() + NanReport() + "\n" + VramReport() + ResScaleReport() + MobileReport() + WorkerDrawSampleReport() + WorkerProfReport();

    public string TextureCacheReport()
    {
        double frames = Math.Max(1, FrameCount);
        double f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
        return $"PERF texcache ({DirtyPages.Mode switch { "0" => "dirty tracking off", "verify" => "verify", _ => "dirty tracking" }}): " +
               $"{_texChecks / frames:F1} checks/frame, {_texSkipped / frames:F1} clean (skipped), {_texHashed / frames:F1} hashed " +
               $"({_texHashedBytes / frames / 1024:F0} KB/frame, {_texHashTicks / f / frames:F3} ms/frame), {_texUploads / frames:F2} uploads/frame ({_texUploadTicks / f / frames:F3} ms/frame, {_texUploadRepeats / frames:F2} of contents uploaded before), content cache {_texContentHits / frames:F2} images taken back/frame ({_contentCache.Count} kept, {_contentCacheBytes >> 20} MB), " +
               $"sweep {_sweepTicks / f / frames:F3} ms/frame" + (_texAstcRefines > 0 ? $", {_texAstcRefines} uploaded again once their background ASTC encode was ready" : "") + AstcProvisionalReport() + (DirtyPages.Verify ? $", MISSED {_texMissed}" : "")
               + (_options.InspectTextures ? $"; test inspection {_inspectTicks / f / frames:F3} ms/frame ({_inspectDone} inspected, {_inspectDuplicate} repeated contents skipped, {_inspectDeferred} over the frame budget: {_inspectBackground} inspected in the background, {_inspectStale} changed before their turn, {InspectionsQueued} still queued)" : "");
    }

    private readonly record struct TexKey(uint Data, uint Format, uint Width, uint Height, uint Type, uint Mips, uint Stride, uint Palette, bool Gamma, byte YuvProfile);

    private readonly Dictionary<TexKey, Texture> _textures = new();
    private readonly Dictionary<(uint, uint), Sampler> _samplers = new();
    private Image _dummyImage;
    private ImageView _dummyView, _dummyCubeView;
    private ImageMemoryPool.Allocation _dummyMem;
    private Sampler _dummySampler;
    private DescriptorSet? _emptyFbSet;

    private void CreateDummyTexture()
    {
        BeginFrameIfNeeded();
        (_dummyImage, _dummyView, _dummyMem) = CreateImage(MemCat.Other, 1, 1, Format.R8G8B8A8Unorm, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit,
            ImageAspectFlags.ColorBit, layers: 6, cube: true); // cube-compatible: the dummy cube view below needs it
        _vk.DestroyImageView(_dev, _dummyView, null);
        _dummyView = CreateView(_dummyImage, Format.R8G8B8A8Unorm, ImageAspectFlags.ColorBit, 1, 1, false, default);
        _dummyCubeView = CreateView(_dummyImage, Format.R8G8B8A8Unorm, ImageAspectFlags.ColorBit, 1, 6, true, default);
        Barrier(_dummyImage, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit, 0, AccessFlags.TransferWriteBit);
        var clear = new ClearColorValue(1f, 1f, 1f, 1f);
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 6);
        _vk.CmdClearColorImage(Cmd, _dummyImage, ImageLayout.TransferDstOptimal, in clear, 1, in range);
        Barrier(_dummyImage, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
        _dummySampler = GetSampler(0, 0);
        DummyMsView();
    }

    // =================================================================== samplers

    /// <summary>SceGxmTextureFilter: POINT = 0, LINEAR = 1, MIPMAP_LINEAR = 2, MIPMAP_POINT = 3.</summary>
    private static Filter GxmFilter(uint f) => f is 1 or 2 ? Filter.Linear : Filter.Nearest;

    private Sampler GetSampler(uint w0, uint type)
    {
        bool strided = type == GxmTextureDesc.TypeLinearStrided;
        uint key = strided ? (w0 & 0x000031F8u) | 0x80000000u : w0 & 0x07FE3FF8u;
        if (_samplers.TryGetValue((key, type), out Sampler s))
        {
            return s;
        }
        // linear strided textures have no min filter field: the mag filter applies to minification too
        uint mag = (w0 >> 12) & 3, min = strided ? mag : (w0 >> 10) & 3, mip = strided ? 0 : (w0 >> 9) & 1;
        uint u = (w0 >> 6) & 7, v = (w0 >> 3) & 7;
        // signed: the field is biased by 31 (31 = no bias); unsigned subtraction wrapped every negative bias to +huge (1x1 mip)
        float lodBias = strided ? 0 : ((int)((w0 >> 21) & 0x3F) - 31) / 8f;
        var sci = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = GxmFilter(mag),
            MinFilter = GxmFilter(min),
            // the mip filter only chooses blending between levels; the mip chain is always used (lod clamp is the
            // texture's own level count, applied by the image view)
            MipmapMode = mip != 0 ? SamplerMipmapMode.Linear : SamplerMipmapMode.Nearest,
            AddressModeU = Formats.Address(u),
            AddressModeV = Formats.Address(v),
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MipLodBias = Math.Clamp(lodBias, -_core.Properties.Limits.MaxSamplerLodBias, _core.Properties.Limits.MaxSamplerLodBias),
            MinLod = 0,
            MaxLod = strided ? 0.25f : 1000f,
            BorderColor = BorderColor.FloatTransparentBlack,
        };
        if (Environment.GetEnvironmentVariable(EnvVars.SamplerDebug) is { } sd)
        {
            if (sd == "nobias")
            {
                sci.MipLodBias = 0;
            }

            Log.Info($"[gpu] sampler w0=0x{w0:X8} type=0x{type:X8} mag={sci.MagFilter} min={sci.MinFilter} mip={sci.MipmapMode} bias={sci.MipLodBias} maxLod={sci.MaxLod}");
        }
        _vk.CreateSampler(_dev, in sci, null, out s).Ok("vkCreateSampler");
        _samplers[(key, type)] = s;
        return s;
    }

    // =================================================================== descriptor sets

    /// <summary>The last texture set built for each stage: consecutive draws that bind the same views and samplers reuse it
    /// (a set allocation and up to 16 descriptor writes per stage and draw were a large part of the GPU worker's time on
    /// a Mali phone). Valid until a frame's descriptor pools are reset (<see cref="_frameSerial"/>).</summary>
    private sealed class TexSetCache
    {
        public readonly DescriptorImageInfo[] Infos = new DescriptorImageInfo[16];
        public DescriptorSet Set;
        public long Serial = -1;
        public int Units;
        public uint Mask;
        /// <summary>The set as one kept across submits (VulkanRenderer.TexSetPersist.cs); null: from the frame's pool.</summary>
        public KeptTexSet? Kept;
    }
    private readonly TexSetCache _texSetV = new(), _texSetF = new();

    /// <summary>The texture's view, or none when there is no GPU memory for it even after eviction (the draw samples the
    /// dummy texture instead). Kept out of <see cref="BuildTextureSet"/>: a handler inside its loop forced the loop's
    /// locals to memory.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private (ImageView, ImageLayout) ResolveTextureOrSkip(GxmTextureDesc desc, bool asCube)
    {
        try
        {
            return ResolveTexture(desc, asCube);
        }
        catch (VkOutOfMemoryException e)
        {
            _oomTextures++;
            LogOom($"[vram] out of GPU memory, texture 0x{desc.DataAddress:X8} {desc.Width}x{desc.Height} fmt 0x{desc.Format:X8} skipped for this draw (present {_presentCount}, draw {_drawSerial}): {e.Message}", force: _oomTextures <= 3);
            return default;
        }
    }

    /// <summary>VITASHARP_TEXLOOKUP=old: the texture lookups of main b29e26a, for A/B runs on the phone.</summary>
    internal static readonly bool s_texLookupOld = Environment.GetEnvironmentVariable(EnvVars.TexLookup)?.Trim() == "old";

    /// <summary>The b29e26a loop (every unit visited, the handler inside the loop), kept for A/B runs.</summary>
    private void FillTextureInfosOld(DescriptorImageInfo* infos, GxmTextureDesc[] textures, uint used, uint cubeSamplers, int units, bool vertexStage)
    {
        for (int i = 0; i < units; i++)
        {
            GxmTextureDesc desc = textures[i];
            ImageView view = _dummyView;
            Sampler sampler = _dummySampler;
            ImageLayout layout2 = ImageLayout.ShaderReadOnlyOptimal;
            bool cubeType = desc.TextureType is GxmTextureDesc.TypeCube or GxmTextureDesc.TypeCubeArbitrary;
            bool asCube = !cubeType && (cubeSamplers & (1u << i)) != 0;
            if (asCube)
            {
                cubeType = true;
            }

            if ((used & (1u << i)) != 0 && !desc.IsNull)
            {
                ImageView v;
                ImageLayout imageLayout;
                try
                {
                    (v, imageLayout) = ResolveTexture(desc, asCube);
                }
                catch (VkOutOfMemoryException e)
                {
                    (v, imageLayout) = (default, default);
                    _oomTextures++;
                    LogOom($"[vram] out of GPU memory, texture 0x{desc.DataAddress:X8} {desc.Width}x{desc.Height} fmt 0x{desc.Format:X8} skipped for this draw (present {_presentCount}, draw {_drawSerial}): {e.Message}", force: _oomTextures <= 3);
                }
                if (v.Handle != 0)
                {
                    view = v;
                    layout2 = imageLayout;
                    sampler = GetSampler(desc.W0, desc.TextureType);
                    NoteSampled(v);
                }
                else if (cubeType)
                {
                    view = _dummyCubeView;
                }

                if (_drawRing != null)
                {
                    DrawRingTexture(vertexStage, i, desc, v.Handle == 0);
                }
            }
            else if (cubeType)
            {
                view = _dummyCubeView;
            }

            infos[i] = new DescriptorImageInfo(sampler, view, layout2);
        }
    }

    /// <summary>
    /// A small direct-mapped memo of texture units that resolved to guest-memory textures in this frame: a unit with the
    /// same descriptor takes the view and sampler again without the lookups (colour/depth target scans, the texture
    /// cache key, the sampler table). Consecutive draws mostly bind the same textures (F1 2011's ~1,400 draws a frame:
    /// unit resolution was about half of the GPU worker's per-draw time). An entry holds while the frame, the view epoch
    /// (<see cref="_texEpoch"/>: no image released or replaced) and the colour/depth target set (<see cref="_targetGen"/>)
    /// are the ones it was made in; colour-target sources are never memoised (their barriers and versions are per use).
    /// VITASHARP_UNIT_MEMO=0 turns it off (A/B).
    /// </summary>
    private readonly struct UnitMemo(GxmTextureDesc desc, bool asCube, long frame, long epoch, long targetGen, int space, ImageView view, Sampler sampler, Texture tex)
    {
        private readonly GxmTextureDesc _desc = desc;
        private readonly bool _asCube = asCube;
        private readonly long _frame = frame, _epoch = epoch, _targetGen = targetGen;
        public readonly int Space = space;
        public readonly ImageView View = view;
        public readonly Sampler Sampler = sampler;
        public readonly Texture? Tex = tex;
        public bool Hit(in GxmTextureDesc gxmTextureDesc, bool asCube, long frame, long epoch, long targetGen) =>
            _frame == frame && _epoch == epoch && _targetGen == targetGen && _asCube == asCube && _desc == gxmTextureDesc && Tex != null;
    }

    private static readonly bool s_unitMemoOn = Environment.GetEnvironmentVariable(EnvVars.UnitMemo) != "0";
    private readonly UnitMemo[] _unitMemo = new UnitMemo[1024];
    private long _statUnitMemoHits;
    /// <summary>Bumped whenever a colour or depth target is added or removed (texture sources may change).</summary>
    private long _targetGen;

    private static int UnitMemoSlot(in GxmTextureDesc gxmTextureDesc, bool asCube) =>
        (int)((gxmTextureDesc.W2 >> 4 ^ gxmTextureDesc.W2 >> 13 ^ gxmTextureDesc.W0 ^ gxmTextureDesc.W1 >> 7 ^ (asCube ? 0x55u : 0)) & 1023);

    private DescriptorSet BuildTextureSet(DescriptorSetLayout layout, GxmTextureDesc[] textures, uint used, uint cubeSamplers)
    {
        ProfMark(ProfPhase.TexPre);
        bool vertexStage = layout.Handle == _texLayoutV.Handle;
        int units = vertexStage ? _texUnitsV : _texUnitsF;
        DescriptorImageInfo* infos = stackalloc DescriptorImageInfo[16];
        WriteDescriptorSet* writes = stackalloc WriteDescriptorSet[16];
        // only the units the program samples are resolved and written: the others are never read by its shader (a set
        // from a frame pool may leave them undefined). Visiting all 16 units per stage and draw (a descriptor built for
        // each, in a loop the exception handler kept out of registers) was the GPU worker's largest own cost in F1 2011
        // races on the phone.
        uint mask = units >= 32 ? used : used & ((1u << units) - 1);
        // the draw ring and the draw trace record where each unit's texture came from: every unit is resolved
        bool recordSources = _drawRing != null || TracingThisFrame;
        if (_texSetPersist && !s_texLookupOld && !recordSources && KeptTextureSet(vertexStage, textures, mask, cubeSamplers, units) is { } keptSet)
        {
            ProfMark(ProfPhase.TexHit);
            return keptSet;
        }

        if (s_texSetReuse && !_texSetPersist && !s_texLookupOld && !recordSources && ReusedTextureSet(vertexStage, textures, mask, cubeSamplers, units) is { } reused)
        {
            ProfMark(ProfPhase.TexHit);
            return reused;
        }
        _reuseOk = (s_texSetReuse || _texSetPersist) && !s_texLookupOld && !recordSources;
        _reuseDeps = 0;
        _keptUnitCount = 0;
        if (s_texLookupOld)
        {
            FillTextureInfosOld(infos, textures, used, cubeSamplers, units, vertexStage);
        }
        else
        {
            for (uint m = mask; m != 0; m &= m - 1)
            {
                int i = System.Numerics.BitOperations.TrailingZeroCount(m);
                GxmTextureDesc desc = textures[i];
                bool cubeType = desc.TextureType is GxmTextureDesc.TypeCube or GxmTextureDesc.TypeCubeArbitrary;
                // a 2D texture bound to a samplerCube (Resistance's window reflections): binding the 2D view there is
                // undefined in Vulkan (NVIDIA returned saturated red), so the texture is read as a cube whose six faces
                // are the 2D image
                bool asCube = !cubeType && (cubeSamplers & (1u << i)) != 0;
                if (asCube)
                {
                    cubeType = true;
                }

                ref DescriptorImageInfo info = ref infos[i];
                info.Sampler = _dummySampler;
                info.ImageView = cubeType ? _dummyCubeView : _dummyView;
                info.ImageLayout = ImageLayout.ShaderReadOnlyOptimal;
                if (desc.IsNull)
                {
                    continue;
                }

                ProfMark(ProfPhase.TexResolve);
                ImageView v;
                ImageLayout imageLayout;
                ref UnitMemo memo = ref _unitMemo[UnitMemoSlot(desc, asCube)];
                if (s_unitMemoOn && memo.Hit(desc, asCube, FrameCount, _texEpoch, _targetGen) && memo.Space == SpaceIdOf(desc.DataAddress) && _drawRing == null)
                {
                    // the same guest-memory texture as a unit resolved earlier this frame: nothing it depends on changed
                    v = memo.View;
                    imageLayout = ImageLayout.ShaderReadOnlyOptimal;
                    _texSrc = TexSource.Memory;
                    _texSrcTex = memo.Tex;
                    _texSrcRt = null;
                    _texSrcAddr = 0;
                    memo.Tex!.LastUsedFrame = FrameCount;
                    info.ImageView = v;
                    info.ImageLayout = imageLayout;
                    info.Sampler = memo.Sampler;
                    NoteSampled(v);
                    _statUnitMemoHits++;
                    ProfUnit(TexSource.Memory | TexSource.Memo);
                }
                else
                {
                    (v, imageLayout) = ResolveTextureOrSkip(desc, asCube);
                    ProfUnit(_texSrc);
                    if (v.Handle != 0)
                    {
                        info.ImageView = v;
                        info.ImageLayout = imageLayout;
                        info.Sampler = GetSampler(desc.W0, desc.TextureType);
                        NoteSampled(v);
                        if (s_unitMemoOn && _texSrc == TexSource.Memory && _texSrcTex is { } t && t.View.Handle == v.Handle && !TracingThisFrame)
                        {
                            memo = new UnitMemo(desc, asCube, FrameCount, _texEpoch, _targetGen, SpaceIdOf(desc.DataAddress), v, info.Sampler, t);
                        }
                    }
                }
                if (_drawRing != null)
                {
                    DrawRingTexture(vertexStage, i, desc, v.Handle == 0);
                }

                if (TracingThisFrame)
                {
                    TraceTextureSource(vertexStage, i, desc, v.Handle == 0);
                }

                if (_reuseOk)
                {
                    if (_texSetPersist)
                    {
                        NoteKeptUnit(i, in info, v);
                    }
                    else
                    {
                        NoteReuseSource(v);
                    }
                }

                ProfMark(ProfPhase.TexSampler);
            }
        }

        ProfMark(ProfPhase.TexResolve);
        TexSetCache cache = vertexStage ? _texSetV : _texSetF;
        if (cache.Serial == _frameSerial && cache.Units == units && cache.Mask == mask && cache.Set.Handle != 0)
        {
            bool same = true;
            for (int i = 0; i < units && same; i++)
            {
                if ((mask & (1u << i)) == 0)
                {
                    continue;
                }

                ref DescriptorImageInfo c = ref cache.Infos[i];
                same = c.Sampler.Handle == infos[i].Sampler.Handle && c.ImageView.Handle == infos[i].ImageView.Handle && c.ImageLayout == infos[i].ImageLayout;
            }
            if (same)
            {
                if (_texSetPersist)
                {
                    // only while a stage still holds it: a set let go is written again for another one later
                    KeepTextureSet(vertexStage, textures, mask, cubeSamplers, units, cache.Kept is { Users: > 0 } ? cache.Kept : null);
                }
                else
                {
                    StoreReusedSet(vertexStage, textures, mask, cubeSamplers, units, cache.Set, infos);
                }

                return cache.Set;
            }
        }
        // a set that will be kept across submits comes from a pool that is never reset (VulkanRenderer.TexSetPersist.cs)
        KeptTexSet? kept = _texSetPersist && _reuseOk ? TakeKeptTexSet(layout, vertexStage) : null;
        DescriptorSet set = kept?.Set ?? AllocSet(layout);
        uint n = 0;
        for (int i = 0; i < units; i++)
        {
            if ((mask & (1u << i)) == 0)
            {
                continue;
            }

            writes[n++] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = set,
                DstBinding = (uint)i,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &infos[i],
            };
            cache.Infos[i] = infos[i];
        }
        if (n > 0)
        {
            _vk.UpdateDescriptorSets(_dev, n, writes, 0, null);
            _statTexSetsWritten++;
        }

        ProfMark(ProfPhase.TexAlloc);
        _statDescWrites += n;
        cache.Mask = mask;
        cache.Set = set;
        cache.Kept = kept;
        cache.Serial = _frameSerial;
        cache.Units = units;
        if (_texSetPersist)
        {
            KeepTextureSet(vertexStage, textures, mask, cubeSamplers, units, kept);
        }
        else
        {
            StoreReusedSet(vertexStage, textures, mask, cubeSamplers, units, set, infos);
        }

        return set;
    }

    // cached in _emptyFbSet for the renderer's lifetime: allocated from the persistent pool, not a frame pool
    private DescriptorSet BuildEmptyFbSet() => BuildFetchSet(_dummyView, ImageLayout.ShaderReadOnlyOptimal, DummyMsView(), ImageLayout.General, persistent: true);

    /// <summary>Framebuffer-fetch set: <paramref name="view"/> single-sampled, <paramref name="msView"/> multisampled.</summary>
    private DescriptorSet BuildFetchSet(ImageView view, ImageLayout layout, ImageView msView, ImageLayout msLayout, bool persistent = false)
    {
        DescriptorSet set = persistent ? AllocPersistentSet(_fbLayout) : AllocSet(_fbLayout);
        DescriptorImageInfo* info = stackalloc DescriptorImageInfo[2] { new(_dummySampler, view, layout), new(_dummySampler, msView, msLayout) };
        WriteDescriptorSet* w = stackalloc WriteDescriptorSet[2];
        for (int i = 0; i < 2; i++)
        {
            w[i] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = (uint)i, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &info[i] };
        }

        _vk.UpdateDescriptorSets(_dev, 2, w, 0, null);
        return set;
    }

    // programmable blending: shaders read a copy of the current colour target
    private Image _fbCopy;
    private ImageView _fbCopyView;
    private ImageMemoryPool.Allocation _fbCopyMem;
    private uint _fbCopyW, _fbCopyH;
    private Format _fbCopyFormat;
    /// <summary>Framebuffer-fetch copies of other sizes/formats, kept for reuse (all in GENERAL layout).</summary>
    private readonly Dictionary<(uint W, uint H, Format F), (Image Image, ImageView View, ImageMemoryPool.Allocation Mem)> _fbCopies = new();
    private long _fbCopiesPixels;
    private readonly HashSet<uint> _ssFetchLogged = new();
    private readonly HashSet<(uint Address, Format Format)> _fetchCopyLogged = new();

    /// <param name="tileWord1">the shader also reads the scene's tile-word attachment (a copy of it, binding 4 / 5 multisampled)</param>
    /// <param name="rawWords">the shader reads the pixel's raw words (<see cref="Core.Gxm.Shader.GeneratedShader.FetchesRawWords"/>):
    /// the single-sampled copy is an unsigned-integer image</param>
    private DescriptorSet BuildFramebufferFetchSet(bool tileWord1, bool rawWords)
    {
        DescriptorSet set = BuildFramebufferFetchSet(rawWords);
        if (tileWord1 && _tileWord1 != null && _renderTarget != null) // (never the persistent empty set: there is a target)
        {
            // the colour copy above ended the rendering (multisampled: stored its samples and the word's)
            EndRendering(resolve: false);
            WriteTileWord1Copy(set, CopyTileWord1(), _multisampled);
        }
        return set;
    }

    private DescriptorSet BuildFramebufferFetchSet(bool rawWords = false)
    {
        if (_renderTarget == null)
        {
            return _emptyFbSet ??= BuildEmptyFbSet();
        }

        if (_multisampled)
        {
            return BuildMsaaFetchSet(rawWords);
        }
        // A supersampled (MSAA downscale) scene rasterises at 2x, so gl_FragCoord addresses samples and the shader
        // must read the sample image, not the 1x surface (reading the surface put a half-size copy of the scene into
        // the top-left quarter of every programmable-blending pass). Each sample reads its own value, as on hardware;
        // the samples are box-filtered into the surface when rendering pauses for something else.
        EndRendering(resolve: !_supersampled && !HalfTileOpen);
        SupersampleImage? supersampleImage = _supersampled ? GetSupersampleImage(_renderTarget) : null;
        if (supersampleImage != null && _ssFetchLogged.Add(_renderTarget.Address))
        {
            Log.Info($"[gpu] programmable blending in supersampled scene 0x{_renderTarget.Address:X8}: shaders read the {supersampleImage.Width}x{supersampleImage.Height} sample image");
        }

        uint w = supersampleImage?.Width ?? _renderTarget.ImgW, h = supersampleImage?.Height ?? _renderTarget.ImgH;
        // raw words: the copy has the integer format of the surface's raw view (same texel size, so the image copy is
        // bit-exact) and the shader reads it with a usampler2D
        Format copyFormat = rawWords ? FetchWordsFormat(_renderTarget) : _rtAttachFormat;
        // once per target and copy format (F8 log): which copy the programmable-blending shaders read, so a capture
        // shows whether a blend of packed G-buffer bytes read exact words (an unsigned-integer copy) or went through a
        // float view (the colour copy, where NaN halves can be canonicalised)
        if (_fetchCopyLogged.Add((_renderTarget.Address, copyFormat)))
        {
            string reader = rawWords ? "raw words" : "colour";
            Log.Info($"[gpu] programmable blending on render target 0x{_renderTarget.Address:X8} fmt 0x{_renderTarget.ColorFormat:X8} ({_renderTarget.Format}): {reader} read from a {copyFormat} copy");
        }
        if (_fbCopy.Handle == 0 || _fbCopyW != w || _fbCopyH != h || _fbCopyFormat != copyFormat)
        {
            // games alternate between targets of different sizes: keep the copies per size/format instead of recreating
            // one (image, memory, deferred destroy closure) on every switch
            if (_fbCopy.Handle != 0)
            {
                (Image _fbCopy, ImageView _fbCopyView, ImageMemoryPool.Allocation _fbCopyMem) old = (_fbCopy, _fbCopyView, _fbCopyMem);
                // bounded: at most 32 spare copies and 4 M pixels (16 MB at 4 bytes per pixel)
                if (_fbCopies.Count < 32 && _fbCopiesPixels + (long)_fbCopyW * _fbCopyH <= 4L << 20)
                {
                    _fbCopies[(_fbCopyW, _fbCopyH, _fbCopyFormat)] = old;
                    _fbCopiesPixels += (long)_fbCopyW * _fbCopyH;
                }
                else
                {
                    (Image oi, ImageView ov, ImageMemoryPool.Allocation om) = old;
                    DestroyAfterGpu(() => { _vk.DestroyImageView(_dev, ov, null); _vk.DestroyImage(_dev, oi, null); _imagePool.Free(om); });
                }
            }
            if (_fbCopies.Remove((w, h, copyFormat), out (Image Image, ImageView View, ImageMemoryPool.Allocation Mem) cached))
            {
                _fbCopiesPixels -= (long)w * h;
                (_fbCopy, _fbCopyView, _fbCopyMem) = cached; // already in GENERAL layout
                _fbCopyW = w;
                _fbCopyH = h;
                _fbCopyFormat = copyFormat;
            }
            else
            {
                // with surface gamma the copy is sRGB too, so the shader reads linear values
                (_fbCopy, _fbCopyView, _fbCopyMem) = CreateImage(MemCat.Region, w, h, copyFormat, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit, ImageAspectFlags.ColorBit);
                _fbCopyW = w;
                _fbCopyH = h;
                _fbCopyFormat = copyFormat;
                Barrier(_fbCopy, ImageLayout.Undefined, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit, 0, AccessFlags.TransferWriteBit);
            }
        }
        Image src = _renderTarget.Image;
        if (supersampleImage != null || HalfTileOpen)
        {
            src = SingleFetchImage(); // the samples, or the half-float image of an open run (VulkanRenderer.HalfTile.cs)
            Barrier(src, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
                PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
                AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        }
        else
        {
            _renderTarget.Dirty = true;
            SyncRenderTargetForRead(_renderTarget);
        }
        // a raw-word shader declares the multisampled binding unsigned too: its dummy is an unsigned image
        ImageView msDummy = rawWords ? TileWord1DummyView(multisampled: true) : DummyMsView();
        // only the draw's region clip is read (shaders fetch at their own fragment)
        if (FetchRegion(SceneScale, w, h) is not (var offset, var extent))
        {
            return BuildFetchSet(_fbCopyView, ImageLayout.General, msDummy, ImageLayout.General);
        }

        Barrier(_fbCopy, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.FragmentShaderBit, PipelineStageFlags.TransferBit,
            AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit);
        var copy = new ImageCopy
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            SrcOffset = offset,
            DstOffset = offset,
            Extent = extent,
        };
        DevStampOp();
        CostCopy(copy.Extent, Format.Undefined);
        _vk.CmdCopyImage(Cmd, src, ImageLayout.General, _fbCopy, ImageLayout.General, 1, in copy);
        Barrier(_fbCopy, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit,
            AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
        // the copy must finish before the scene renders into the samples / surface again
        Barrier(src, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit,
            AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit);
        return BuildFetchSet(_fbCopyView, ImageLayout.General, msDummy, ImageLayout.General);
    }

    /// <summary>
    /// Format of the copy a raw-word framebuffer fetch reads (<see cref="Core.Gxm.Shader.GeneratedShader.FetchesRawWords"/>):
    /// the integer view of the surface with the same texel size, so the image copy is bit-exact. 32-bit words for F32 /
    /// F32F32, the 16-bit unsigned view of a half-float surface (two halves per word: ShaderGenerator's
    /// lastFragHalfWords); the colour attachment format when the surface has none.
    /// </summary>
    private Format FetchWordsFormat(RenderTarget rt)
    {
        Format wordsFormat = RawAttachmentFormat(rt.Format, 32);
        if (wordsFormat == Format.Undefined)
        {
            wordsFormat = RawAttachmentFormat(rt.Format, 16);
        }

        return wordsFormat != Format.Undefined ? wordsFormat : _rtAttachFormat;
    }

    // =================================================================== texture resolution

    private (ImageView, ImageLayout) ResolveTexture(GxmTextureDesc gxmTextureDesc, bool asCube = false)
    {
        uint addr = gxmTextureDesc.DataAddress;
        uint w = gxmTextureDesc.Width, h = gxmTextureDesc.Height;
        bool gamma = gxmTextureDesc.GammaMode != 0;
        if (s_traceTexAddr != 0 && addr - s_traceTexAddr < 0x100000)
        {
            Log.Info($"[trace-tex] resolve-entry 0x{addr:X8} {w}x{h} type 0x{gxmTextureDesc.TextureType:X8} rt={RenderTargetContaining(addr) != null}");
        }
        // a 2D texture sampled as a cube: only plain square textures (rendered surfaces keep the dummy cube)
        // _texSrc/_texSrcAddr: which path was taken, for the debug-mode draw ring (VulkanRenderer.DrawRing.cs)
        _texSrcAddr = 0;
        _texSrcRt = null;
        _texSrcTex = null;
        _texSrcScale = 1f;
        _texSrcReadScale = 1f;
        if (asCube && (w != h || RenderTargetContaining(addr) != null))
        {
            _texSrc = TexSource.None;
            return (default, default);
        }
        if (asCube)
        {
            _texSrc = TexSource.MemoryCube;
            return ResolveMemoryTexture(gxmTextureDesc, addr, w, h, gamma, asCube);
        }
        // LOD min on a texture whose base level is a rendered surface: the sampler never reads level 0, it reads the
        // smaller levels that follow it in memory (which are usually not part of the surface)
        if (gxmTextureDesc.LodMin > 0 && gxmTextureDesc.MipCount > 1 && gxmTextureDesc.TextureType is not (GxmTextureDesc.TypeCube or GxmTextureDesc.TypeCubeArbitrary)
            && RenderTargetContaining(addr) != null && BaseLevelView(gxmTextureDesc) is { } lowered)
        {
            (ImageView, ImageLayout) res = ResolveTexture(lowered);
            _texSrc |= TexSource.LodLowered;
            return res;
        }
        // depth surfaces sampled as textures (X8U24 / F32 / U16): read the GPU depth, unless a colour target
        // rendered later reuses the same memory
        if (DepthTextureSource(addr, gxmTextureDesc) is { } depthSrc)
        {
            bool newerColor = false;
            foreach (RenderTarget rt in _renderTargets.Values)
            {
                if (rt.LastScene > depthSrc.LastScene && addr >= rt.Address && addr < rt.Address + rt.Stride * (uint)Formats.ColorBytesPerPixel(rt.ColorFormat) * rt.Height)
                {
                    newerColor = true;
                    break;
                }
            }

            if (!newerColor)
            {
                _texSrc = TexSource.Depth;
                _texSrcAddr = depthSrc.Address;
                _texSrcScale = depthSrc.Scale;
                _texSrcReadScale = depthSrc.Scale;
                return DepthTexture(depthSrc, w, h);
            }
        }
        // a separate stencil plane sampled as U8: read the GPU stencil, unless a colour target rendered later reuses it
        if (StencilTextureSource(addr, gxmTextureDesc) is { } stencilSrc
            && (RenderTargetContaining(addr) is not { } laterRt || laterRt.LastScene < stencilSrc.LastScene))
        {
            _texSrc = TexSource.Depth;
            _texSrcAddr = stencilSrc.StencilAddress;
            _texSrcScale = stencilSrc.Scale;
            _texSrcReadScale = stencilSrc.Scale;
            return StencilTexture(stencilSrc, gxmTextureDesc);
        }
        if (DebugMode.Enabled)
        {
            DbgTextureOverlap(gxmTextureDesc);
        }
        // rendered surfaces are used directly (or a region of them is copied out)
        RenderTarget? layoutMiss = null;
        RenderTarget? cpuRewritten = null;
        foreach (RenderTarget target in TargetsContaining(addr))
        {
            RenderTarget rt = target;
            // in use from here on: an allocation below (region, alias, mip chain, mirror) that runs out of memory must not evict it
            target.LastTouchedFrame = FrameCount;
            int bpp = Formats.ColorBytesPerPixel(rt.ColorFormat);
            uint rowBytes = rt.Stride * (uint)bpp;
            if (addr < rt.Address || addr >= rt.Address + rowBytes * rt.Height)
            {
                continue;
            }

            bool linear = gxmTextureDesc.TextureType is GxmTextureDesc.TypeLinear or GxmTextureDesc.TypeLinearStrided;
            uint texRow = gxmTextureDesc.TextureType == GxmTextureDesc.TypeLinearStrided ? gxmTextureDesc.StrideBytes : Align(w, 8) * (uint)bpp;
            uint off = addr - rt.Address;
            uint x0 = off % rowBytes / (uint)bpp, y0 = off / rowBytes;
            if (target != _renderTarget && OverwrittenSinceRendered(target, addr, TextureBytes(gxmTextureDesc, w, h)))
            {
                continue;
            }
            // memory newer than this surface is newer than the ones rendered before it, which come next
            if (target != _renderTarget && target.WrittenBack && CpuRewroteTexture(target, addr, TextureBytes(gxmTextureDesc, w, h), linear))
            {
                cpuRewritten = target;
                break;
            }
            // the surface being rendered, read where the draw itself renders: those tiles are still on chip, so the
            // texture sees the memory, i.e. the content from the start of the scene (a mid-scene flush stores nothing)
            if (target == _renderTarget && _inScene && SamplesOwnTiles(x0, y0, w, h))
            {
                // a draw that writes only part of the region (the box of its vertices) sees the rest as drawn so far
                rt = (WritesPartOf(x0, y0, w, h) ? MixedSceneStartSource(target) : null) ?? SceneStartSource(target);
            }

            _texSrcAddr = target.Address;
            _texSrcRt = target;
            _texSrcScale = rt.Scale;
            _texSrcReadScale = rt.Scale;
            TexSource sceneStart = rt != target ? TexSource.SceneStart : 0;
            if (linear && ReinterpretRenderTarget(rt, gxmTextureDesc, gamma) is { } alias)
            {
                _texSrc = TexSource.Reinterpret | sceneStart;
                return (alias, ImageLayout.ShaderReadOnlyOptimal);
            }
            if (gxmTextureDesc.TextureType == GxmTextureDesc.TypeLinear && texRow == rowBytes && x0 + w <= rt.Width && y0 + h <= rt.Height
                && RenderTargetMipmapped(rt, gxmTextureDesc, x0, y0, gamma) is { } mipped)
            {
                _texSrc = TexSource.RtMipmapped | sceneStart;
                // above native the chain keeps the target's scale, at or below it is guest size (VulkanRenderer.RtMips.cs)
                _texSrcReadScale = rt.Scale > 1f ? rt.Scale : 1f;
                return (mipped, ImageLayout.ShaderReadOnlyOptimal);
            }
            if (addr != rt.Address || w != rt.Width || h != rt.Height)
            {
                // a tiled texture over whole 32-row tile rows of a surface with its tile-row pitch: those rows of the
                // surface. Table Top Tanks' bloom renders its bright pass, horizontal and vertical blurs into the three
                // 256x128 thirds of one 256x384 F16 surface and samples each third as a tiled texture; read from guest
                // memory instead of the surface, the blurs showed scattered dots and striped blue columns over the table.
                if (gxmTextureDesc.TextureType == GxmTextureDesc.TypeTiled)
                {
                    if (!TiledRowsOfSurface(off, w, h, rt.Stride, rt.Width, rt.Height, bpp, out uint tileY0))
                    {
                        layoutMiss = rt;
                        continue;
                    }

                    _texSrc = TexSource.Region | sceneStart;
                    return (RenderTargetRegion(rt, 0, tileY0, w, h, gxmTextureDesc.Format, gamma), ImageLayout.ShaderReadOnlyOptimal);
                }

                if (!linear || texRow != rowBytes || x0 >= rt.Width)
                {
                    layoutMiss = rt;
                    continue;
                }
                // a power-of-two texture laid over a smaller surface with the same row pitch (Persona 4 Golden's
                // 840x476 scene, stride 1024, sampled as a 1024x1024 texture): the surface fills its top-left corner.
                // When other colour targets lie in the texture's memory too (atlases of several targets), the guest
                // memory is read instead, but only if this surface is written back there: otherwise that memory is
                // stale. Dragon's Crown samples its 960x544 back buffer (pitch 1024) as a 1024x1024 texture that
                // also reaches the second back buffer 3 MB further on; read from memory, every other frame showed
                // old memory (a magenta block) where the post effect copies the frame.
                bool overhang = x0 + w > rt.Width || y0 + h > rt.Height;
                if (overhang && rt.WrittenBack && !OnlyTargetIn(rt, addr, texRow * h))
                {
                    continue;
                }

                _texSrc = TexSource.Region | sceneStart;
                return (RenderTargetRegion(rt, x0, y0, w, h, gxmTextureDesc.Format, gamma), ImageLayout.ShaderReadOnlyOptimal);
            }
            SyncRenderTargetForRead(rt);
            TraceSampledSnapshot(rt);
            ComponentMapping componentMapping = RtSwizzle(rt, gxmTextureDesc.Format);
            if (rt.SampledView.Handle == 0 || !SameSwizzle(rt.SampledSwizzle, componentMapping) || rt.SampledGamma != gamma)
            {
                if (rt.SampledView.Handle != 0)
                {
                    ImageView old = rt.SampledView;
                    BumpTexEpoch(1);
                    DestroyAfterGpu(() => _vk.DestroyImageView(_dev, old, null));
                }
                Format viewFormat = rt.Format is Format.B8G8R8A8Unorm ? Format.R8G8B8A8Unorm : rt.Format;
                if (gamma)
                {
                    viewFormat = Formats.Srgb(viewFormat);
                }

                ComponentMapping viewSw = componentMapping;
                if (!rt.CanView(viewFormat))
                {
                    // a target with a short format list (VITASHARP_RT_FORMAT_LIST): the RGBA reading of a BGRA image is a swizzle
                    if (rt.Format is Format.B8G8R8A8Unorm)
                    {
                        viewSw = Formats.Compose(new ComponentMapping(ComponentSwizzle.B, ComponentSwizzle.G, ComponentSwizzle.R, ComponentSwizzle.A), componentMapping);
                    }

                    viewFormat = gamma && rt.CanView(Formats.Srgb(rt.Format)) ? Formats.Srgb(rt.Format) : rt.Format;
                    if (gamma && viewFormat == rt.Format)
                    {
                        Log.WarnOnce("rt-immutable-gamma-tex", "[afbc] render target without an sRGB view sampled with gamma: read linear (measurement only)");
                    }
                }
                rt.SampledView = CreateView(rt.Image, viewFormat, ImageAspectFlags.ColorBit, 1, 1, false, viewSw, RtViewUsage(rt, viewFormat));
                rt.SampledSwizzle = componentMapping;
                rt.SampledGamma = gamma;
            }
            _texSrc = TexSource.RenderTarget | sceneStart;
            return (rt.SampledView, ImageLayout.General);
        }
        if (layoutMiss != null && _layoutMissNoted.Add((layoutMiss.Address, addr, gxmTextureDesc.TextureType)))
        {
            Log.Warn(RenderTargetLayoutMissNote(addr, w, h, gxmTextureDesc.TextureType, layoutMiss.Address, layoutMiss.Width, layoutMiss.Height, layoutMiss.Stride,
                layoutMiss.WrittenBack));
        }

        _texSrc = TexSource.Memory;
        _texSrcAddr = 0;
        _texSrcScale = 1f;
        _texSrcReadScale = 1f;
        (ImageView, ImageLayout) fromMemory = ResolveMemoryTexture(gxmTextureDesc, addr, w, h, gamma, false);
        if (cpuRewritten != null && _texSrc == TexSource.Memory)
        {
            // a source of its own: the next scene on that surface makes it the newer one again, so the unit is resolved on
            // every use, as one read from a surface is (the unit memo and the kept sets trust Memory for a whole frame)
            _texSrc = TexSource.MemoryOverTarget;
            _texSrcAddr = cpuRewritten.Address;
            _texSrcTex = null;
            _texSrcRt = null;
        }

        return fromMemory;
    }

    /// <summary>
    /// The memory a texture reads inside a colour surface was written (by the CPU, a file read, a DMA copy...) after the
    /// surface was last rendered: that memory holds the newer content, not the surface. Memory is reused: WRC 4 renders
    /// its menus into a 960x544 surface and later loads the car's 1024x1024 livery texture into the same memory; sampling
    /// the stale surface instead drew every car black. Only pages inside the surface count (a texture that overhangs
    /// it may cover other data), and surfaces the renderer writes back are skipped (the writeback dirties their pages).
    /// </summary>
    /// <summary>
    /// Whether a tiled texture <paramref name="offsetBytes"/> into a tiled surface reads whole rows of it, and from which
    /// row. Tiled memory is a row of 32x32-texel tiles after another (<see cref="TextureLayout.Tiled"/>): a texture with
    /// as many tiles per row as the surface, starting at a tile-row boundary, sees the surface's rows from there on
    /// unchanged. Any other offset or width cuts the tiles differently and keeps reading memory.
    /// </summary>
    /// <summary>Textures inside a rendered surface that none of its layouts matched (surface, texture address, type):
    /// each is noted once in the log, which the F8 capture carries.</summary>
    private readonly HashSet<(uint Surface, uint Texture, uint Type)> _layoutMissNoted = [];

    /// <summary>The log line for a texture inside a rendered surface that is read from guest memory because its layout
    /// (type, row pitch, offset) matches no rectangle of the surface: the first thing to check when a post-processing
    /// pass shows scattered or stale texels.</summary>
    internal static string RenderTargetLayoutMissNote(uint texAddr, uint texWidth, uint texHeight, uint texType, uint surfaceAddr, uint surfaceWidth,
        uint surfaceHeight, uint surfaceStride, bool writtenBack) =>
        $"[gpu] texture 0x{texAddr:X8} {texWidth}x{texHeight} ({TextureTypeName(texType)}) lies inside render target 0x{surfaceAddr:X8} " +
        $"{surfaceWidth}x{surfaceHeight} (stride {surfaceStride}) at offset 0x{texAddr - surfaceAddr:X} but matches none of its layouts: read from guest memory " +
        (writtenBack ? "(the surface is written back there)" : "(the surface is not written back: the memory may be stale)");

    private static string TextureTypeName(uint type) => type switch
    {
        GxmTextureDesc.TypeSwizzled => "swizzled",
        GxmTextureDesc.TypeCube => "cube",
        GxmTextureDesc.TypeLinear => "linear",
        GxmTextureDesc.TypeTiled => "tiled",
        GxmTextureDesc.TypeLinearStrided => "linear strided",
        _ => $"type 0x{type:X8}",
    };

    internal static bool TiledRowsOfSurface(uint offsetBytes, uint texWidth, uint texHeight, uint surfaceStride, uint surfaceWidth, uint surfaceHeight,
        int bytesPerPixel, out uint firstRow)
    {
        firstRow = 0;
        uint tilesPerRow = (surfaceStride + 31) / 32;
        if (bytesPerPixel <= 0 || tilesPerRow == 0 || (texWidth + 31) / 32 != tilesPerRow || texWidth > surfaceWidth)
        {
            return false;
        }

        uint tileRowBytes = tilesPerRow * 32 * 32 * (uint)bytesPerPixel;
        if (offsetBytes % tileRowBytes != 0)
        {
            return false;
        }

        uint row = offsetBytes / tileRowBytes * 32;
        if (row >= surfaceHeight || texHeight > surfaceHeight - row)
        {
            return false;
        }

        firstRow = row;
        return true;
    }

    private bool OverwrittenSinceRendered(RenderTarget rt, uint addr, ulong bytes)
    {
        if (!DirtyPages.Enabled || rt.MemStamp == 0)
        {
            return false;
        }

        ulong rtEnd = rt.Address + (ulong)rt.Stride * (uint)Formats.ColorBytesPerPixel(rt.ColorFormat) * rt.Height;
        ulong start = Math.Max(addr, rt.Address), end = Math.Min(addr + bytes, rtEnd);
        // whole pages only, and not the first one: a surface's first and last pages are shared with whatever lies next
        // to it (Uncharted's 720x408 lighting buffer starts at 0x...EC0, under data the game writes every frame), and
        // a write near a page's end also marks the following page (DirtyPages). Such writes say nothing about the
        // surface's own memory; taking them as "overwritten" sampled the stale memory instead of the surface, now and
        // then, depending on when the game's write landed (dark title frames on the phone)
        const ulong Page = 1UL << DirtyPages.PageShift;
        start = (start + Page - 1 & ~(Page - 1)) + Page;
        end &= ~(Page - 1);
        if (end <= start)
        {
            // a surface too small to own a whole page: the whole pages of the texture past the surface's last page (and
            // the one after it) tell instead; the renderer's writebacks of the surface never touch them. 99Vidas (Unity)
            // renders an 8x8 surface (written back) early on and later loads its partner logo, a 128x128 texture, into
            // the same memory; read from the stale surface, the logo was invisible
            start = (rtEnd + Page - 1 & ~(Page - 1)) + Page;
            end = addr + bytes & ~(Page - 1);
            if (end <= start)
            {
                return false;
            }
        }
        else if (rt.WrittenBack)
        {
            return false; // the writeback dirties the surface's pages: CPU writes are not told apart
        }

        SweepDirtyPages();
        if (!DirtyPages.WrittenSince((uint)start, (uint)(end - start), rt.MemStamp))
        {
            return false;
        }

        // the renderer's own writebacks mark the pages too and land when the GPU finishes: a writeback that landed in
        // these pages since the target was rendered makes the CPU's writes impossible to tell apart, so the target's
        // pixels are kept, the same answer whenever the writeback lands (as for a target written back itself, above).
        // Metal Gear Solid HD's 1024x512 bloom atlas and its 360x224 scene share 0x60E0CA00: the scene's writeback
        // landing after the atlas was rendered made the next scene start from memory in some runs and from the atlas
        // in the others (frame 2749 of the 010709 capture differed between replays)
        if (WritebackLandedSince(_recentWritebacks.Entries, start, end, rt.MemStamp))
        {
            return false;
        }

        if (DebugMode.Enabled && _dbgOverlapSeen.Add((addr, rt.Address, int.MinValue)))
        {
            Dbg($"memory at 0x{addr:X8} (texture or transfer source) lies in render target 0x{rt.Address:X8} {rt.Width}x{rt.Height}, but was written after the target was last rendered: the memory is used");
        }

        return true;
    }

    /// <summary>The kinds of planar YUV texture sampled so far (control words without the addresses, and the colour
    /// space profile) and their line: a movie draws with one or two kinds, so a line is made once.</summary>
    private readonly Dictionary<(uint Word0, uint Word1, uint Swizzle, int Profile), string> _movieTextures = new();
    private string? _movieTextureLine;

    /// <summary>For context.txt and report.txt of a capture: a movie in wrong colours is a question of where its chroma
    /// is read and with which matrix.</summary>
    public string? MovieTextureLine => Volatile.Read(ref _movieTextureLine);

    private void NoteMovieTexture(GxmTextureDesc gxmTextureDesc, TexFormatInfo info, uint w, uint h, uint pitch)
    {
        int profile = SceneYuvProfiles.ProfileOf(gxmTextureDesc.Format);
        (uint, uint, uint, int) kind = (gxmTextureDesc.W0, gxmTextureDesc.W1, gxmTextureDesc.Swizzle, profile);
        if (!_movieTextures.TryGetValue(kind, out string? line))
        {
            bool threePlanes = info.Convert == TexConvert.Yuv420P3;
            line = Yuv420Planes.Of(gxmTextureDesc, w, h, pitch, threePlanes).Describe(gxmTextureDesc, w, h, threePlanes, profile);
            _movieTextures.Add(kind, line);
            Log.Info("[gpu] movie texture " + line);
        }

        Volatile.Write(ref _movieTextureLine, line);
    }

    /// <summary>Bytes of a texture's base level (enough to tell which surface memory it reads).</summary>
    private static ulong TextureBytes(GxmTextureDesc gxmTextureDesc, uint w, uint h)
    {
        if (gxmTextureDesc.TextureType == GxmTextureDesc.TypeLinearStrided)
        {
            return (ulong)gxmTextureDesc.StrideBytes * h;
        }

        if (gxmTextureDesc.TextureType == GxmTextureDesc.TypeLinear)
        {
            w = Align(w, 8);
        }

        int bits = Formats.Texture(GxmFormats.BaseOf(gxmTextureDesc.Format)).BitsPerPixel;
        return Math.Max(1, (ulong)w * h * (uint)Math.Max(bits, 1) / 8);
    }

    private readonly List<RenderTarget> _rtCandidates = new();
    private static readonly Comparison<RenderTarget> s_newestSceneFirst = (a, b) => b.LastScene.CompareTo(a.LastScene);

    /// <summary>
    /// Colour targets whose memory contains <paramref name="addr"/>, the most recently rendered first. Memory reused by
    /// several surfaces (a 240x136 target inside a stale 960x544 one, Killzone's quarter-res passes) holds what was
    /// rendered last; in dictionary order a long-unused surface could be picked and its stale content sampled.
    /// </summary>
    private List<RenderTarget> TargetsContaining(uint addr)
    {
        _rtCandidates.Clear();
        if (s_texLookupOld)
        {
            foreach (RenderTarget rt in _renderTargets.Values)
            {
                if (addr >= rt.Address && addr < rt.Address + rt.Stride * (uint)Formats.ColorBytesPerPixel(rt.ColorFormat) * rt.Height)
                {
                    _rtCandidates.Add(rt);
                }
            }
        }
        else
        {
            foreach (ref readonly RtRange r in RtRanges())
            {
                if (addr >= r.Lo && addr < r.Hi)
                {
                    _rtCandidates.Add(r.Rt);
                }
            }
        }

        if (_rtCandidates.Count > 1)
        {
            _rtCandidates.Sort(s_newestSceneFirst);
        }

        return _rtCandidates;
    }

    /// <summary>A texture read from guest memory (cached, re-uploaded when its memory changes). <paramref name="asCube"/>:
    /// a 2D texture uploaded into all six faces of a cube image.</summary>
    private (ImageView, ImageLayout) ResolveMemoryTexture(GxmTextureDesc gxmTextureDesc, uint addr, uint w, uint h, bool gamma, bool asCube)
    {
        // the raw mip counts 0 and 0xF both mean one level, but put a planar YUV texture's chroma in different places
        bool reservedLevel = gxmTextureDesc.TextureType == GxmTextureDesc.TypeLinear && gxmTextureDesc.MipCountRaw == 0
            && GxmFormats.BaseOf(gxmTextureDesc.Format) is TexBase.YUV420P2 or TexBase.YUV420P3;
        var key = new TexKey(addr, gxmTextureDesc.Format, w, h, gxmTextureDesc.TextureType | (asCube ? 1u : 0u) | (reservedLevel ? 2u : 0u), gxmTextureDesc.MipCount | (gxmTextureDesc.LodMin << 8), gxmTextureDesc.TextureType == GxmTextureDesc.TypeLinearStrided ? gxmTextureDesc.StrideBytes : 0, gxmTextureDesc.PaletteAddress, gamma,
            (byte)SceneYuvProfiles.ProfileOf(gxmTextureDesc.Format));
        if (_xferPendingDst.Count > 0)
        {
            // VITASHARP_TRANSFER_DEFER: the transfer's result as the GPU produced it in command order, when it did
            if (TransferImageFor(gxmTextureDesc, addr, w, h, gamma, asCube) is { } transferView)
            {
                _texSrc = TexSource.Transfer;
                return (transferView, ImageLayout.General);
            }

            WaitPendingTransferInto(addr, Math.Max(w * h * 4, 1));
        }

        _textures.TryGetValue(key, out Texture? tex);
        _texSrcTex = tex;
        if (tex?.AstcPending is { } pendingLevels && AstcTranscoder.Settled(pendingLevels) && TakeAstcRefineBudget(tex.DataSize))
        {
            // the background ASTC encodes of its placeholder levels are done: upload the texture again, now from
            // the transcoder's memory cache
            tex.AstcPending = null;
            tex.AstcRefine = true;
            tex.ForceCheck = true;
            tex.CheckedFrame = -1;
            _texAstcRefines++;
        }
        if (s_traceTexAddr != 0 && addr - s_traceTexAddr < 0x100000)
        {
            Log.Info($"[trace-tex] t={System.Diagnostics.Stopwatch.GetTimestamp() / (System.Diagnostics.Stopwatch.Frequency / 10000) / 10.0:F1}ms resolve 0x{addr:X8} {w}x{h} frame {FrameCount} cached={tex != null} checked={tex?.CheckedFrame == FrameCount} hash {System.IO.Hashing.XxHash32.HashToUInt32(GuestMemory.ReadSpan(addr, (int)Math.Min(w * 4, 4096u))):X8}");
        }

        if (TracingThisFrame)
        {
            TraceTexture(key, gxmTextureDesc, Formats.Texture(GxmFormats.BaseOf(gxmTextureDesc.Format)), w, h);
        }

        if (tex != null && tex.CheckedFrame == FrameCount && tex.SpaceId == SpaceIdOf(addr))
        {
            tex.LastUsedFrame = FrameCount;
            return (tex.View, ImageLayout.ShaderReadOnlyOptimal);
        }
        ProfMark(ProfPhase.TexMemLookup); // everything up to here: the unit's lookups

        TexFormatInfo info = Formats.Texture(GxmFormats.BaseOf(gxmTextureDesc.Format));
        bool cube = asCube || gxmTextureDesc.TextureType is GxmTextureDesc.TypeCube or GxmTextureDesc.TypeCubeArbitrary;
        uint faces = cube ? 6u : 1u;
        uint mips = Math.Min(gxmTextureDesc.MipCount, (uint)BitOperations.Log2(Math.Max(w, h)) + 1);
        // as a cube, every face reads the same memory
        TexLayout layout = asCube ? ComputeLayout(gxmTextureDesc, info, w, h, mips, 1) with
        {
            FaceStride = 0
        } : ComputeLayout(gxmTextureDesc, info, w, h, mips, faces);
        if (cube && !asCube)
        {
            // the F8 log's cube layout (one line per kind of cube): what a face-swap or black-face report needs
            Log.InfoOnce($"texcube{gxmTextureDesc.TextureType:X}-{w}x{h}-{gxmTextureDesc.Format:X}-{gxmTextureDesc.MipCountRaw}", $"[gpu] cube texture 0x{addr:X8} {w}x{h} fmt 0x{gxmTextureDesc.Format:X8} type 0x{gxmTextureDesc.TextureType:X8}: raw mip count 0x{gxmTextureDesc.MipCountRaw:X} ({mips} levels), faces {layout.FaceStride} bytes apart, {layout.TotalBytes} bytes in all");
        }

        if (asCube)
        {
            Log.WarnOnce($"tex2dcube{addr:X8}", $"[gpu] 2D texture 0x{addr:X8} {w}x{h} fmt 0x{gxmTextureDesc.Format:X8} is sampled as a cube map: its image is used for all six faces");
        }

        if (info.Convert is TexConvert.Yuv420P2 or TexConvert.Yuv420P3)
        {
            NoteMovieTexture(gxmTextureDesc, info, w, h, layout.Levels[0].RowPitch);
        }

        uint total = layout.TotalBytes;
        // LOD min (texture streaming): levels below it are not resident, so the texture is uploaded from that level on
        uint lodMin = Math.Min(gxmTextureDesc.LodMin, mips - 1);
        uint baseW = Math.Max(w >> (int)lodMin, 1), baseH = Math.Max(h >> (int)lodMin, 1);
        uint residentOffset = layout.Levels[(int)lodMin].Offset;
        if (total == 0 || total > 64u << 20)
        {
            Log.WarnOnce($"texsize{gxmTextureDesc.Format:X}{w}{h}", $"[gpu] texture 0x{addr:X8} {w}x{h} fmt 0x{gxmTextureDesc.Format:X8} type 0x{gxmTextureDesc.TextureType:X8}: bad size {total}");
            return (default, default);
        }

        // only memory that may have been written since the texture was last validated is hashed again
        bool paletted = info.Convert is TexConvert.Palette4 or TexConvert.Palette8 && gxmTextureDesc.PaletteAddress != 0;
        uint paletteBytes = info.Convert == TexConvert.Palette4 ? 64u : 1024u;
        SweepDirtyPages();
        _texChecks++;
        int spaceId = SpaceIdOf(addr);
        bool written = tex == null || tex.ForceCheck || tex.SpaceId != spaceId
            || DirtyPages.WrittenSince(addr + residentOffset, total - residentOffset, tex.Stamp)
            || (paletted && DirtyPages.WrittenSince(gxmTextureDesc.PaletteAddress, paletteBytes, tex.Stamp));
        ProfMark(ProfPhase.TexMemCheck); // the layout and the dirty-page check
        if (!written && !DirtyPages.Verify)
        {
            _texSkipped++;
            tex!.CheckedFrame = FrameCount;
            tex.LastUsedFrame = FrameCount;
            return (tex.View, ImageLayout.ShaderReadOnlyOptimal);
        }
        long h0 = System.Diagnostics.Stopwatch.GetTimestamp();
        ReadOnlySpan<byte> src = GuestMemory.ReadSpan(addr + residentOffset, (int)(total - residentOffset));
        ulong hash = System.IO.Hashing.XxHash3.HashToUInt64(src);
        if (paletted)
        {
            hash ^= System.IO.Hashing.XxHash3.HashToUInt64(GuestMemory.ReadSpan(gxmTextureDesc.PaletteAddress, (int)paletteBytes)) * 31;
        }

        _texHashTicks += System.Diagnostics.Stopwatch.GetTimestamp() - h0;
        _texHashed++;
        _texHashedBytes += src.Length;
        TextureCheckReason checkReason = default;
        if (TextureChecks is { } checks)
        {
            uint stamp = tex?.Stamp ?? 0;
            DirtyPages.Writes writes = DirtyPages.Describe(addr + residentOffset, total - residentOffset, stamp);
            DirtyPages.Writes paletteWrites = paletted ? DirtyPages.Describe(gxmTextureDesc.PaletteAddress, paletteBytes, stamp) : default;
            checkReason = TextureCheckStats.Classify(tex != null, tex?.ForceCheck == true, tex != null && tex.SpaceId != spaceId, in writes, in paletteWrites);
            checks.Hashed(checkReason, src.Length, in writes);
        }

        if (tex != null && !written && tex.Hash != hash && _texMissed++ < 50)
        {
            Log.Warn($"[gpu] texdirty verify: texture 0x{addr:X8} {w}x{h} fmt 0x{gxmTextureDesc.Format:X8} changed without a dirty page (frame {FrameCount})");
        }

        if (tex != null && tex.Hash == hash && !tex.AstcRefine)
        {
            tex.CheckedFrame = FrameCount;
            tex.LastUsedFrame = FrameCount;
            tex.Stamp = DirtyPages.Epoch;
            tex.ForceCheck = false;
            tex.SpaceId = spaceId;
            return (tex.View, ImageLayout.ShaderReadOnlyOptimal);
        }

        // GPUs without BC support (most Android devices): transcoded to ASTC 4x4 where the GPU samples ASTC
        // (AstcTranscoder), else decoded on the CPU into RGBA8; PVRTC (always decoded on the CPU) likewise on such GPUs
        // (desktop GPUs keep their RGBA8 PVRTC, as before)
        TexBase baseFormat = GxmFormats.BaseOf(gxmTextureDesc.Format);
        TexFormatInfo sourceInfo = info;
        AstcChannels? astc = null;
        if (!_core.TextureCompressionBC && ((info.Compressed && info.Convert == TexConvert.None) || info.Convert == TexConvert.Pvrtc))
        {
            astc = AstcUsable ? AstcTranscoder.ChannelsFor(baseFormat, gamma) : null;
            if (astc != null)
            {
                info = info with
                {
                    Format = AstcTranscoder.FormatFor(gamma),
                    Convert = info.Convert == TexConvert.Pvrtc ? TexConvert.AstcFromPvrtc : TexConvert.AstcFromBc
                };
            }
            else if (info.Convert == TexConvert.None)
            {
                info = info with
                {
                    Format = BcSoftware.FormatFor(baseFormat),
                    Convert = TexConvert.BcSoftware
                };
            }
        }

        // the provisional mode (default): levels whose ASTC encode is not ready are encoded by the transcoder threads
        // while the texture shows the same data uncompressed (the RGBA8 path above), so the GPU thread never waits for
        // an encode; contents the content cache already holds need no upload, so no probe either
        ulong[]? provisional = null;
        long provisionalBytes = 0;
        if (astc != null && AstcTranscoder.Mode == AstcMode.Provisional
            && !(s_contentCacheOn && hash != 0 && !(tex?.AstcRefine ?? false) && _contentCache.ContainsKey(ContentKeyOf(key, hash))))
        {
            provisionalBytes = ProvisionalBytesOf(layout, lodMin, mips, faces);
            provisional = ProbeAstcLevels(gxmTextureDesc, info, layout, mips, faces, lodMin, provisionalBytes);
            if (provisional != null)
            {
                astc = null;
                info = sourceInfo.Convert == TexConvert.None
                    ? sourceInfo with
                    {
                        Format = BcSoftware.FormatFor(baseFormat),
                        Convert = TexConvert.BcSoftware
                    }
                    : sourceInfo;
            }
        }

        Format format = info.Format;
        // texture gamma: the colour channels are sRGB-encoded and must be linearised when sampled
        if (gamma && Formats.Srgb(format) is var srgb && srgb != format && _core.SupportsSampled(srgb))
        {
            format = srgb;
        }

        Log.WarnOnce($"texfmtinfo{gxmTextureDesc.Format:X}{gxmTextureDesc.TextureType:X}", $"[gpu] texture format 0x{gxmTextureDesc.Format:X8} ({GxmFormats.BaseOf(gxmTextureDesc.Format)}) type 0x{gxmTextureDesc.TextureType:X8} first seen {w}x{h} mips {mips}");
        if (!_core.SupportsSampled(format))
        {
            Log.WarnOnce($"texfmt{format}", $"Texture format {format} not supported for sampling");
            return (default, default);
        }

        ComponentMapping texSwizzle = Formats.TextureSwizzle(gxmTextureDesc.Format);
        // BC4/BC5 as ASTC luminance(+alpha): the channels come from L (and A)
        if (astc is { } ch)
        {
            texSwizzle = AstcTranscoder.Compose(texSwizzle, ch);
        }

        (Image, ImageView, ImageMemoryPool.Allocation) NewTextureImage() =>
            CreateImage(MemCat.Texture, baseW, baseH, format, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit, ImageAspectFlags.ColorBit,
                mips - lodMin, faces, cube: cube, swizzle: texSwizzle);
        // a decoder output read with the size of the picture before the newest: the GPU would have read that picture,
        // before the CPU decoded the next one over it (Gpu/DecoderOutputs.cs). Checked again on its next use.
        DecoderOutputs.Picture? earlier = VitaSharp.Core.Gpu.DecoderOutputs.EarlierFor(addr, w, h);
        // contents this texture (or another one with the same key layout) had before: take that image back, no upload
        bool fromCache = false;
        if (s_contentCacheOn && earlier == null && hash != 0 && !(tex?.AstcRefine ?? false))
        {
            // what the current image holds (a forced re-check does not change that); a provisional image is never kept
            ulong oldHash = tex is { ProvisionalBytes: 0 } ? tex.Hash : 0;
            if (tex != null && oldHash == 0)
            {
                ForgetProvisional(tex);
            }

            if (TakeCachedContent(key, hash) is { } cached)
            {
                if (tex == null)
                {
                    EvictOverlappingTextures(addr, total);
                    tex = new Texture();
                    _textures[key] = tex;
                    _texSrcTex = tex;
                    _fNewTextures++;
                }
                else
                {
                    KeepContent(key, oldHash, tex.Image, tex.View, tex.Mem, total, tex.SpaceId);
                }

                (tex.Image, tex.View, tex.Mem) = cached;
                tex.ImageFormat = format; // the kept images are never provisional: the final format of this key
                tex.AstcPending = null;
                tex.Changes++;
                fromCache = true;
                BumpTexEpoch(0); // the texture's view changed
            }
            else if (tex != null && tex.Changes > 0 && oldHash != 0 && total <= ContentCacheMaxTexture)
            {
                // a texture whose contents keep changing: its current image is kept for that content, the new content
                // goes into a new image
                KeepContent(key, oldHash, tex.Image, tex.View, tex.Mem, total, tex.SpaceId);
                (tex.Image, tex.View, tex.Mem) = NewTextureImage();
                tex.ImageFormat = format;
                tex.Changes++;
                BumpTexEpoch(0);
            }
            else if (tex != null)
            {
                tex.Changes++;
            }
        }
        if (tex == null)
        {
            // textures of memory that now holds this one are stale: drop those unused for a while (streaming games
            // reuse memory for textures of other sizes/formats, whose cache entries otherwise stayed forever)
            EvictOverlappingTextures(addr, total);
            tex = new Texture();
            (tex.Image, tex.View, tex.Mem) = NewTextureImage();
            tex.ImageFormat = format;
            _textures[key] = tex;
            _texSrcTex = tex;
            _fNewTextures++;
            if (DebugMode.Enabled)
            {
                DbgTextureFormat(gxmTextureDesc, w, h);
            }
        }
        if (!fromCache)
        {
            // provisional RGBA8 <-> ASTC: another image; then this upload's provisional memory is counted
            if (ReleaseImageOfOtherFormat(tex, format))
            {
                (tex.Image, tex.View, tex.Mem) = NewTextureImage();
                BumpTexEpoch(0); // the texture's view changed
            }

            if (provisional != null)
            {
                ForgetProvisional(tex);
                tex.ProvisionalBytes = provisionalBytes;
                _astcProvisionalBytes += provisionalBytes;
                _texAstcProvisional++;
                Interlocked.Add(ref FrameLedger.AstcProvisionalLevels, provisional.Length);
                Volatile.Write(ref FrameLedger.AstcProvisionalBytesNow, _astcProvisionalBytes);
            }
            else
            {
                ForgetProvisional(tex);
            }
        }

        tex.Hash = hash;
        tex.Stamp = DirtyPages.Epoch;
        tex.ForceCheck = false;
        tex.SpaceId = spaceId;
        tex.AstcRefine = false;
        TextureChecks?.Changed(checkReason, fromCache);
        _texUploads++;
        tex.CheckedFrame = FrameCount;
        tex.LastUsedFrame = FrameCount;
        tex.DataStart = addr;
        tex.DataSize = total;
        if (fromCache)
        {
            _texContentHits++;
            _texUploads--; // counted above, nothing was uploaded
            ProfMark(ProfPhase.TexMemHash);
            return (tex.View, ImageLayout.ShaderReadOnlyOptimal);
        }
        if (earlier != null)
        {
            tex.Hash = 0;
            tex.ForceCheck = true;
            if (s_traceTexAddr != 0 && addr == s_traceTexAddr)
            {
                Log.Info($"[trace-tex] 0x{addr:X8} {w}x{h} read from decoder picture {earlier.Seq}");
            }
        }
        try
        {
            using TextureDecoder.SourceScope source = earlier != null ? TextureDecoder.UseSource(addr, earlier.Data) : default;
            long u0 = System.Diagnostics.Stopwatch.GetTimestamp();
            ProfMark(ProfPhase.TexMemHash); // hashing the changed memory, a new image
            AstcTranscoder.BeginPlaceholders();
            try
            {
                UploadTexture(tex, gxmTextureDesc, info, layout, w, h, mips, faces, format, lodMin);
            }
            finally
            {
                ulong[]? placeholders = AstcTranscoder.EndPlaceholders();
                tex.AstcPending = provisional ?? placeholders;
            }

            ProfMark(ProfPhase.TexMemUpload);
            _texUploadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - u0;
            _uploadedContents ??= new HashSet<ulong>(MaxUploadedContents);
            if (_uploadedContents.Count >= MaxUploadedContents)
            {
                _uploadedContents.Clear();
            }

            if (!_uploadedContents.Add(hash ^ (ulong)gxmTextureDesc.Format * 0x9E3779B97F4A7C15UL ^ ((ulong)w << 48) ^ ((ulong)h << 32)))
            {
                _texUploadRepeats++;
            }
        }
        catch (VkOutOfMemoryException)
        {
            // no upload buffer: the image keeps its old content, so the texture must be checked again
            tex.Hash = 0;
            tex.ForceCheck = true;
            tex.CheckedFrame = -1;
            throw;
        }
        if (_options.InspectTextures)
        {
            InspectUploadedTextureBudgeted(gxmTextureDesc, info, w, h, hash, addr + residentOffset, (int)(total - residentOffset), !paletted);
        }
        else if (DebugMode.Enabled && _inspectBudget-- > 0)
        {
            InspectUploadedTexture(gxmTextureDesc, info, w, h);
        }

        return (tex.View, ImageLayout.ShaderReadOnlyOptimal);
    }

    /// <summary>
    /// The texture as seen from its first sampled level (min(LOD min, last level)): a descriptor whose base level is
    /// that level's data, with the remaining mips and no LOD min. Null when the format has no simple level layout.
    /// </summary>
    private static GxmTextureDesc? BaseLevelView(GxmTextureDesc gxmTextureDesc)
    {
        TexFormatInfo info = Formats.Texture(GxmFormats.BaseOf(gxmTextureDesc.Format));
        if (info.Convert is TexConvert.Yuv420P2 or TexConvert.Yuv420P3 or TexConvert.Yuv422)
        {
            return null;
        }

        uint w = gxmTextureDesc.Width, h = gxmTextureDesc.Height;
        uint mips = Math.Min(gxmTextureDesc.MipCount, (uint)BitOperations.Log2(Math.Max(w, h)) + 1);
        uint level = Math.Min(gxmTextureDesc.LodMin, mips - 1);
        if (level == 0)
        {
            return null;
        }

        TexLayout levelLayout = ComputeLayout(gxmTextureDesc, info, w, h, mips, 1);
        MipLayout mipLayout = levelLayout.Levels[(int)level];
        bool pow2 = gxmTextureDesc.TextureType is GxmTextureDesc.TypeSwizzled or GxmTextureDesc.TypeCube;
        uint w1 = pow2
            ? (gxmTextureDesc.W1 & ~0x000F000Fu) | ((uint)BitOperations.Log2(mipLayout.Width) << 16) | (uint)BitOperations.Log2(mipLayout.Height)
            : (gxmTextureDesc.W1 & ~0x00FFFFFFu) | ((mipLayout.Width - 1) << 12) | (mipLayout.Height - 1);
        uint w0 = (gxmTextureDesc.W0 & ~(0xFu << 17)) | ((mips - level - 1) << 17);
        uint w2 = (gxmTextureDesc.DataAddress + mipLayout.Offset) & ~3u;   // the low two bits are LOD min bits 2-3
        uint w3 = gxmTextureDesc.W3 & ~(3u << 26);                  // LOD min bits 0-1
        return new GxmTextureDesc(w0, w1, w2, w3);
    }

    /// <summary>
    /// Swizzle for sampling a rendered surface. 8888 surfaces keep memory byte order, so the texture swizzle applies;
    /// other surfaces are stored with logical channels (packed formats may have been widened), so they read as-is.
    /// </summary>
    /// <summary>Field comparison (ComponentMapping.Equals(object) boxes both values on every texture lookup).</summary>
    private static bool SameSwizzle(in ComponentMapping a, in ComponentMapping b) => a.R == b.R && a.G == b.G && a.B == b.B && a.A == b.A;

    private static ComponentMapping RtSwizzle(RenderTarget rt, uint texFormat) => RtSwizzle(rt.Format, rt.ColorFormat, texFormat);

    /// <summary><see cref="RtSwizzle(RenderTarget, uint)"/> for pixels that came from a surface of host format
    /// <paramref name="hostFormat"/> and guest colour format <paramref name="colorFormat"/>.</summary>
    internal static ComponentMapping RtSwizzle(Format hostFormat, uint colorFormat, uint texFormat)
    {
        // a one-component surface lives in a one-channel host image that holds the stored component in red
        // (GxmColorSurface: U8_R red, U8_A alpha, *_G green), which is the R a one-component texture format reads: its
        // swizzle (1RRR luminance, R000 alpha, ...) applies to the image as it does to memory. Read with the identity,
        // (R,0,0,1): ModNation Racers: Road Trip's per-piece light maps (U8_R sampled as 1RRR) lost green and blue and
        // its shadow mask (U8_A sampled as R000) gave alpha 1 everywhere, a fully shadowed, dark track.
        if (OneChannelHostFormat(hostFormat) && GxmFormats.TextureComponentCount(texFormat & ~GxmFormats.TextureSwizzleMask) == 1)
        {
            return Formats.TextureSwizzle(texFormat);
        }
        // a two-component surface with the default SWIZZLE2_GR (vita-headers gxm.h: names from the most significant
        // component, so red is the first component in memory and green the second) lives in a two-channel host image
        // holding red then green, the R and G a two-component texture format reads: its SWIZZLE2 (00GR, GRRR, RGGG,
        // GRGR, 00RG) applies to the image as it does to memory. Read with the identity, (R,G,0,1) whatever the swizzle.
        if (TwoChannelHostFormat(hostFormat) && (colorFormat & GxmColorSurface.SwizzleMask) == 0
            && GxmFormats.TextureComponentCount(texFormat & ~GxmFormats.TextureSwizzleMask) == 2)
        {
            return Formats.TextureSwizzle(texFormat);
        }

        // a U4U4U4U4 surface holds logical components: seen in memory order first, then in the texture's own order
        if (Formats.IsFourBitSurface(colorFormat) && GxmFormats.BaseOf(texFormat) == TexBase.U4U4U4U4)
        {
            return Formats.Compose(Formats.FourBitMemoryOrder(colorFormat), Formats.TextureSwizzle(texFormat));
        }

        // the same for the U5U6U5 and U1U5U5U5 orders R5G6B5 and A1R5G5B5 do not hold
        if (Formats.IsReorderedFiveBitSurface(colorFormat) && Formats.FiveBitMemoryOrder(colorFormat, texFormat) is { } fiveBitOrder)
        {
            return Formats.Compose(fiveBitOrder, Formats.TextureSwizzle(texFormat));
        }

        bool is8888 = hostFormat is Format.R8G8B8A8Unorm or Format.B8G8R8A8Unorm && (colorFormat & 0xF1800000) == 0;
        if (!is8888 || GxmFormats.BaseOf(texFormat) != TexBase.U8U8U8U8)
        {
            return default;
        }
        // the texture swizzle is defined on memory; RGBA/BGRA surfaces hold logical components, seen here in memory
        // order first (Gal Gunvolt renders its playfield into RGBA surfaces, samples them as RGBA textures and alpha
        // tests .w: read reversed, the alpha test discarded the whole background)
        ComponentMapping tex = Formats.TextureSwizzle(texFormat);
        return Formats.LogicalOrderSwizzle(colorFormat) != 0 ? Formats.Compose(Formats.SurfaceMemoryOrder(colorFormat), tex) : tex;
    }

    /// <summary>Host formats with a single (red) channel: what one-component colour surfaces render into.</summary>
    private static bool OneChannelHostFormat(Format format) => format is Format.R8Unorm or Format.R8SNorm or Format.R8Uint or Format.R8Sint
        or Format.R16Unorm or Format.R16SNorm or Format.R16Uint or Format.R16Sint or Format.R16Sfloat
        or Format.R32Uint or Format.R32Sint or Format.R32Sfloat;

    /// <summary>Host formats with red and green only: what two-component colour surfaces render into.</summary>
    private static bool TwoChannelHostFormat(Format format) => format is Format.R8G8Unorm or Format.R8G8SNorm or Format.R8G8Uint or Format.R8G8Sint
        or Format.R16G16Unorm or Format.R16G16SNorm or Format.R16G16Uint or Format.R16G16Sint or Format.R16G16Sfloat
        or Format.R32G32Uint or Format.R32G32Sint or Format.R32G32Sfloat;

    private sealed class RtRegion
    {
        public Image Image;
        public ImageView View;
        public ImageMemoryPool.Allocation Mem;
        public long Version = -1;
        public long LastUsedFrame;
    }

    private readonly Dictionary<(RenderTarget, uint, uint, uint, uint, uint, bool), RtRegion> _rtRegions = new();    private static readonly bool s_regionCopySkip = Environment.GetEnvironmentVariable(EnvVars.RegionCopySkip) == "1";
    /// <summary>Region copies whose source is the scene's own colour surface / another surface (PERF gpu).</summary>
    private long _statRegionOwn, _statRegionOther;

    /// <summary>VITASHARP_REGION_COPY_REUSE=0 copies a region again after every change of its surface (A/B).</summary>
    private static readonly bool s_regionCopyReuse = Environment.GetEnvironmentVariable(EnvVars.RegionCopyReuse)?.Trim() != "0";
    private long _statRegionReused;

    /// <summary>A draw into <paramref name="rt"/> was recorded (its <see cref="RenderTarget.Version"/> already bumped):
    /// logs the rectangle it can write, its region clip and viewport (<see cref="SetDrawArea"/>) grown by a margin for
    /// wide points and lines. A draw without such bounds is not logged, so no region copy outlives it.</summary>
    private void LogDraw(RenderTarget rt)
    {
        if (_drawMinX <= 0 && _drawMinY <= 0 && _drawMaxX == int.MaxValue && _drawMaxY == int.MaxValue)
        {
            return;
        }

        const int Margin = 4;
        rt.DrawLog[rt.DrawLogNext] = (rt.Version, _drawMinX - Margin, _drawMinY - Margin,
            _drawMaxX >= int.MaxValue - Margin ? int.MaxValue : _drawMaxX + Margin, _drawMaxY >= int.MaxValue - Margin ? int.MaxValue : _drawMaxY + Margin);
        rt.DrawLogNext = (rt.DrawLogNext + 1) % rt.DrawLog.Length;
    }

    /// <summary>A version bump that changes no pixel (a rendering begun with the colour loaded): logged with an empty
    /// rectangle, so a mid-scene break between two draws does not invalidate the region copies.</summary>
    private static void LogUnchanged(RenderTarget rt)
    {
        rt.DrawLog[rt.DrawLogNext] = (rt.Version, 0, 0, -1, -1);
        rt.DrawLogNext = (rt.DrawLogNext + 1) % rt.DrawLog.Length;
    }

    /// <summary>Every change of <paramref name="rt"/> after version <paramref name="since"/> was a logged draw outside
    /// the rectangle (guest pixels). Any other change (clear, upload, resolve, programmable-blending pass, a draw
    /// without bounds) bumps the version without a log entry, so the counts differ and the region is copied again.</summary>
    private static bool RegionUntouchedSince(RenderTarget rt, long since, uint x, uint y, uint w, uint h)
    {
        long changes = rt.Version - since;
        if (changes <= 0 || changes > rt.DrawLog.Length)
        {
            return false;
        }

        long x1 = (long)x + w - 1, y1 = (long)y + h - 1;
        int logged = 0;
        foreach ((long V, int X0, int Y0, int X1, int Y1) e in rt.DrawLog)
        {
            if (e.V <= since || e.V > rt.Version)
            {
                continue;
            }

            if (e.X0 <= x1 && e.X1 >= x && e.Y0 <= y1 && e.Y1 >= y)
            {
                return false;
            }

            logged++;
        }
        return logged == changes;
    }
    /// <summary>True when <paramref name="rt"/> is the only colour target whose memory intersects [addr, addr + bytes).</summary>
    private bool OnlyTargetIn(RenderTarget rt, uint addr, uint bytes)
    {
        ulong end = (ulong)addr + bytes;
        foreach (RenderTarget other in _renderTargets.Values)
        {
            if (other == rt)
            {
                continue;
            }

            ulong oStart = other.Address, oEnd = oStart + (ulong)other.Stride * (uint)Formats.ColorBytesPerPixel(other.ColorFormat) * other.Height;
            if (oStart < end && addr < oEnd)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Copies a sub-rectangle of a render target into its own image (textures that point inside a surface).
    /// The part of a texture that extends past the surface's right or bottom edge reads as transparent black.</summary>
    private ImageView RenderTargetRegion(RenderTarget rt, uint x, uint y, uint w, uint h, uint texFormat, bool gamma)
    {
        (RenderTarget rt, uint x, uint y, uint w, uint h, uint texFormat, bool gamma) key = (rt, x, y, w, h, texFormat, gamma);
        if (!_rtRegions.TryGetValue(key, out RtRegion? r))
        {
            r = new RtRegion();
            Format viewFormat = rt.Format is Format.B8G8R8A8Unorm ? Format.R8G8B8A8Unorm : rt.Format;
            if (gamma)
            {
                viewFormat = Formats.Srgb(viewFormat);
            }
            // at the target's internal resolution (VulkanRenderer.ResScale.cs)
            (r.Image, r.View, r.Mem) = CreateImage(MemCat.Region, ScaleDim(w, rt.Scale), ScaleDim(h, rt.Scale), rt.Format, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit, ImageAspectFlags.ColorBit,
                mutable: true);
            _vk.DestroyImageView(_dev, r.View, null);
            r.View = CreateView(r.Image, viewFormat, ImageAspectFlags.ColorBit, 1, 1, false, RtSwizzle(rt, texFormat));
            _rtRegions[key] = r;
            BeginFrameIfNeeded();
            using OutsideScope clearOutside = BeginOutside(r.View);
            Barrier(r.Image, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit, 0, AccessFlags.TransferWriteBit);
            var clear = new ClearColorValue(0f, 0f, 0f, 0f);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            _vk.CmdClearColorImage(Cmd, r.Image, ImageLayout.TransferDstOptimal, in clear, 1, in range);
            Barrier(r.Image, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
        }
        r.LastUsedFrame = FrameCount;
        if (r.Version == rt.Version)
        {
            return r.View;
        }
        // only draws elsewhere in the surface since the copy (an atlas of post-processing passes, each drawing into its
        // own part and reading another): the copy is still current
        if (r.Version >= 0 && s_regionCopyReuse && RegionUntouchedSince(rt, r.Version, x, y, w, h))
        {
            r.Version = rt.Version;
            _statRegionReused++;
            return r.View;
        }
        // VITASHARP_REGION_COPY_SKIP=1 (measurement only, wrong picture): an existing region is not refreshed, to bound what
        // the copies cost on a tiler
        if (s_regionCopySkip && r.Version >= 0)
        {
            return r.View;
        }

        if (rt == _renderTarget)
        {
            _statRegionOwn++;
        }
        else
        {
            _statRegionOther++;
        }

        r.Version = rt.Version;
        // another surface's region is copied before the open rendering; a region of the scene's own surface too when
        // the rendering has not drawn there, else it ends the rendering
        using OutsideScope outside = BeginOutside(r.View, rt, readRect: (x, y, Math.Min(w, rt.Width - x), Math.Min(h, rt.Height - y)));
        rt.Dirty = true;
        SyncRenderTargetForRead(rt);
        Barrier(r.Image, ImageLayout.ShaderReadOnlyOptimal, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, PipelineStageFlags.TransferBit, AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit);
        uint sx = x, sy = y, sw = w, sh = h;
        if (rt.Scale != 1f)
        {
            sx = Math.Min((uint)MathF.Round(x * rt.Scale), rt.ImgW);
            sy = Math.Min((uint)MathF.Round(y * rt.Scale), rt.ImgH);
            sw = ScaleDim(w, rt.Scale);
            sh = ScaleDim(h, rt.Scale);
        }
        var copy = new ImageCopy
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            SrcOffset = new Offset3D((int)sx, (int)sy, 0),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            Extent = new Extent3D(Math.Min(sw, rt.ImgW - sx), Math.Min(sh, rt.ImgH - sy), 1),
        };
        DevStampOp();
        CostCopy(copy.Extent, rt.Format);
        _vk.CmdCopyImage(Cmd, rt.Image, ImageLayout.General, r.Image, ImageLayout.TransferDstOptimal, 1, in copy);
        Barrier(r.Image, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
        return r.View;
    }

    private sealed class RtAlias
    {
        public Image Image;
        public ImageView View;
        public ImageMemoryPool.Allocation Mem;
        public RenderTarget? Source;
        public long Version = -1;
        public long LastUsedFrame;
        public uint W, H;
    }

    private readonly Dictionary<(uint Addr, uint Format, uint W, uint H, uint Row, bool Gamma), RtAlias> _rtAliases = new();

    /// <summary>
    /// A linear texture that reads a render target's memory with a different texel size, e.g. Uncharted's 720x408
    /// F32F32 G-buffer (each pixel = packed RGBA8 albedo + S8x4 normal, written as raw bits) sampled as two
    /// 1440x408 textures: U8U8U8U8 at the surface address and S8S8S8S8 at +4. The bytes are taken from the CDRAM
    /// mirror (render target copied in guest layout) and copied into an image of the texture's format, which
    /// reinterprets them exactly like the hardware does. Null when this is not such a case.
    /// </summary>
    private ImageView? ReinterpretRenderTarget(RenderTarget rt, GxmTextureDesc gxmTextureDesc, bool gamma)
    {
        int rtBpp = Formats.ColorBytesPerPixel(rt.ColorFormat);
        TexFormatInfo info = Formats.Texture(GxmFormats.BaseOf(gxmTextureDesc.Format));
        if (info.Compressed || info.Convert != TexConvert.None || info.BitsPerPixel < 8 || info.BitsPerPixel % 8 != 0)
        {
            return null;
        }

        uint texBpp = (uint)info.BitsPerPixel / 8;
        if (texBpp == rtBpp)
        {
            return null;
        }

        uint addr = gxmTextureDesc.DataAddress, w = gxmTextureDesc.Width, h = gxmTextureDesc.Height;
        uint texRow = gxmTextureDesc.TextureType == GxmTextureDesc.TypeLinearStrided ? gxmTextureDesc.StrideBytes : Align(w, 8) * texBpp;
        if (addr < GuestMemory.CdramStart || texRow % texBpp != 0 || (addr - GuestMemory.CdramStart) % Math.Max(texBpp, 4) != 0)
        {
            return null;
        }

        if ((ulong)addr + (ulong)texRow * (h - 1) + w * texBpp > GuestMemory.CdramEnd)
        {
            return null;
        }

        Format format = info.Format;
        if (gamma && Formats.Srgb(format) is var srgb && srgb != format && _core.SupportsSampled(srgb))
        {
            format = srgb;
        }

        if (!_core.SupportsSampled(format))
        {
            return null;
        }

        EnsureMirror();
        // a scaled target is reinterpreted at its internal resolution: its image goes into the mirror with packed
        // scaled rows and the texture reads the matching scaled rectangle (VulkanRenderer.ResScale.cs)
        ReinterpretGeo? geo = ScaledReinterpretGeometry(rt, addr, w, h, texRow, (uint)rtBpp, texBpp);
        // above native the scaled rows are in the target's own buffer, else in the mirror
        Silk.NET.Vulkan.Buffer src = _mirror;
        if (geo is { Own: true } && ImageHoldsGuestBytes(rt) && ScaledRowsOf(rt) is { Handle: not 0 } own)
        {
            src = own;
        }
        else if (geo is { Own: true })
        {
            geo = null;
        }

        if (geo is null ? !MirrorRenderTarget(rt) : !geo.Value.Own && !MirrorRenderTargetScaled(rt))
        {
            return null;
        }

        uint aw = geo?.W ?? w, ah = geo?.H ?? h;
        // the trace's texture source: through the native mirror the target is read at guest size
        _texSrcReadScale = geo != null ? rt.Scale : 1f;

        (uint addr, uint Format, uint w, uint h, uint texRow, bool gamma) key = (addr, gxmTextureDesc.Format, w, h, texRow, gamma);
        if (_rtAliases.TryGetValue(key, out RtAlias? stale) && (stale.W != aw || stale.H != ah))
        {
            _rtAliases.Remove(key);
            BumpTexEpoch(2);
            (Image si, ImageView sv, ImageMemoryPool.Allocation sm) = (stale.Image, stale.View, stale.Mem);
            DestroyAfterGpu(() =>
        {
            _vk.DestroyImageView(_dev, sv, null);
            _vk.DestroyImage(_dev, si, null);
            _imagePool.Free(sm);
        });
        }
        if (!_rtAliases.TryGetValue(key, out RtAlias? rtAlias))
        {
            rtAlias = new RtAlias { W = aw, H = ah };
            (rtAlias.Image, rtAlias.View, rtAlias.Mem) = CreateImage(MemCat.Region, aw, ah, format, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit, ImageAspectFlags.ColorBit,
                swizzle: Formats.TextureSwizzle(gxmTextureDesc.Format));
            _rtAliases[key] = rtAlias;
            Log.WarnOnce($"rtalias-{addr:X8}-{gxmTextureDesc.Format:X8}", $"[gpu] texture 0x{addr:X8} {w}x{h} fmt 0x{gxmTextureDesc.Format:X8} reinterprets render target 0x{rt.Address:X8} {rt.Width}x{rt.Height} fmt 0x{rt.ColorFormat:X8}");
            BeginFrameIfNeeded();
            PauseRendering();
            Barrier(rtAlias.Image, ImageLayout.Undefined, ImageLayout.ShaderReadOnlyOptimal, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.FragmentShaderBit, 0, AccessFlags.ShaderReadBit);
        }
        rtAlias.LastUsedFrame = FrameCount;
        if (rtAlias.Source == rt && rtAlias.Version == rt.Version)
        {
            return rtAlias.View;
        }

        rtAlias.Source = rt;
        rtAlias.Version = rt.Version;
        PauseRendering(rt);
        BufferBarrier(src, PipelineStageFlags.TransferBit | PipelineStageFlags.VertexShaderBit | PipelineStageFlags.FragmentShaderBit, PipelineStageFlags.TransferBit,
            AccessFlags.TransferWriteBit | AccessFlags.ShaderReadBit, AccessFlags.TransferReadBit);
        Barrier(rtAlias.Image, ImageLayout.ShaderReadOnlyOptimal, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, PipelineStageFlags.TransferBit, AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit);
        var region = new BufferImageCopy
        {
            BufferOffset = geo?.Offset ?? addr - GuestMemory.CdramStart,
            BufferRowLength = geo?.RowTexels ?? texRow / texBpp,
            BufferImageHeight = 0,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(geo?.CopyW ?? w, geo?.CopyH ?? h, 1),
        };
        DevStampOp();
        CostCopy(region.ImageExtent, rt.Format);
        _vk.CmdCopyBufferToImage(Cmd, src, rtAlias.Image, ImageLayout.TransferDstOptimal, 1, in region);
        Barrier(rtAlias.Image, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
        return rtAlias.View;
    }

    private readonly record struct MipLayout(uint Offset, uint Width, uint Height, uint RowPitch, uint Bytes);
    /// <summary>Per-level layout stored inline (at most 16 levels): computed for every texture check, so no array per call.</summary>
    [System.Runtime.CompilerServices.InlineArray(16)]
    private struct MipChain
    {
        private MipLayout _level;
    }

    private readonly record struct TexLayout(MipChain Levels, uint FaceStride, uint TotalBytes);

    private static uint Align(uint v, uint a) => (v + a - 1) / a * a;

    /// <summary>Tests: where each level of a texture's mip chain starts, and the bytes of the whole chain.</summary>
    internal static (uint[] Offsets, uint TotalBytes) MipChainForTests(GxmTextureDesc gxmTextureDesc)
    {
        TexFormatInfo info = Formats.Texture(GxmFormats.BaseOf(gxmTextureDesc.Format));
        uint mips = gxmTextureDesc.MipCount;
        TexLayout layout = ComputeLayout(gxmTextureDesc, info, gxmTextureDesc.Width, gxmTextureDesc.Height, mips, 1);
        uint[] offsets = new uint[mips];
        for (int m = 0; m < mips; m++)
        {
            offsets[m] = layout.Levels[m].Offset;
        }

        return (offsets, layout.TotalBytes);
    }

    private static TexLayout ComputeLayout(GxmTextureDesc gxmTextureDesc, TexFormatInfo info, uint w, uint h, uint mips, uint faces)
    {
        var levels = new MipChain();
        uint type = gxmTextureDesc.TextureType;
        bool swizzled = type is GxmTextureDesc.TypeSwizzled or GxmTextureDesc.TypeCube or GxmTextureDesc.TypeSwizzledArbitrary or GxmTextureDesc.TypeCubeArbitrary;
        bool pow2 = type is GxmTextureDesc.TypeSwizzled or GxmTextureDesc.TypeCube;
        bool mipmappedLayout = mips > 1 && gxmTextureDesc.MipCountRaw != 0xF;
        // by the base format: GPUs that transcode PVRTC to ASTC (AstcFromPvrtc) lay it out the same way
        TexBase baseFormat = GxmFormats.BaseOf(gxmTextureDesc.Format);
        bool pvrtc = baseFormat is TexBase.PVRT2BPP or TexBase.PVRT4BPP or TexBase.PVRTII2BPP or TexBase.PVRTII4BPP;
        uint offset = 0;
        for (uint m = 0; m < mips; m++)
        {
            uint mw = Math.Max(w >> (int)m, 1), mh = Math.Max(h >> (int)m, 1);
            uint pw = mw, ph = mh;
            if (pow2 || (swizzled && !info.Compressed))
            {
                pw = BitOperations.RoundUpToPowerOf2(mw);
                ph = BitOperations.RoundUpToPowerOf2(mh);
            }
            uint rowPitch;
            uint bytes;
            bool yuv420 = info.Convert is TexConvert.Yuv420P2 or TexConvert.Yuv420P3;
            if (yuv420 && !swizzled && type != GxmTextureDesc.TypeTiled)
            {
                // planar YUV: rowPitch is the luma pitch; where the chroma planes are depends on the mip count
                rowPitch = type == GxmTextureDesc.TypeLinearStrided ? gxmTextureDesc.StrideBytes : Align(mw, 8);
                bytes = Yuv420Planes.Of(gxmTextureDesc, mw, mh, rowPitch, info.Convert == TexConvert.Yuv420P3).TotalBytes;
            }
            else if (info.Compressed)
            {
                uint bw = Math.Max(Align(pw, (uint)info.BlockW) / (uint)info.BlockW, 1), bh = Math.Max(Align(ph, (uint)info.BlockH) / (uint)info.BlockH, 1);
                if (pvrtc)
                {
                    // PVRTC-I levels take at least 2x2 words, PVRTC-II levels one word (Pvrtc.MinWords)
                    uint minWords = Pvrtc.MinWords(baseFormat is TexBase.PVRTII2BPP or TexBase.PVRTII4BPP);
                    bw = Math.Max(bw, minWords);
                    bh = Math.Max(bh, minWords);
                }
                rowPitch = bw * (uint)info.BlockBytes;
                bytes = rowPitch * bh;
                // swizzled-arbitrary blocks are morton ordered in the power-of-two block grid (TextureDecoder): the
                // level reaches the morton index of its last block. Croixleur Sigma's 960x40 UBC3 banners span 61120
                // bytes, not 38400; the texture cache and GPU dumps covered only the first 38400 (the right third
                // of the banner was lost in replays)
                if (swizzled && !pow2 && !pvrtc)
                {
                    bytes = Math.Max(bytes, (TextureLayout.Morton(bw - 1, bh - 1, BitOperations.RoundUpToPowerOf2(bw), BitOperations.RoundUpToPowerOf2(bh)) + 1) * (uint)info.BlockBytes);
                }
            }
            else if (type == GxmTextureDesc.TypeLinearStrided)
            {
                rowPitch = gxmTextureDesc.StrideBytes;
                bytes = rowPitch * (mh - 1) + (uint)((mw * info.BitsPerPixel + 7) / 8);
            }
            else if (type == GxmTextureDesc.TypeTiled)
            {
                uint tw = Align(mw, 32), th = Align(mh, 32);
                rowPitch = tw * (uint)info.BitsPerPixel / 8;
                bytes = rowPitch * th;
            }
            else if (swizzled)
            {
                rowPitch = (uint)(pw * info.BitsPerPixel / 8);
                bytes = (uint)((ulong)pw * ph * (uint)info.BitsPerPixel / 8);
            }
            else
            {
                // linear: rows are aligned to 8 pixels
                uint aw = Align(mw, 8);
                rowPitch = (uint)(aw * info.BitsPerPixel / 8);
                bytes = rowPitch * mh;
            }
            levels[(int)m] = new MipLayout(offset, mw, mh, rowPitch, bytes);
            // mipmapped linear/tiled textures reserve each level at the power-of-two size (rows keep their own pitch):
            // a 384x64 level 0 occupies 512x64 texels before level 1 starts (as in Vita3K's texture cache). A raw mip
            // count of 0xF (no mips) packs the data without padding.
            if (mipmappedLayout && !info.Compressed && !yuv420 && type is GxmTextureDesc.TypeLinear or GxmTextureDesc.TypeTiled)
            {
                uint lw = Math.Max(BitOperations.RoundUpToPowerOf2(w) >> (int)m, 1), lh = Math.Max(BitOperations.RoundUpToPowerOf2(h) >> (int)m, 1);
                uint aw = type == GxmTextureDesc.TypeTiled ? 32u : 8u, ah = type == GxmTextureDesc.TypeTiled ? 32u : 1u;
                offset += (uint)((ulong)Align(lw, aw) * Align(lh, ah) * (uint)info.BitsPerPixel / 8);
            }
            else
            {
                offset += bytes;
            }
        }
        bool cube = type is GxmTextureDesc.TypeCube or GxmTextureDesc.TypeCubeArbitrary;
        uint faceStride = cube
            ? TextureLayout.CubeFaceStride(gxmTextureDesc.MipCountRaw, mips, w, h, info.BitsPerPixel, info.Compressed, (uint)info.BlockW, (uint)info.BlockH, (uint)info.BlockBytes, offset)
            : offset;
        return new TexLayout(levels, faceStride, faceStride * (faces - 1) + offset);
    }

    /// <summary>VITASHARP_TRACE_TEX=&lt;hex address&gt;: logs each upload of the texture at that address (timing studies).</summary>
    private static readonly uint s_traceTexAddr = Convert.ToUInt32(Environment.GetEnvironmentVariable(VitaSharp.Core.Util.EnvVars.TraceTex) is { Length: > 0 } tt ? tt : "0", 16);

    private void UploadTexture(Texture tex, GxmTextureDesc gxmTextureDesc, TexFormatInfo info, TexLayout layout, uint w, uint h, uint mips, uint faces, Format format, uint baseLevel = 0)
    {
        using FrameLedger.Scope ledger = FrameLedger.Time(FrameLedger.Cat.TextureUpload);
        if (s_traceTexAddr != 0 && gxmTextureDesc.DataAddress == s_traceTexAddr)
        {
            Log.Info($"[trace-tex] t={System.Diagnostics.Stopwatch.GetTimestamp() / (System.Diagnostics.Stopwatch.Frequency / 10000) / 10.0:F1}ms upload 0x{gxmTextureDesc.DataAddress:X8} {w}x{h} stride {gxmTextureDesc.StrideBytes} hash {System.IO.Hashing.XxHash32.HashToUInt32(GuestMemory.ReadSpan(gxmTextureDesc.DataAddress, (int)Math.Min(w * 4, 4096u))):X8}");
        }
        // reads guest memory only: recorded before the open rendering unless a draw of it already samples the texture
        using OutsideScope outside = BeginOutside(tex.View);
        Barrier(tex.Image, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, PipelineStageFlags.TransferBit, AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit);

        for (uint face = 0; face < faces; face++)
        {
            for (uint m = baseLevel; m < mips; m++)
            {
                MipLayout mipLayout = layout.Levels[(int)m];
                uint baseAddr = gxmTextureDesc.DataAddress + face * layout.FaceStride + mipLayout.Offset;
                using Texels linear = TextureDecoder.Decode(gxmTextureDesc, info, baseAddr, mipLayout.Width, mipLayout.Height, mipLayout.RowPitch, SceneYuvProfiles, out uint outW, out uint outH);
                (Silk.NET.Vulkan.Buffer buf, ulong off) = UploadSpan(linear.Span, 16);
                var r = new BufferImageCopy
                {
                    BufferOffset = off,
                    BufferRowLength = info.Compressed && info.Convert == TexConvert.None ? Align(outW, (uint)info.BlockW) : IsAstc(info) ? Align(outW, 4) : outW,
                    BufferImageHeight = info.Compressed && info.Convert == TexConvert.None ? Align(outH, (uint)info.BlockH) : IsAstc(info) ? Align(outH, 4) : outH,
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, m - baseLevel, face, 1),
                    ImageExtent = new Extent3D(mipLayout.Width, mipLayout.Height, 1),
                };
                // every region may live in a different overflow buffer: submit one copy per region
                DevStampOp();
                CostCopy(r.ImageExtent, IsAstc(info) ? Format.Astc4x4UnormBlock : info.Format);
                _vk.CmdCopyBufferToImage(Cmd, buf, tex.Image, ImageLayout.TransferDstOptimal, 1, in r);
            }
        }
        Barrier(tex.Image, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
    }

    private void InvalidateTextures(uint addr, uint size)
    {
        foreach (Texture t in _textures.Values)
        {
            if (t.DataStart < addr + size && addr < t.DataStart + t.DataSize)
            {
                t.CheckedFrame = -1;
                t.ForceCheck = true;
            }
        }
        // ... into a depth/stencil surface's memory: the next scene that force-loads it reads it (VulkanRenderer.DepthMemory.cs)
        MarkDepthMemoryWritten(addr, size);
        // a CPU transfer into a render target's memory: reload it
        foreach (RenderTarget rt in _renderTargets.Values)
        {
            if (rt.Address < addr + size && addr < rt.Address + rt.Stride * rt.Height * 4)
            {
                UploadSurfaceFromGuest(rt);
            }
        }
    }

    private void DestroyTextures()
    {
        FlushContentCache(now: true);
        _astcProvisionalBytes = 0;
        Volatile.Write(ref FrameLedger.AstcProvisionalBytesNow, 0);
        foreach (Texture t in _textures.Values)
        {
            _vk.DestroyImageView(_dev, t.View, null);
            _vk.DestroyImage(_dev, t.Image, null);
        }
        foreach (Sampler s in _samplers.Values)
        {
            _vk.DestroySampler(_dev, s, null);
        }

        _vk.DestroyImageView(_dev, _dummyView, null);
        _vk.DestroyImageView(_dev, _dummyCubeView, null);
        _vk.DestroyImage(_dev, _dummyImage, null);
        if (_fbCopy.Handle != 0)
        {
            _vk.DestroyImageView(_dev, _fbCopyView, null);
            _vk.DestroyImage(_dev, _fbCopy, null);
        }
        foreach ((Image img, ImageView view, ImageMemoryPool.Allocation _) in _fbCopies.Values)
        {
            _vk.DestroyImageView(_dev, view, null);
            _vk.DestroyImage(_dev, img, null);
        }
    }
}
