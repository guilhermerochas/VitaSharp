using Silk.NET.Vulkan;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

public sealed unsafe partial class VulkanRenderer
{
    private DescriptorSetLayout _uboLayout, _texLayoutV, _texLayoutF, _fbLayout;
    private PipelineLayout _pipelineLayout;
    /// <summary>The dummy buffer's size: a split uniform slot's largest one, whose shader bound is the slot's size.</summary>
    private const int DummyBufferBytes = ShaderGenerator.MappedSlotThreshold;
    private Buffer _dummyBuffer;
    private DeviceMemory _dummyBufferMem;
    private PipelineCache _vkPipelineCache;

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public float ViewportFlag, ScreenWidth, ScreenHeight, ZOffset, ZScale, ResMultiplier, DrawId;
        /// <summary>Samples of the framebuffer-fetch copy: above 1 the shaders read the multisampled binding.</summary>
        public float FbSamples;
        /// <summary>1 when the draw culls one winding (GXM cull CW/CCW): fragment programs see G16 (the facing) only then (UsseTranslator.Core).</summary>
        public float FaceCull;
    }

    private void CreateLayouts()
    {
        // 0/1: vertex/fragment uniform data, 2/3: vertex/fragment mapped memory (large buffers read in place)
        DescriptorSetLayoutBinding* ssbo = stackalloc DescriptorSetLayoutBinding[10];
        // 0/1 are dynamic: the uniform data of every draw is at its own offset of the upload ring, and one set (per
        // buffer and data length) serves every draw of the frame (VulkanRenderer.UniformSets.cs)
        ssbo[0] = new DescriptorSetLayoutBinding(0, DescriptorType.StorageBufferDynamic, 1, ShaderStageFlags.VertexBit);
        ssbo[1] = new DescriptorSetLayoutBinding(1, DescriptorType.StorageBufferDynamic, 1, ShaderStageFlags.FragmentBit);
        ssbo[2] = new DescriptorSetLayoutBinding(2, DescriptorType.StorageBuffer, 1, ShaderStageFlags.VertexBit);
        ssbo[3] = new DescriptorSetLayoutBinding(3, DescriptorType.StorageBuffer, 1, ShaderStageFlags.FragmentBit);
        // 4: VITASHARP_DEBUG_NAN=draws only, the NaN draw buffer the instrumented fragment shaders write (NanCheck.cs)
        ssbo[4] = new DescriptorSetLayoutBinding((uint)ShaderGenerator.NanDrawBinding, DescriptorType.StorageBuffer, 1, ShaderStageFlags.FragmentBit);
        uint nb = ShaderGenerator.NanDraws ? 5u : 4u;
        // 5/6 vertex, 7/8 fragment: the split uniform slots (large bound buffers read from slices of their own, often one
        // copy shared by the draws of a scene; Hle/Modules/Gxm.CopySplit), dynamic like 0/1
        if (_generatorOptions.SplitUniformSlots)
        {
            for (int k = 0; k < 4; k++)
            {
                ssbo[nb++] = new DescriptorSetLayoutBinding((uint)ShaderGenerator.SplitBinding(k < 2, k & 1), DescriptorType.StorageBufferDynamic, 1, k < 2 ? ShaderStageFlags.VertexBit : ShaderStageFlags.FragmentBit);
            }
        }

        // 9: the F8 capture's position range buffer (VulkanRenderer.ClipZw.cs), written only in the sets of measuring
        // frames and read only by the position range vertex shader variants; on devices with vertex stores
        if (_generatorOptions.VertexStores)
        {
            ssbo[nb++] = new DescriptorSetLayoutBinding((uint)ShaderGenerator.PositionRangeBinding, DescriptorType.StorageBuffer, 1, ShaderStageFlags.VertexBit);
        }

        var ci = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = nb, PBindings = ssbo };
        _vk.CreateDescriptorSetLayout(_dev, in ci, null, out _uboLayout).Ok("set layout");

        ChooseTextureUnits();
        _texLayoutV = TextureSetLayout(ShaderStageFlags.VertexBit, _texUnitsV);
        _texLayoutF = TextureSetLayout(ShaderStageFlags.FragmentBit, _texUnitsF);
        // binding 0: single-sampled framebuffer copy, binding 1: multisampled copy (real MSAA scenes), binding 2: the
        // multisampled colour attachment as input attachment (real MSAA scenes rendered in render passes); 3/4: the
        // scene's tile-word attachment as input attachment / a copy of it, 5: its multisampled copy (VulkanRenderer.TileWord1.cs;
        // written only by the sets of draws whose shaders read it: descriptors no pipeline uses need not be valid)
        DescriptorSetLayoutBinding* fb = stackalloc DescriptorSetLayoutBinding[7];
        fb[0] = new DescriptorSetLayoutBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStageFlags.FragmentBit);
        fb[1] = new DescriptorSetLayoutBinding(1, DescriptorType.CombinedImageSampler, 1, ShaderStageFlags.FragmentBit);
        fb[2] = new DescriptorSetLayoutBinding(2, DescriptorType.InputAttachment, 1, ShaderStageFlags.FragmentBit);
        fb[3] = new DescriptorSetLayoutBinding(3, DescriptorType.InputAttachment, 1, ShaderStageFlags.FragmentBit);
        fb[4] = new DescriptorSetLayoutBinding(4, DescriptorType.CombinedImageSampler, 1, ShaderStageFlags.FragmentBit);
        fb[5] = new DescriptorSetLayoutBinding(5, DescriptorType.CombinedImageSampler, 1, ShaderStageFlags.FragmentBit);
        // 6: the surface as a storage image, read and written in a pixel-interlock critical section (VulkanRenderer.Interlock.cs)
        fb[6] = new DescriptorSetLayoutBinding((uint)ShaderGenerator.InterlockColorBinding, DescriptorType.StorageImage, 1, ShaderStageFlags.FragmentBit);
        var fbci = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = _core.PixelInterlock ? 7u : 6u, PBindings = fb };
        _vk.CreateDescriptorSetLayout(_dev, in fbci, null, out _fbLayout).Ok("set layout");

        DescriptorSetLayout* layouts = stackalloc DescriptorSetLayout[4] { _uboLayout, _texLayoutV, _texLayoutF, _fbLayout };
        var pcr = new PushConstantRange(ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0, (uint)sizeof(PushConstants));
        var pli = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 4,
            PSetLayouts = layouts,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pcr,
        };
        _vk.CreatePipelineLayout(_dev, in pli, null, out _pipelineLayout).Ok("pipeline layout");

        var pc = new PipelineCacheCreateInfo { SType = StructureType.PipelineCacheCreateInfo };
        _vk.CreatePipelineCache(_dev, in pc, null, out _vkPipelineCache);
    }

    private DescriptorSetLayout TextureSetLayout(ShaderStageFlags stage, int count)
    {
        DescriptorSetLayoutBinding* b = stackalloc DescriptorSetLayoutBinding[count];
        for (int i = 0; i < count; i++)
        {
            b[i] = new DescriptorSetLayoutBinding((uint)i, DescriptorType.CombinedImageSampler, 1, stage);
        }

        var ci = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = (uint)count, PBindings = b };
        _vk.CreateDescriptorSetLayout(_dev, in ci, null, out DescriptorSetLayout descriptorSetLayout).Ok("set layout");
        return descriptorSetLayout;
    }

    private void CreateDummies()
    {
        (Buffer b, DeviceMemory m, nint p) = _core.CreateHostBuffer(DummyBufferBytes, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.VertexBufferBit, MemCat.PipelineBuffer);
        new Span<byte>((void*)p, DummyBufferBytes).Clear();
        _dummyBuffer = b;
        _dummyBufferMem = m;
        CreateDummyTexture();
    }

    // =================================================================== descriptor allocation

    private DescriptorSet AllocSet(DescriptorSetLayout layout)
    {
        _statSets++;
        Frame f = F;
        DescriptorPoolSize* sizes = stackalloc DescriptorPoolSize[5]; // outside the loop (CA2014)
        while (true)
        {
            if (f.DescPoolIndex >= f.DescPools.Count)
            {
                sizes[0] = new DescriptorPoolSize(DescriptorType.StorageBuffer, 5 * 8192);
                sizes[1] = new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 65536);
                sizes[2] = new DescriptorPoolSize(DescriptorType.InputAttachment, 16384); // two per framebuffer-fetch set
                sizes[3] = new DescriptorPoolSize(DescriptorType.StorageBufferDynamic, (uint)DynamicUniformBindings * 8192);
                sizes[4] = new DescriptorPoolSize(DescriptorType.StorageImage, 8192); // one per framebuffer-fetch set with pixel interlock
                var pci = new DescriptorPoolCreateInfo { SType = StructureType.DescriptorPoolCreateInfo, MaxSets = 8192, PoolSizeCount = _core.PixelInterlock ? 5u : 4u, PPoolSizes = sizes };
                _vk.CreateDescriptorPool(_dev, in pci, null, out DescriptorPool pool).Ok("descriptor pool");
                f.DescPools.Add(pool);
            }
            var ai = new DescriptorSetAllocateInfo { SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = f.DescPools[f.DescPoolIndex], DescriptorSetCount = 1, PSetLayouts = &layout };
            Result r = _vk.AllocateDescriptorSets(_dev, in ai, out DescriptorSet set);
            if (r == Result.Success)
            {
                return set;
            }

            f.DescPoolIndex++;
        }
    }

    // =================================================================== shaders

    private sealed class VsEntry
    {
        public ShaderModule Module;
        public GeneratedShader? Gen;
        public ShaderOrigin Origin;
        public VertexInputBindingDescription[] Bindings = [];
        public VertexInputAttributeDescription[] Attributes = [];
        public ulong LayoutHash;
        public uint StreamMask;
        public bool Failed;
        public ulong ProgramHash, HintKey;
        /// <summary>Guest vertex program (its attributes/streams are recorded with the pipelines this shader is used in).</summary>
        public GxmVertexProgram? Vp;
        /// <summary>Per stream, the end of the last attribute in a vertex (bytes), for <see cref="StreamEndsVp"/>; and
        /// whether the layout has the dummy binding 16. Computed on the first draw instead of on every draw.</summary>
        public uint[]? StreamEnds;
        public GxmVertexProgram? StreamEndsVp;
        public bool DummyBinding;
    }

    private sealed class FsEntry
    {
        /// <summary>The program blends in half floats (VulkanRenderer.HalfTile.cs); null until a draw asks.</summary>
        public bool? HalfColour;
        public ShaderModule Module;
        public GeneratedShader? Gen;
        public ShaderOrigin Origin;
        public bool Failed;
        public ulong ProgramHash, HintKey;
        /// <summary>The texture units the shader reads as cubes (<see cref="CubeSamplersOf"/>).</summary>
        public uint CubeSamplers;
    }

    /// <summary>A translated shader: its module (default when translation failed) and the metadata the renderer needs.</summary>
    private sealed record ModuleEntry(ShaderModule Module, GeneratedShader? Gen, ShaderBuildTimes Built = default)
    {
        public ShaderOrigin Origin { get; init; } = ShaderOrigins.Of(Gen);
    }

    /// <summary>(program hash, hint key) → module. Shared with the prewarm thread, which loads modules from the
    /// per-title shader pack ahead of the first draws.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong, ulong), ModuleEntry> _modules = new();
    private readonly Dictionary<(GxmVertexProgram, ulong), VsEntry> _vsCache = new();
    private readonly Dictionary<(GxmFragmentProgram, ulong), FsEntry> _fsCache = new();

    /// <summary>Same value as <see cref="ShaderHints.Key"/> for the hints a draw would produce, without allocating them.</summary>
    /// <summary>
    /// An attribute's format for the shader hints: the GXM format, plus <see cref="ShaderGenerator.ByteFetchFlag"/> when
    /// its address is not a multiple of its component size (offset or stream stride). Vulkan requires that alignment;
    /// GXM does not, and God of War's character streams have a 19-byte stride with F16 attributes at offsets 3 and 11:
    /// NVIDIA read them anyway, Mali-G57 returned garbage (yellow, purple and blue patches on Kratos and the enemies).
    /// Such attributes are fetched as bytes (R8 formats need no alignment) and rebuilt in the shader: no copy, and
    /// aligned attributes keep their shaders.
    /// </summary>
    private static byte AttributeFormatKey(GxmVertexAttribute gxmVertexAttribute, GxmVertexStream[]? streams)
    {
        if (streams == null || gxmVertexAttribute.StreamIndex >= streams.Length)
        {
            return gxmVertexAttribute.Format;
        }

        return ShaderGenerator.AttributeMisaligned(gxmVertexAttribute.Format, gxmVertexAttribute.Offset, streams[gxmVertexAttribute.StreamIndex].Stride) ? (byte)(gxmVertexAttribute.Format | ShaderGenerator.ByteFetchFlag) : gxmVertexAttribute.Format;
    }

    private static ulong HintKey(GxmTextureDesc[] tex, uint used, GxmVertexAttribute[]? attrs, GxmVertexStream[]? streams, uint colorFormat, bool fetchInput = false, uint outputFormat = 0, bool tileWord1 = false,
        bool fetchSingle = false, uint varyingMask = 0, bool scaledPointSize = false, uint[]? rtBits = null, bool floatBits = false, ulong texcoordRemap = 0,
        bool interlock = false, uint fragmentClip = 0, bool interlockSrgb = false, bool interlockSamples = false, bool halfImage = false)
    {
        ulong h = ShaderHints.Fnv.Offset;
        for (int i = 0; i < 16; i++)
        {
            h = ShaderHints.Fnv.Mix(h, (used & (1u << i)) != 0 ? tex[i].Format | (rtBits?[i] ?? 0) : 0x0C000000);
        }

        if (attrs != null)
        {
            foreach (GxmVertexAttribute gxmVertexAttribute in attrs)
            {
                h = ShaderHints.Fnv.Mix(h, (uint)gxmVertexAttribute.RegIndex);
                h = ShaderHints.Fnv.Mix(h, (uint)(int)gxmVertexAttribute.ComponentCount);
                h = ShaderHints.Fnv.Mix(h, AttributeFormatKey(gxmVertexAttribute, streams));
            }
        }

        h = ShaderHints.Fnv.Mix(h, colorFormat);
        if (outputFormat != 0)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.OutputFormatKey ^ outputFormat);
        }

        if (fetchInput)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.FetchInputKey);
        }

        if (fetchSingle)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.FetchInputSingleKey);
        }

        if (tileWord1)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.TileWord1Key);
        }

        if (scaledPointSize)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.ScaledPointSizeKey);
        }

        if (floatBits)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.FloatBitsKey);
        }

        if (interlock)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.FetchInterlockKey);
        }

        if (halfImage)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.FetchHalfImageKey);
        }

        if (interlockSrgb)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.InterlockSrgbKey);
        }

        if (interlockSamples)
        {
            h = ShaderHints.Fnv.Mix(h, ShaderHints.InterlockSamplesKey);
        }

        h = ShaderHints.MixFragmentClip(ShaderHints.MixTexcoordRemap(h, texcoordRemap), fragmentClip);
        return varyingMask != 0 ? ShaderHints.Fnv.Mix(ShaderHints.Fnv.Mix(h, ShaderHints.VaryingMaskKey), varyingMask) : h;
    }

    private static readonly string? s_varyingTrimSetting = Environment.GetEnvironmentVariable(EnvVars.VaryingTrim)?.Trim();

    /// <summary>
    /// VITASHARP_VARYING_TRIM=1: the vertex shader variant for this draw declares and writes only the varyings its
    /// fragment program reads (<see cref="ShaderHints.VaryingMask"/>). Without it every vertex shader writes all 13
    /// vec4 varyings, most of them zero: on a tile-based GPU (Mali IDVS) each one is a store per vertex and memory the
    /// tiler keeps for the fragment phase (Uncharted's scene vertex shaders: about 20 load/store cycles per vertex, 4 of
    /// their 13 varyings used). One vertex variant per fragment-input set; the pipelines are per pair already.
    /// </summary>
    private static readonly bool s_varyingTrim = Switch(s_varyingTrimSetting, false);

    /// <summary>The <see cref="ShaderHints.VaryingMask"/> of the draw's vertex shader (0: all varyings).</summary>
    private static uint VertexVaryingMask(DrawCommand d) => s_varyingTrim ? ShaderGenerator.FragmentVaryingMask(d.FragmentProgram.Info.Program) : 0;

    /// <summary>The <see cref="ShaderHints.FragmentClip"/> of both shaders of a draw on a device without
    /// shaderClipDistance: the vertex program's user clip planes, and the far plane when the pipeline clamps depth for a
    /// fragment program that writes its own (<see cref="FragmentDepthClamp"/>). 0 for every other draw and device: in any
    /// other fragment shader a discard would turn off the early depth/stencil tests of a tile-based GPU for nothing.</summary>
    internal uint FragmentClip(GxpProgram vertexProgram, GxpProgram fragmentProgram)
    {
        if (_generatorOptions.FarPlane == ShaderGenerator.FarPlaneClip.ClipDistance)
        {
            return 0;
        }

        uint clip = ShaderGenerator.FragmentClipPlanes(vertexProgram.VertexOutputs1);
        // (the forced FarPlaneDiscard mode already discards past the far plane in every fragment shader)
        if (_generatorOptions.FarPlane == ShaderGenerator.FarPlaneClip.Hardware && _core.FragmentDepthClamp && fragmentProgram.WritesFragmentDepth)
        {
            clip |= ShaderGenerator.FragmentClipFar;
        }

        return clip;
    }

    private uint FragmentClip(DrawCommand d) => FragmentClip(d.VertexProgram.Info.Program, d.FragmentProgram.Info.Program);

    private static uint[] TextureFormats(GxmTextureDesc[] tex, uint used)
    {
        uint[] f = new uint[16];
        for (int i = 0; i < 16; i++)
        {
            f[i] = (used & (1u << i)) != 0 ? tex[i].Format : 0x0C000000;
        }

        return f;
    }

    /// <summary>The hints of a draw, computed only when asked (a separate method: a lambda in <see cref="GetModule"/>
    /// would allocate its captured state on every call).</summary>
    private static Func<ShaderHints> HintsOf(Func<DrawCommand, uint, ShaderHints> hints, DrawCommand d, uint colorFormat) => () => hints(d, colorFormat);

    /// <summary>
    /// Module for a program + hints: from memory (possibly loaded by the prewarm thread), from the per-title shader
    /// pack (no translation, no compilation) or translated and compiled now (and then stored in the pack).
    /// </summary>
    private ModuleEntry GetModule(GxpProgram program, ulong hintKey, Func<DrawCommand, uint, ShaderHints> hints, DrawCommand d, uint colorFormat)
    {
        (ulong Hash, ulong hintKey) key = (program.Hash, hintKey);
        // first use by the GPU thread in this session: make sure the version-independent record knows how to rebuild it
        RecordShaderRecipe(program, hintKey, hints, d, colorFormat);
#if VITASHARP_DEVELOPER
        if ((Developer.GpuBenchState.ShaderDir != null || Developer.GpuBenchState.FragmentDiscard) && DevShaderOverride(program, hintKey, hints, d, colorFormat) is { } dev)
        {
            return dev;
        }

#endif
        if (_modules.TryGetValue(key, out ModuleEntry? cached))

        {
            Interlocked.Increment(ref _statShaderMemHits);
            return cached;
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        // queued by Prefetch on the submitting thread: wait for it (or run it here if no worker picked it up yet). Checked
        // before the pack: a running job may already have stored its SPIR-V there, and loading it again here would
        // create a second module for nothing
        if (_inflight.TryGetValue(key, out ShaderJob? job))
        {
            ModuleEntry r = job.RunOrWait(this);
            _shaderPath.WaitedForShader(r.Built, t0, System.Diagnostics.Stopwatch.GetTimestamp());
            FrameLedger.AddSince(FrameLedger.Cat.ShaderWait, t0);
            NoteShaderTime(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            NoteStallWhat(ShaderName(program, hintKey) + " new (waited for its background translation)", System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            Interlocked.Increment(ref _statAsyncWaited);
            // shared by the job (translated by it, or only loaded from the pack in a later session): counted on the session
            // line like a module a worker had already published, so its shaders add up (ShaderSessionTests)
            Interlocked.Increment(ref _statShaderMemHits);
            return r;
        }
        // a job publishes its module before it leaves the in-flight table: one may have finished since the first lookup
        if (_modules.TryGetValue(key, out cached))
        {
            Interlocked.Increment(ref _statShaderMemHits);
            return cached;
        }

        // queued when the game created the program, for hints that translate to the same shader (VulkanRenderer.ProgramLoad.cs)
        if (!_programLoadKeys.IsEmpty && TryProgramLoadModule(program, hintKey, hints(d, colorFormat), wait: true, out ModuleEntry? loaded) && loaded != null)
        {
            _shaderPath.WaitedForShader(loaded.Built, t0, System.Diagnostics.Stopwatch.GetTimestamp());
            FrameLedger.AddSince(FrameLedger.Cat.ShaderWait, t0);
            NoteShaderTime(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            NoteStallWhat(ShaderName(program, hintKey) + " (waited for the program-load prefetch)", System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            Interlocked.Increment(ref _statShaderMemHits);
            return loaded;
        }

        if (LoadPackedShader(program.Hash, hintKey, program.IsVertex, program, HintsOf(hints, d, colorFormat)) is { } packed)
        {
            Interlocked.Increment(ref _statShaderPackHits);
            NoteShaderTime(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            NoteStallWhat(ShaderName(program, hintKey) + " from the shader pack", System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            FrameLedger.AddSince(FrameLedger.Cat.ShaderPackLoad, t0);
            return PublishModule(key, packed);
        }
        Interlocked.Increment(ref _statShaderMisses);
        ModuleEntry entry = TranslateAndCompile(program, hintKey, hints(d, colorFormat), background: false);
        _shaderPath.WaitedForShader(entry.Built, t0, System.Diagnostics.Stopwatch.GetTimestamp());
        NoteShaderTime(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        NoteStallWhat(ShaderName(program, hintKey) + " new (translated on the GPU thread)", System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        return PublishModule(key, entry);
    }

    /// <summary>GXP → SPIR-V → module, stored in the shader pack (thread-safe: also run by the shader workers).</summary>
    private ModuleEntry TranslateAndCompile(GxpProgram program, ulong hintKey, ShaderHints hints, bool background)
    {
        GeneratedShader? gen = null;
        ShaderModule shaderModule = default;
        ShaderBuildTimes built = default;
        try
        {
            long tg = System.Diagnostics.Stopwatch.GetTimestamp();
            gen = ShaderGenerator.Generate(program, hints, _generatorOptions, spirvDirect: true);
            long tc = System.Diagnostics.Stopwatch.GetTimestamp();
            FrameLedger.Add(background ? FrameLedger.Cat.BgShaderTranslate : FrameLedger.Cat.ShaderTranslate, tc - tg);
            built = new ShaderBuildTimes(tg, tc);
            byte[]? spv = _referenceSpirv?.Invoke(program, hints, gen) ?? gen.Spirv;
            _shaderPath.CountShader(gen, tc - tg, gpuThread: !background);
            if (gen.Spirv != null)
            {
                TranslatedShaders.Add();
            }

            if (spv == null)
            {
                string reason = $"not translated: {gen.NoModuleReason ?? "no reason given"}";
                Log.Error($"Shader {program.Hash:X16} {reason}");
                DumpShader(program, string.Join('\n', gen.Warnings.Prepend(reason)) + "\n");
            }
            else
            {
                shaderModule = CreateShaderModule(spv);
                StorePackedShader(program.Hash, hintKey, gen, spv);
            }
            if (gen.Warnings.Count > 0)
            {
                Log.WarnOnce($"shwarn{program.Hash:X16}", $"[gpu] shader {program.Hash:X16} ({(program.IsVertex ? "vertex" : "fragment")}): {string.Join("; ", gen.Warnings.Distinct())}");
            }

            if (gen.GlobalRegistersRead.Count > 0)
            {
                // F8/log: which global registers the shader reads and what it gets for each (GlobalRegisters)
                Log.InfoOnce($"shglobal{program.Hash:X16}", $"[gpu] shader {program.Hash:X16} ({(program.IsVertex ? "vertex" : "fragment")}) global registers: {GlobalRegisters.Describe(gen)}");
            }
        }
        catch (Exception e)
        {
            Log.Error($"Shader {program.Hash:X16} translation failed: {e}");
            if (shaderModule.Handle != 0)
            {
                _vk.DestroyShaderModule(_dev, shaderModule, null);
            }

            shaderModule = default;
        }
        return new ModuleEntry(shaderModule, gen, built);
    }

    // hints are only built when a shader really has to be translated (static: no per-draw closure allocation)
    /// <param name="varyingMask">the draw's <see cref="VertexVaryingMask"/> (the colour-format slot of the hints delegate)</param>
    private static ShaderHints VertexHints(DrawCommand d, uint varyingMask) => new(TextureFormats(d.VertexTextures, d.VertexProgram.Info.TexturesUsed),
        d.VertexProgram.Attributes.Select(a => ((uint)a.RegIndex, (int)a.ComponentCount, AttributeFormatKey(a, d.VertexProgram.Streams))).ToArray(), 0,
        VaryingMask: varyingMask, ScaledPointSize: d.VertexProgram.Info.Program.WritesPointSize, TexcoordRemap: d.FragmentProgram.TexcoordRemap);

    private static ShaderHints FragmentHints(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat, OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram));

    // a float colour stored as its bits through the surface's integer view (FloatBitsJoin)
    private static ShaderHints FragmentHintsFloatBits(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat, OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram),
            FloatBitsOutput: true);

    private static ShaderHints FragmentHintsInputFetch(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat, FetchInputAttachment: true,
            OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram));

    // one-sample scenes: the draw renders in a render pass and reads the surface as a single-sampled input attachment
    private static ShaderHints FragmentHintsInputFetchSingle(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat, FetchInputAttachment: true,
            OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram), FetchInputSingleSample: true);

    // one-sample scenes with pixel interlock: the surface is a storage image read and written in the critical section
    // (VulkanRenderer.Interlock.cs)
    private static ShaderHints FragmentHintsInterlock(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat,
            OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram), FetchInterlock: true);

    // the same on a surface with gamma: the UNORM storage view, converted in the shader (ShaderHints.InterlockSrgb)
    private static ShaderHints FragmentHintsInterlockSrgb(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat,
            OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram), FetchInterlock: true, InterlockSrgb: true);

    // multisampled scenes: per sample, the multisampled image as the storage image (ShaderHints.InterlockSamples)
    private static ShaderHints FragmentHintsInterlockSamples(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat,
            OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram), FetchInterlock: true, InterlockSamples: true);

    private static ShaderHints FragmentHintsInterlockSrgbSamples(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat,
            OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram), FetchInterlock: true, InterlockSrgb: true, InterlockSamples: true);

    // the same on the half-float image of an open run (VulkanRenderer.HalfTile.cs)
    private static ShaderHints FragmentHintsInterlockHalf(DrawCommand d, uint colorFormat) => FragmentHintsInterlock(d, colorFormat) with { FetchHalfImage = true };

    // variants that keep the second output register word in the scene's tile-word attachment (VulkanRenderer.TileWord1.cs)
    private static ShaderHints FragmentHintsTileWord1(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat,
            OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram), TileWord1: true);

    private static ShaderHints FragmentHintsInputFetchTileWord1(DrawCommand d, uint colorFormat) =>
        new(TextureFormats(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed), [], colorFormat, FetchInputAttachment: true,
            OutputRegisterFormat: NativeOutputFormat(d.FragmentProgram), TileWord1: true);

    /// <summary>The hints with the <see cref="RtReinterpretHints"/> bits in their texture formats (same key as <see cref="HintKey"/> with them).</summary>
    private static ShaderHints WithRtReinterpret(ShaderHints shaderHints, uint[] rtBits)
    {
        uint[] f = (uint[])shaderHints.TextureFormats.Clone();
        for (int i = 0; i < f.Length && i < rtBits.Length; i++)
        {
            f[i] |= rtBits[i];
        }

        return shaderHints with
        {
            TextureFormats = f
        };
    }

    /// <summary>The <see cref="ShaderHints.OutputRegisterFormat"/> of a fragment program (part of its hint key).</summary>
    private static uint NativeOutputFormat(GxmFragmentProgram gxmFragmentProgram) => ShaderHints.NativeOutputFormat(gxmFragmentProgram.Info.Program, gxmFragmentProgram.OutputFormat);

    private ShaderModule CreateShaderModule(ReadOnlySpan<byte> spv)
    {
        fixed (byte* p = spv)
        {
            var ci = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)spv.Length, PCode = (uint*)p };
            _vk.CreateShaderModule(_dev, in ci, null, out ShaderModule shaderModule).Ok("shader module");
            return shaderModule;
        }
    }

    /// <summary>Adds a module unless another thread got there first (then that one is used and ours destroyed).</summary>
    private ModuleEntry PublishModule((ulong, ulong) key, ModuleEntry moduleEntry)
    {
        if (_modules.TryAdd(key, moduleEntry))
        {
            return moduleEntry;
        }

        if (moduleEntry.Module.Handle != 0)
        {
            _vk.DestroyShaderModule(_dev, moduleEntry.Module, null);
        }

        return _modules[key];
    }

    private void DumpShader(GxpProgram program, string text)
    {
        if (_options.ShaderCacheDir == null)
        {
            return;
        }

        try
        {
            string dir = Path.Combine(_options.ShaderCacheDir, "failed");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"{program.Hash:x16}.{(program.IsVertex ? "vert" : "frag")}.txt"), text);
            File.WriteAllBytes(Path.Combine(dir, $"{program.Hash:x16}.gxp"), program.Data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the failed shader's files are a diagnostic: the draw goes on without them, the log says why they are missing
            Log.WarnOnce("shader-dump-failed", $"[gpu] failed shader {program.Hash:x16} not written: {e.Message}");
        }
    }

    /// <summary>
    /// The shader entry a draw's program and texture formats gave last time, so most draws skip the hint key (an FNV
    /// over the 16 texture units and every vertex attribute) and the cache lookup: the key depends only on the program
    /// object, the formats of the units it samples and (fragment) the colour format and variant flags, all compared
    /// here. Direct-mapped by program. VITASHARP_SHADER_MEMO=0 turns it off (A/B).
    /// </summary>
    private sealed class ShaderMemo
    {
        public object? Program;
        public ulong Extra;
        public readonly uint[] Formats = new uint[16];
        public object? Entry;
    }

    private static readonly bool s_shaderMemoOn = Environment.GetEnvironmentVariable(Core.Util.EnvVars.ShaderMemo) != "0";
    private readonly ShaderMemo[] _vsMemo = NewShaderMemos(), _fsMemo = NewShaderMemos();
    private static ShaderMemo[] NewShaderMemos()
    {
        var a = new ShaderMemo[64];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = new ShaderMemo();
        }

        return a;
    }
    private static ShaderMemo MemoSlot(ShaderMemo[] table, object program) => table[System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(program) & 63];

    private static bool MemoHit(ShaderMemo shaderMemo, object program, ulong extra, GxmTextureDesc[] tex, uint used)
    {
        if (!ReferenceEquals(shaderMemo.Program, program) || shaderMemo.Extra != extra || shaderMemo.Entry == null)
        {
            return false;
        }

        for (uint u = used & 0xFFFF; u != 0; u &= u - 1)
        {
            int i = System.Numerics.BitOperations.TrailingZeroCount(u);
            if (shaderMemo.Formats[i] != tex[i].Format)
            {
                return false;
            }
        }
        return true;
    }

    private static void MemoStore(ShaderMemo shaderMemo, object program, ulong extra, GxmTextureDesc[] tex, uint used, object entry)
    {
        shaderMemo.Program = program;
        shaderMemo.Extra = extra;
        shaderMemo.Entry = entry;
        for (uint u = used & 0xFFFF; u != 0; u &= u - 1)
        {
            int i = System.Numerics.BitOperations.TrailingZeroCount(u);
            shaderMemo.Formats[i] = tex[i].Format;
        }
    }

    private VsEntry GetVertexShader(DrawCommand d)
    {
        _clipZwSlot = -1;
        if (_clipOn)
        {
            _clipDrawVs = d.VertexProgram.Info.Program.Hash;
        }

        GxmVertexProgram gxmVertexProgram = d.VertexProgram;
        // the cache key is computed without building the hints (thousands of draws per frame hit the cache)
        uint mask = VertexVaryingMask(d);
        uint fragmentClip = FragmentClip(d);
        // the memo keys on the mask and the clip only: draws with a ForGles texture coordinate remap (rare) take the keyed lookup
        if (d.FragmentProgram.TexcoordRemap != 0)
        {
            return GetVertexShaderKeyed(d, gxmVertexProgram, mask, fragmentClip);
        }

        ulong drawState = mask | (ulong)fragmentClip << 32;
        ShaderMemo memo = MemoSlot(_vsMemo, gxmVertexProgram);
        if (s_shaderMemoOn && MemoHit(memo, gxmVertexProgram, drawState, d.VertexTextures, gxmVertexProgram.Info.TexturesUsed))
        {
            return (VsEntry)memo.Entry!;
        }

        VsEntry found = GetVertexShaderKeyed(d, gxmVertexProgram, mask, fragmentClip);
        if (s_shaderMemoOn)
        {
            MemoStore(memo, gxmVertexProgram, drawState, d.VertexTextures, gxmVertexProgram.Info.TexturesUsed, found);
        }

        return found;
    }

    private VsEntry GetVertexShaderKeyed(DrawCommand d, GxmVertexProgram gxmVertexProgram, uint mask, uint fragmentClip)
    {
        ulong hk = HintKey(d.VertexTextures, gxmVertexProgram.Info.TexturesUsed, gxmVertexProgram.Attributes, gxmVertexProgram.Streams, 0, varyingMask: mask, scaledPointSize: gxmVertexProgram.Info.Program.WritesPointSize,
            texcoordRemap: d.FragmentProgram.TexcoordRemap, fragmentClip: fragmentClip);
        if (_vsCache.TryGetValue((gxmVertexProgram, hk), out VsEntry? vsEntry))
        {
            return vsEntry;
        }

        Func<DrawCommand, uint, ShaderHints> hints = fragmentClip != 0 ? WithFragmentClipHints(VertexHints, fragmentClip) : VertexHints;
        ModuleEntry moduleEntry = GetModule(gxmVertexProgram.Info.Program, hk, hints, d, mask);
        vsEntry = new VsEntry { Module = moduleEntry.Module, Gen = moduleEntry.Gen, Origin = moduleEntry.Origin, Failed = moduleEntry.Module.Handle == 0 || moduleEntry.Gen == null, ProgramHash = gxmVertexProgram.Info.Program.Hash, HintKey = hk, Vp = gxmVertexProgram };
        if (moduleEntry.Gen != null)
        {
            BuildVertexInput(gxmVertexProgram, moduleEntry.Gen, vsEntry);
        }

        _vsCache[(gxmVertexProgram, hk)] = vsEntry;
        _fNewShaders++;
        if (DebugMode.Enabled)
        {
            DbgVertexShader(vsEntry, d);
        }

        return vsEntry;
    }

    /// <param name="fetchInput">the variant whose programmable blending reads the input attachment</param>
    /// <param name="tileWord1">the variant that keeps the second output register word in the tile-word attachment</param>
    /// <param name="fetchSingle">with <paramref name="fetchInput"/>: the single-sampled input attachment variant</param>
    private FsEntry GetFragmentShader(DrawCommand d, bool fetchInput = false, bool tileWord1 = false, bool fetchSingle = false, bool floatBits = false,
        bool interlock = false)
    {
        GxmFragmentProgram gxmFragmentProgram = d.FragmentProgram;
        uint colorFormat = _renderTarget?.ColorFormat ?? 0;
        uint fragmentClip = FragmentClip(d);
        // the plain variant only (the fetch and tile-word variants are rarer); render-target reinterpretation hints depend
        // on the textures' memory, not only their formats: no memo above native resolution
        if (!s_shaderMemoOn || _resScale > 1f || fetchInput || tileWord1 || fetchSingle || floatBits || interlock)
        {
            return GetFragmentShaderKeyed(d, gxmFragmentProgram, colorFormat, fetchInput, tileWord1, fetchSingle, floatBits, interlock, fragmentClip);
        }

        ulong drawState = colorFormat | (ulong)fragmentClip << 32;
        ShaderMemo memo = MemoSlot(_fsMemo, gxmFragmentProgram);
        if (MemoHit(memo, gxmFragmentProgram, drawState, d.FragmentTextures, gxmFragmentProgram.Info.TexturesUsed))
        {
            return (FsEntry)memo.Entry!;
        }

        FsEntry found = GetFragmentShaderKeyed(d, gxmFragmentProgram, colorFormat, false, false, false, fragmentClip: fragmentClip);
        MemoStore(memo, gxmFragmentProgram, drawState, d.FragmentTextures, gxmFragmentProgram.Info.TexturesUsed, found);
        return found;
    }

    /// <summary>The hints with the render-target reinterpretation. A separate method: a lambda in the caller captured its
    /// locals, and C# allocates such a closure at the method's entry, on every draw's cache lookup.</summary>
    private static Func<DrawCommand, uint, ShaderHints> WithRtReinterpretHints(Func<DrawCommand, uint, ShaderHints> plain, uint[] rtBits) =>
        (dd, cf) => WithRtReinterpret(plain(dd, cf), rtBits);

    /// <summary>The hints of a draw whose clip distances are varyings (<see cref="FragmentClip"/>); a separate method for
    /// the same reason.</summary>
    private static Func<DrawCommand, uint, ShaderHints> WithFragmentClipHints(Func<DrawCommand, uint, ShaderHints> plain, uint fragmentClip) =>
        (dd, extra) => plain(dd, extra) with { FragmentClip = fragmentClip };

    /// <summary>The texture units a program's shader reads as cubes: the ones its parameters name and
    /// the ones a program without symbols reads with three coordinates (but for a unit with a reinterpreted render target, which stays 2D), as ShaderGenerator declares them.</summary>
    private uint CubeSamplersOf(GxmProgramInfo info, uint[]? rtBits)
    {
        uint unnamed = info.Program.UnnamedCubeSamplers;
        for (int unit = 0; unnamed != 0 && unit < (rtBits?.Length ?? 0); unit++)
        {
            if ((rtBits![unit] & ShaderGenerator.RtReinterpretFlag) != 0)
            {
                unnamed &= ~(1u << unit);
            }
        }

        return info.CubeSamplers | unnamed;
    }

    private FsEntry GetFragmentShaderKeyed(DrawCommand d, GxmFragmentProgram gxmFragmentProgram, uint colorFormat, bool fetchInput, bool tileWord1, bool fetchSingle,
        bool floatBits = false, bool interlock = false, uint fragmentClip = 0)
    {
        // above native: textures that reinterpret a render target are sampled at the native texel mapping
        uint[]? rtBits = RtReinterpretHints(d.FragmentTextures, gxmFragmentProgram.Info.TexturesUsed);
        bool halfImage = interlock && HalfTileOpen; // the storage image is the open run's (VulkanRenderer.HalfTile.cs)
        ulong hk = HintKey(d.FragmentTextures, gxmFragmentProgram.Info.TexturesUsed, null, null, colorFormat, fetchInput, NativeOutputFormat(gxmFragmentProgram), tileWord1, fetchSingle, rtBits: rtBits,
            floatBits: floatBits, interlock: interlock, fragmentClip: fragmentClip, interlockSrgb: interlock && _rtGamma,
            interlockSamples: interlock && _multisampled, halfImage: halfImage);
        if (_fsCache.TryGetValue((gxmFragmentProgram, hk), out FsEntry? fsEntry))
        {
            return fsEntry;
        }

        Func<DrawCommand, uint, ShaderHints> hints = (fetchInput, tileWord1) switch
        {
            (true, false) when fetchSingle => FragmentHintsInputFetchSingle,
            (true, true) => FragmentHintsInputFetchTileWord1,
            (false, true) => FragmentHintsTileWord1,
            (true, false) => FragmentHintsInputFetch,
            _ when halfImage => FragmentHintsInterlockHalf,
            _ when interlock && _multisampled => _rtGamma ? FragmentHintsInterlockSrgbSamples : FragmentHintsInterlockSamples,
            _ when interlock && _rtGamma => FragmentHintsInterlockSrgb,
            _ when interlock => FragmentHintsInterlock,
            _ when floatBits => FragmentHintsFloatBits,
            _ => FragmentHints,
        };
        if (rtBits != null)
        {
            hints = WithRtReinterpretHints(hints, rtBits);
        }

        if (fragmentClip != 0)
        {
            hints = WithFragmentClipHints(hints, fragmentClip);
        }

        ModuleEntry moduleEntry = GetModule(gxmFragmentProgram.Info.Program, hk, hints, d, colorFormat);
        fsEntry = new FsEntry { Module = moduleEntry.Module, Gen = moduleEntry.Gen, Origin = moduleEntry.Origin, Failed = moduleEntry.Module.Handle == 0 || moduleEntry.Gen == null, ProgramHash = gxmFragmentProgram.Info.Program.Hash, HintKey = hk, CubeSamplers = CubeSamplersOf(gxmFragmentProgram.Info, rtBits) };
        _fsCache[(gxmFragmentProgram, hk)] = fsEntry;
        _fNewShaders++;
        if (DebugMode.Enabled)
        {
            DbgFragmentShader(fsEntry, d, fetchInput);
        }

        return fsEntry;
    }

    private static Format RawAttributeFormat(int size, int count) => (size, count) switch
    {
        (1, 1) => Format.R8Uint,
        (1, 2) => Format.R8G8Uint,
        (1, 3) => Format.R8G8B8Uint,
        (1, _) => Format.R8G8B8A8Uint,
        (2, 1) => Format.R16Uint,
        (2, 2) => Format.R16G16Uint,
        (2, 3) => Format.R16G16B16Uint,
        (2, _) => Format.R16G16B16A16Uint,
        (_, 1) => Format.R32Uint,
        (_, 2) => Format.R32G32Uint,
        (_, 3) => Format.R32G32B32Uint,
        _ => Format.R32G32B32A32Uint,
    };

    private void BuildVertexInput(GxmVertexProgram gxmVertexProgram, GeneratedShader gen, VsEntry e) => BuildVertexInput(gxmVertexProgram.Attributes, gxmVertexProgram.Streams, gen, e);

    /// <summary>Vulkan vertex input of a vertex shader fed by these guest attributes/streams (also used for recorded pipelines).</summary>
    private void BuildVertexInput(GxmVertexAttribute[] attributes, GxmVertexStream[] streams, GeneratedShader gen, VsEntry e)
    {
        var bindings = new List<VertexInputBindingDescription>();
        var attrs = new List<VertexInputAttributeDescription>();
        uint streamMask = 0;
        bool needDummy = false;
        foreach (VertexInputInfo input in gen.VertexInputs)
        {
            GxmVertexAttribute gxmVertexAttribute = attributes.FirstOrDefault(x => x.RegIndex == input.RegIndex);
            bool found = attributes.Any(x => x.RegIndex == input.RegIndex);
            for (int l = 0; l < input.LocationCount; l++)
            {
                if (!found || gxmVertexAttribute.StreamIndex >= streams.Length)
                {
                    needDummy = true;
                    Format fmt = input.Kind switch
                    {
                        'i' => Format.R32G32B32A32Sint,
                        'u' => Format.R32G32B32A32Uint,
                        _ => Format.R32G32B32A32Sfloat
                    };
                    attrs.Add(new VertexInputAttributeDescription((uint)(input.Location + l), 16, fmt, 0));
                    continue;
                }
                if (input.RawSize > 0)
                {
                    // register-format attribute: raw unsigned integers of the parameter's size, stream format ignored
                    int rc = Math.Min(4, Math.Max(input.RawComponents - l * 4, 1));
                    Format rf = RawAttributeFormat(input.RawSize, rc);
                    if (!_core.SupportsVertexFormat(rf) && rc == 3)
                    {
                        rf = RawAttributeFormat(input.RawSize, 4);
                    }

                    attrs.Add(new VertexInputAttributeDescription((uint)(input.Location + l), gxmVertexAttribute.StreamIndex, rf, (uint)(gxmVertexAttribute.Offset + l * 4 * input.RawSize)));
                    streamMask |= 1u << gxmVertexAttribute.StreamIndex;
                    continue;
                }
                int remaining = Math.Max(gxmVertexAttribute.ComponentCount - l * 4, 1);
                int count = Math.Min(4, remaining);
                (Format format, int size) = Formats.Attribute(gxmVertexAttribute.Format, count, input.Kind);
                if (!_core.SupportsVertexFormat(format) && count == 3)
                {
                    (format, _) = Formats.Attribute(gxmVertexAttribute.Format, 4, input.Kind);
                }

                int compSize = size / count;
                attrs.Add(new VertexInputAttributeDescription((uint)(input.Location + l), gxmVertexAttribute.StreamIndex, format, (uint)(gxmVertexAttribute.Offset + l * 4 * compSize)));
                streamMask |= 1u << gxmVertexAttribute.StreamIndex;
            }
        }
        for (int s = 0; s < 16; s++)
        {
            if ((streamMask & (1u << s)) == 0)
            {
                continue;
            }

            GxmVertexStream gxmVertexStream = streams[s];
            bool instanced = gxmVertexStream.IndexSource is 2 or 3;
            bindings.Add(new VertexInputBindingDescription((uint)s, gxmVertexStream.Stride, instanced ? VertexInputRate.Instance : VertexInputRate.Vertex));
        }
        if (needDummy)
        {
            bindings.Add(new VertexInputBindingDescription(16, 0, VertexInputRate.Vertex));
        }

        e.Bindings = bindings.ToArray();
        e.Attributes = attrs.ToArray();
        e.LayoutHash = LayoutHash(e.Bindings, e.Attributes);
        e.StreamMask = streamMask;
        e.StreamEnds = null; // recomputed by the next draw
    }

    /// <summary>Identity of a vertex input layout (part of the pipeline key; the prewarm thread computes it from
    /// the recorded descriptions, so both must hash the same way).</summary>
    private static ulong LayoutHash(VertexInputBindingDescription[] bindings, VertexInputAttributeDescription[] attrs)
    {
        ulong h = System.IO.Hashing.XxHash64.HashToUInt64(MemoryMarshal.AsBytes(bindings.AsSpan()));
        return System.IO.Hashing.XxHash64.HashToUInt64(MemoryMarshal.AsBytes(attrs.AsSpan()), (long)h);
    }

    // =================================================================== pipelines

    /// <param name="TileWord1">0: no auxiliary attachment; 1: the scene's tile-word attachment (VulkanRenderer.TileWord1.cs)
    /// is attached at location 1 and left unwritten; 2: attached and written</param>
    private readonly record struct PipelineKey(ulong Vs, ulong Fs, ulong VertexLayout, Format ColorFormat, bool HasColor,
        bool Blend, byte ColorFunc, byte AlphaFunc, byte ColorSrc, byte ColorDst, byte AlphaSrc, byte AlphaDst, byte Mask,
        int TopologyClass, PolygonMode Polygon, SampleCountFlags Samples, ulong Static = 0, byte TileWord1 = 0, bool InputPass = false, bool Rtss = false,
        bool Interlock = false, bool DepthClamp = false);

    /// <summary>GPU-thread view of the pipelines (lock-free lookups on the draw path).</summary>
    private readonly Dictionary<PipelineKey, Pipeline> _pipelines = new();
    /// <summary>Every pipeline created (owner for destruction), shared with the prewarm thread.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PipelineKey, Pipeline> _sharedPipelines = new();
    private Pipeline _boundPipeline;
    private bool _pointsSeen;

    /// <summary>Whether the pipeline of fragment shader <paramref name="fragment"/> enables depth clamp: only when it
    /// writes its own depth (<see cref="VkCore.FragmentDepthClamp"/>).</summary>
    private bool FragmentDepthClamp(GeneratedShader? fragment)
    {
        return _core.FragmentDepthClamp && fragment?.WritesDepth == true;
    }

    private static int TopologyClass(PrimitiveTopology primitiveTopology) => primitiveTopology switch
    {
        PrimitiveTopology.PointList => 0,
        PrimitiveTopology.LineList or PrimitiveTopology.LineStrip => 1,
        _ => 2,
    };

    /// <summary>Whether GXM fans are drawn as triangle lists (<see cref="VkCore.TriangleFansAsLists"/>); tests set it to
    /// run a device without triangle fans on the software Vulkan device.</summary>
    internal bool TriangleFansAsLists
    {
        get => _core.TriangleFansAsLists;
        set => _core.TriangleFansAsLists = value;
    }

    /// <summary>A recorded or GXM-derived topology as this device draws it (fans as lists: <see cref="VkCore.TriangleFansAsLists"/>).</summary>
    private PrimitiveTopology DeviceTopology(PrimitiveTopology topology)
    {
        return _core.TriangleFansAsLists && topology == PrimitiveTopology.TriangleFan ? PrimitiveTopology.TriangleList : topology;
    }

    private Pipeline GetPipeline(in PipelineKey key, VsEntry vs, FsEntry fs, PrimitiveTopology topology)
    {
        if (_optimizedSeen != Volatile.Read(ref _optimizedReady))
        {
            SwapOptimizedPipelines(); // (VulkanRenderer.PipelineLibrary.cs)
        }

        if (_pipelines.TryGetValue(key, out Pipeline p))
        {
            return p;
        }

        p = ResolvePipeline(key, vs, fs, topology);
        // first use by the GPU thread in this session (whoever built it): pipelines.list keeps first-use order
        if (p.Handle != 0)
        {
            RecordPipeline(key, vs, fs, topology);
        }

        return p;
    }

    private Pipeline ResolvePipeline(in PipelineKey key, VsEntry vs, FsEntry fs, PrimitiveTopology topology)
    {
        Pipeline p;
        _fNewPipelines++;
        if (DebugMode.Enabled)
        {
            DbgPipeline(key, vs, fs, topology);
        }

        if (_sharedPipelines.TryGetValue(key, out p))
        {
            // compiled ahead of time by the prewarm thread
            _statPrewarmUsed++;
            _pipelines[key] = p;
            return p;
        }
        if (WaitPrefetchedPipeline(key, out p) || _sharedPipelines.TryGetValue(key, out p)) // (a worker may finish between the lookups)
        {
            _pipelines[key] = p;
            return p;
        }
        // claim the key so a prefetch worker does not start the same pipeline while this thread builds it
        ManualResetEventSlim? claim = null;
        if (_asyncPipelines || _rebuildActive) // (the boot rebuild builds recorded pipelines on workers too)
        {
            claim = new ManualResetEventSlim();
            if (!_pipelineInflight.TryAdd(key, claim))
            {
                claim = null;
                if (WaitPrefetchedPipeline(key, out p))
                {
                    _pipelines[key] = p;
                    return p;
                }
            }
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        NoteGpuThreadPipelineKind(key);
        NoteGpuThreadPipelinePrediction(fs.ProgramHash);
        _gpuThreadPipelineLog.NoteBuilt(key, fs.ProgramHash, t0);
        if (DebugMode.Enabled)
        {
            DbgGpuThreadPipeline(key, vs, fs);
        }

        // (interlock pipelines render in a depth-only render pass of their own: compiled whole)
        if (_pipelineLibrary && key.Static == 0 && !key.Interlock)
        {
            // linked from shader libraries instead of compiled whole; optimised in the background
            // (VulkanRenderer.PipelineLibrary.cs)
            Pipeline linked;
            try
            {
                linked = LinkPipeline(key, vs, fs.Module, topology, gpuThread: true);
            }
            catch
            {
                if (claim != null)
                {
                    _pipelineInflight.TryRemove(key, out _);
                    claim.Set();
                }

                throw;
            }

            if (claim != null && linked.Handle != 0)
            {
                _pipelineInflight.TryRemove(key, out _);
                claim.Set(); // after publishing (LinkPipeline published it)
            }

            if (linked.Handle != 0)
            {
                long linkTicks = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                FrameLedger.Add(FrameLedger.Cat.PipelineCreate, linkTicks);
                _frameStallTicks += linkTicks;
                _shaderPath.WaitedForDriver(linkTicks);
                _pipelines[key] = linked;
                return linked;
            }
        }

        // the speculative (program-load) pipeline jobs wait meanwhile: they would share the cores with this build
        Interlocked.Increment(ref _gpuThreadBuildingPipeline);
        DriverCacheAnswer cacheAnswer;
        try
        {
            p = CreatePipeline(key, vs.Module, fs.Module, vs.Bindings, vs.Attributes, topology, out cacheAnswer);
        }
        catch
        {
            if (claim != null)
            {
                _pipelineInflight.TryRemove(key, out _);
                claim.Set();
            }
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _gpuThreadBuildingPipeline);
        }
        long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        _statGpuPipelines++;
        FrameLedger.Add(FrameLedger.Cat.PipelineCreate, dt);
        _statGpuPipelineTicks += dt;
        _frameStallTicks += dt;
        _shaderPath.WaitedForDriver(dt);
        NoteStallWhat(PipelineName(in key) + " built on the GPU thread", dt);
        if (dt > _statGpuPipelineMaxTicks)
        {
            _statGpuPipelineMaxTicks = dt;
        }

        if (p.Handle != 0)
        {
            if (_sharedPipelines.TryAdd(key, p))
            {
                NotePipelineCreated(cacheAnswer);
            }
            else
            {
                // the prewarm thread finished the same pipeline meanwhile
                _vk.DestroyPipeline(_dev, p, null);
                p = _sharedPipelines[key];
            }
        }
        if (claim != null)
        {
            _pipelineInflight.TryRemove(key, out _);
            claim.Set();
        } // after publishing
        _pipelines[key] = p;
        return p;
    }

    /// <summary>Builds a graphics pipeline (thread-safe: also used by the prewarm thread).</summary>
    /// <param name="vertexOnly">rasterizer discard and no fragment shader: a measuring draw (VulkanRenderer.ClipZw.cs)</param>
    private Pipeline CreatePipeline(in PipelineKey key, ShaderModule vsModule, ShaderModule fsModule,
        VertexInputBindingDescription[] bindings, VertexInputAttributeDescription[] attributes, PrimitiveTopology topology, out DriverCacheAnswer cacheAnswer, bool vertexOnly = false)
    {
        Pipeline p;
        byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
        PipelineShaderStageCreateInfo* stages = stackalloc PipelineShaderStageCreateInfo[2];
        stages[0] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = vsModule, PName = entry };
        stages[1] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = fsModule, PName = entry };

        fixed (VertexInputBindingDescription* pb = bindings)
        fixed (VertexInputAttributeDescription* pa = attributes)
        {
            var vi = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = (uint)bindings.Length,
                PVertexBindingDescriptions = pb,
                VertexAttributeDescriptionCount = (uint)attributes.Length,
                PVertexAttributeDescriptions = pa,
            };
            var ia = new PipelineInputAssemblyStateCreateInfo { SType = StructureType.PipelineInputAssemblyStateCreateInfo, Topology = topology };
            var vpState = new PipelineViewportStateCreateInfo { SType = StructureType.PipelineViewportStateCreateInfo, ViewportCount = 1, ScissorCount = 1 };
            var rs = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo,
                PolygonMode = _core.FillModeNonSolid ? key.Polygon : PolygonMode.Fill,
                LineWidth = 1,
                CullMode = CullModeFlags.None,
                FrontFace = FrontFace.CounterClockwise,
                // off: the near plane clips, as GXM does (VkCore.DepthClamp); on for programs that write their own depth
                // (VkCore.FragmentDepthClamp); the vertex shader also clips the far plane
                DepthClampEnable = _core.DepthClamp || key.DepthClamp,
                RasterizerDiscardEnable = vertexOnly,
            };
            var ms = new PipelineMultisampleStateCreateInfo { SType = StructureType.PipelineMultisampleStateCreateInfo, RasterizationSamples = key.Samples };
            var ds = new PipelineDepthStencilStateCreateInfo { SType = StructureType.PipelineDepthStencilStateCreateInfo, DepthTestEnable = true, DepthWriteEnable = true, DepthCompareOp = CompareOp.LessOrEqual };
            // drivers with broken extended dynamic state: the draw's state is baked in (VulkanRenderer.StaticState.cs)
            ApplyStaticState(key.Static, ref ia, ref rs, ref ds);
            if (key.Static != 0)
            {
                Interlocked.Increment(ref _statPipelinesStatic);
            }

            if (StaticBias)
            {
                rs.DepthBiasEnable = true;
            }

            PipelineColorBlendAttachmentState* att = stackalloc PipelineColorBlendAttachmentState[2];
            att[0] = new PipelineColorBlendAttachmentState
            {
                BlendEnable = key.Blend,
                SrcColorBlendFactor = Formats.Factor(key.ColorSrc),
                DstColorBlendFactor = Formats.Factor(key.ColorDst),
                ColorBlendOp = Formats.Op(key.ColorFunc),
                SrcAlphaBlendFactor = Formats.Factor(key.AlphaSrc),
                DstAlphaBlendFactor = Formats.Factor(key.AlphaDst),
                AlphaBlendOp = Formats.Op(key.AlphaFunc),
                ColorWriteMask = Formats.Mask(key.Mask),
            };
            // the tile-word attachment (location 1): written only by programs that write the word, never blended
            bool tileWord = key.HasColor && key.TileWord1 != 0;
            att[1] = new PipelineColorBlendAttachmentState { ColorWriteMask = key.TileWord1 == 2 ? ColorComponentFlags.RBit : 0 };
            uint colorCount = key.HasColor ? tileWord ? 2u : 1u : 0u;
            // multisampled scenes and one-sample programmable-blending draws (VulkanRenderer.SingleFetch.cs) render in
            // render passes (input attachments for programmable blending)
            // (interlock draws, multisampled too, render in a depth-only render pass of their own: VulkanRenderer.Interlock.cs)
            bool msPass = (key.Samples != SampleCountFlags.Count1Bit || key.InputPass) && !key.Interlock;
            var cb = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = colorCount,
                PAttachments = att,
                // those render passes declare rasterization-order colour access when the device has it
                Flags = msPass && key.HasColor && _core.RasterizationOrderColor ? RoaaBlendFlag : 0
            };
            // viewport, scissor, line width, depth bias, stencil masks/reference and (unless a driver quirk bakes them
            // into the pipeline) cull mode, front face, topology, depth/stencil test state and depth bias enable
            DynamicState* dyn = stackalloc DynamicState[16];
            int dynCount = DrawDynamicStates(dyn, key.Static != 0);
            var dsi = new PipelineDynamicStateCreateInfo { SType = StructureType.PipelineDynamicStateCreateInfo, DynamicStateCount = (uint)dynCount, PDynamicStates = dyn };
            Format colorFormat = key.ColorFormat;
            Format* colorFormats = stackalloc Format[2] { colorFormat, TileWord1Format };
            var rendering = new PipelineRenderingCreateInfo
            {
                SType = StructureType.PipelineRenderingCreateInfo,
                ColorAttachmentCount = colorCount,
                PColorAttachmentFormats = colorFormats,
                DepthAttachmentFormat = _core.DepthFormat,
                StencilAttachmentFormat = _core.DepthFormat,
            };
            // without dynamic rendering single-sampled scenes are render passes too (VulkanRenderer.RenderPasses.cs)
            // pixel-interlock draws (no colour attachment) render in a depth-only render pass (VulkanRenderer.Interlock.cs)
            bool rpPass = !msPass && (UseRenderPasses || key.Interlock);
            var gci = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo,
                PNext = msPass || rpPass ? null : &rendering,
                RenderPass = msPass ? MsaaCompatPass(colorFormat, key.Samples, tileWord, key.Rtss)
                    : key.Interlock ? SinglePass(new SinglePassKey(Format.Undefined, false, AttachmentLoadOp.Load, AttachmentStoreOp.Store, Samples: key.Samples))
                    : rpPass ? SingleCompatPass(key.HasColor ? colorFormat : Format.Undefined, tileWord) : default,
                Subpass = 0,
                StageCount = vertexOnly ? 1u : 2u,
                PStages = stages,
                PVertexInputState = &vi,
                PInputAssemblyState = &ia,
                PViewportState = &vpState,
                PRasterizationState = &rs,
                PMultisampleState = &ms,
                PDepthStencilState = &ds,
                PColorBlendState = &cb,
                PDynamicState = &dsi,
                Layout = _pipelineLayout,
            };
            // the driver says whether the pipeline came from the title's cache (Vulkan 1.3); it may leave it unanswered
            var feedback = default(PipelineCreationFeedback);
            var feedbackInfo = new PipelineCreationFeedbackCreateInfo
            {
                SType = StructureType.PipelineCreationFeedbackCreateInfo,
                PNext = gci.PNext,
                PPipelineCreationFeedback = &feedback,
            };
            if (_core.Properties.ApiVersion >= Vk.Version13)
            {
                gci.PNext = &feedbackInfo;
            }

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            Result r = _vk.CreateGraphicsPipelines(_dev, _vkPipelineCache, 1, in gci, null, out p);
            cacheAnswer = DriverCacheAnswers.From(feedback.Flags);
            if (r == Result.Success && !vertexOnly) // (the report counts the pipelines of the scene)
            {
                _driverCacheReport.Record(cacheAnswer, System.Diagnostics.Stopwatch.GetTimestamp() - start);
            }

            if (r != Result.Success)
            {
                if (r == Result.ErrorDeviceLost)
                {
                    _deviceLost = true; // stops the background shader/pipeline work
                    Log.WarnOnce("pipeline-device-lost", "vkCreateGraphicsPipelines failed: device lost");
                    ReportDeviceLost("vkCreateGraphicsPipelines");
                }
                else
                {
                    Interlocked.Increment(ref _statFailedPipelines);
                    Log.Error($"vkCreateGraphicsPipelines failed: {r} (vertex program {key.Vs:X16}, fragment program {key.Fs:X16})");
                }

                p = default;
            }
        }
        return p;
    }

    private void DestroyPipelines()
    {
        DestroyPipelineLibraries();
        foreach (Pipeline p in _sharedPipelines.Values)
        {
            if (p.Handle != 0)
            {
                _vk.DestroyPipeline(_dev, p, null);
            }
        }

        // a module of the program load can be published under several keys (VulkanRenderer.ProgramLoad.cs)
        var destroyed = new HashSet<ulong>();
        foreach (ModuleEntry moduleEntry in _modules.Values)
        {
            if (moduleEntry.Module.Handle != 0 && destroyed.Add(moduleEntry.Module.Handle))
            {
                _vk.DestroyShaderModule(_dev, moduleEntry.Module, null);
            }
        }

        _vk.DestroyPipelineCache(_dev, _vkPipelineCache, null);
        _vk.DestroyPipelineLayout(_dev, _pipelineLayout, null);
        _vk.DestroyDescriptorSetLayout(_dev, _uboLayout, null);
        _vk.DestroyDescriptorSetLayout(_dev, _texLayoutV, null);
        _vk.DestroyDescriptorSetLayout(_dev, _texLayoutF, null);
        _vk.DestroyDescriptorSetLayout(_dev, _fbLayout, null);
        _core.DestroyBuffer(_dummyBuffer, _dummyBufferMem);
    }

    // =================================================================== draw

    private static (uint Min, uint Max) MinMaxIndex(uint addr, uint count, bool i32)
    {
        if (count == 0)
        {
            return (0, 0);
        }

        if (s_minMaxOld)
        {
            return MinMaxIndexOld(addr, count, i32);
        }

        return i32 ? MinMax(GuestMemory.ReadSpan<uint>(addr, (int)count)) : MinMax(GuestMemory.ReadSpan<ushort>(addr, (int)count));
    }

    /// <summary>The draw's lowest and highest index: brought from the kick of its held scene
    /// (Core/Gpu/GeometrySnapshot.IndexRange.cs), else found here.</summary>
    private static (uint Min, uint Max) IndexRangeOf(DrawCommand d)
    {
        if (d.TryGetIndexRange(out uint lowest, out uint highest))
        {
            IndexRangeStats.Carried(d.IndexCount);
            return (lowest, highest);
        }

        IndexRangeStats.Scanned(d.IndexCount);
        return MinMaxIndex(d.IndexAddress, d.IndexCount, d.Index32);
    }

    /// <summary>VITASHARP_MINMAX=old: the scalar scan of main b29e26a, for A/B runs on the phone.</summary>
    private static readonly bool s_minMaxOld = Environment.GetEnvironmentVariable(EnvVars.MinMaxScan)?.Trim() == "old";

    private static (uint Min, uint Max) MinMaxIndexOld(uint addr, uint count, bool i32)
    {
        uint max = 0, min = uint.MaxValue;
        if (i32)
        {
            ReadOnlySpan<uint> s = GuestMemory.ReadSpan<uint>(addr, (int)count);
            foreach (uint v in s)
            {
                if (v > max)
                {
                    max = v;
                }

                if (v < min)
                {
                    min = v;
                }
            }
        }
        else
        {
            ReadOnlySpan<ushort> s = GuestMemory.ReadSpan<ushort>(addr, (int)count);
            foreach (ushort v in s)
            {
                if (v > max)
                {
                    max = v;
                }

                if (v < min)
                {
                    min = v;
                }
            }
        }
        return (min, max);
    }

    /// <summary>Lowest and highest value, 128 bits at a time (the scalar loop was ~2% of the GPU worker on the phone).
    /// Not generic: Mono's AOT compiler left a generic-math version to the JIT.</summary>
    public static (uint Min, uint Max) MinMax(ReadOnlySpan<ushort> s)
    {
        uint min = ushort.MaxValue, max = 0;
        int i = 0;
        if (System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated && s.Length >= 16)
        {
            var vmin = System.Runtime.Intrinsics.Vector128.Create(ushort.MaxValue);
            Vector128<ushort> vmax = System.Runtime.Intrinsics.Vector128<ushort>.Zero;
            for (; i <= s.Length - 8; i += 8)
            {
                var v = System.Runtime.Intrinsics.Vector128.Create(s.Slice(i, 8));
                vmin = System.Runtime.Intrinsics.Vector128.Min(vmin, v);
                vmax = System.Runtime.Intrinsics.Vector128.Max(vmax, v);
            }
            for (int k = 0; k < 8; k++)
            {
                min = Math.Min(min, vmin[k]);
                max = Math.Max(max, vmax[k]);
            }
        }
        for (; i < s.Length; i++)
        {
            uint v = s[i];
            if (v < min)
            {
                min = v;
            }

            if (v > max)
            {
                max = v;
            }
        }
        return (min, max);
    }

    /// <inheritdoc cref="MinMax(ReadOnlySpan{ushort})"/>
    public static (uint Min, uint Max) MinMax(ReadOnlySpan<uint> s)
    {
        uint min = uint.MaxValue, max = 0;
        int i = 0;
        if (System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated && s.Length >= 8)
        {
            var vmin = System.Runtime.Intrinsics.Vector128.Create(uint.MaxValue);
            Vector128<uint> vmax = System.Runtime.Intrinsics.Vector128<uint>.Zero;
            for (; i <= s.Length - 4; i += 4)
            {
                var v = System.Runtime.Intrinsics.Vector128.Create(s.Slice(i, 4));
                vmin = System.Runtime.Intrinsics.Vector128.Min(vmin, v);
                vmax = System.Runtime.Intrinsics.Vector128.Max(vmax, v);
            }
            for (int k = 0; k < 4; k++)
            {
                min = Math.Min(min, vmin[k]);
                max = Math.Max(max, vmax[k]);
            }
        }
        for (; i < s.Length; i++)
        {
            uint v = s[i];
            if (v < min)
            {
                min = v;
            }

            if (v > max)
            {
                max = v;
            }
        }
        return (min, max);
    }

    /// <summary>Draw number within the presented frame (debug: VITASHARP_DEBUG_TEX0=id paints it, the draw trace logs it).</summary>
    private int _drawSerial;

    private readonly HashSet<(uint, Format)> _rawLogged = new();
    private readonly HashSet<uint> _storedComponentLogged = new();
    private readonly Dictionary<Format, bool> _rawFormatOk = new();

    private void DrawCore(DrawCommand d)
    {
        _drawSerial++;
        if (_traceManual)
        {
            _traceDrawId++;
        }

        if (!_inScene || d.IndexCount == 0)
        {
            return;
        }

        if (d.FragmentProgram.IsMaskUpdate && _diagActive != null && (_traceManual || _traceFrame == _presentCount))
        {
            TraceLine($"[draw] id={NextDrawId - 1} f={_presentCount} mask update (not rendered): prim={d.PrimitiveType} n={d.IndexCount}x{d.InstanceCount} " +
                      $"st={StencilText(d.State.Front.Stencil)}/{StencilText(d.State.Back.Stencil)} clip={d.State.RegionClipMode}[{d.State.ClipMinX},{d.State.ClipMinY}-{d.State.ClipMaxX},{d.State.ClipMaxY}]");
        }

        if (d.FragmentProgram.IsMaskUpdate || d.FragmentProgram.Info == null)
        {
            return;
        }

        DrawState drawState = d.State;
        if (drawState.RegionClipMode == 1)
        {
            return; // clip everything
        }

        RetireWhatTheGpuFinished();
        BeginFrameIfNeeded();
        long stall0 = _frameStallTicks;
        ProfStart();

        VsEntry vs = GetVertexShader(d);
        FsEntry fs = GetFragmentShader(d);
        TraceSnapshot(d);
        if (_traceManual || _traceFrame == _presentCount || (_renderTarget != null && s_traceRtAddrs.Contains(_renderTarget.Address)))
        {
            TraceDraw(d, vs, fs);
        }

        if (_drawRing != null)
        {
            DrawRingDraw(d, vs, fs);
        }

        NoteProgramUse(d);
        ProfMark(ProfPhase.Shader);
        if (vs.Failed || fs.Failed)
        {
            return;
        }

        // ---- textures (may need to leave the render pass)
        SetDrawArea(in drawState, d, vs.Gen);
        if (UsesMissingTextureUnit(d.VertexProgram.Info.TexturesUsed, _texUnitsV, d.VertexProgram.Info.Program.Hash) || UsesMissingTextureUnit(d.FragmentProgram.Info.TexturesUsed, _texUnitsF, d.FragmentProgram.Info.Program.Hash))
        {
            return;
        }
        // a texture of the scene's own depth may be read in place when the draw can render in a read-only depth fetch
        // pass (VulkanRenderer.SingleFetch.cs): decided before the textures are resolved
        _feedbackUsed = false;
        _feedbackAllowed = DepthFeedback && !drawState.Front.DepthWrite && SingleFetchPossible() && !_supersampled && SceneScale == 1
            && fs.Gen!.RawColorBits == 0 && fs.Gen.TileWord1 == 0;
        DescriptorSet vSet = BuildTextureSet(_texLayoutV, d.VertexTextures, d.VertexProgram.Info.TexturesUsed, CubeSamplersOf(d.VertexProgram.Info, null));
        DescriptorSet fSet = BuildTextureSet(_texLayoutF, d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed, fs.CubeSamplers);
        ProfMark(ProfPhase.TexSets);
        _feedbackAllowed = false;
        // programmable blending in a multisampled render pass reads the attachment itself (input attachment);
        // raw integer outputs (integer attachment view) and VITASHARP_MSAA_FETCH=copy use a copy of the samples
        // the second output register word a one-word native colour leaves in the tile: the first program of the scene
        // that writes it attaches the tile-word attachment; from then on the programs that use it read/write it there
        if (fs.Gen!.TileWord1 != 0 && !_tw1Active && (fs.Gen.TileWord1 & TileWord1Use.Writes) != 0 && fs.Gen.RawColorBits == 0)
        {
            ActivateTileWord1();
        }

        // a render-to-single-sampled MSAA scene keeps no samples outside tile memory: a draw that reads them
        // (programmable blending, the tile word) or writes raw bits continues the scene on the multisampled image
        if (_multisampled && _msRtss && (fs.Gen!.UsesFragColor || _tw1Active || fs.Gen.RawColorBits != 0))
        {
            DemoteRtss(fs.Gen.UsesFragColor ? "programmable blending" : _tw1Active ? "tile word" : "raw outputs");
        }

        bool tw1 = _tw1Active && fs.Gen!.TileWord1 != 0 && fs.Gen.RawColorBits == 0;
        bool inputFetch = (fs.Gen!.UsesFragColor || tw1) && _multisampled && _msaaInputFetch && fs.Gen.RawColorBits == 0;
        PrimitiveTopology topology = Formats.Topology(d.PrimitiveType, _core.TriangleFansAsLists);
        if (topology == PrimitiveTopology.PointList && !_pointsSeen)
        {
            _pointsSeen = true; // once per renderer: tells whether a game draws point sprites (their size follows res_multiplier)
            Log.Info($"[gpu] first point-list draw: vertex program {d.VertexProgram.Info.Program.Hash:X16} {(d.VertexProgram.Info.Program.WritesPointSize ? "writes the point size" : "has no point size (1 pixel)")}, scene scale {SceneScale}");
        }
        // a small programmable-blending draw in a one-sample scene: rendered in its own render pass that reads the
        // surface as an input attachment, piece by piece (FetchSplitDraw; VulkanRenderer.SingleFetch.cs)
        // (any size with rasterization-order access, VITASHARP_FETCH_LARGE: no pieces needed)
        // with pixel interlock a programmable-blending draw of any size reads and writes the surface as a storage image
        // in primitive order, whole (VulkanRenderer.Interlock.cs); the fetch pass below covers the rest
        _fetchSplitSingle = false;
        _fetchSplitLarge = false;
        byte interlockMask = !drawState.Front.FragmentEnabled || d.FragmentProgram.Info.Program.IsOutputUndefined ? (byte)0 : (byte)(d.FragmentProgram.Blend?.ColorMask ?? 0xF);
        // half-float output registers on an 8-bit surface: the draws that read them back keep them in an image of their
        // own (VulkanRenderer.HalfTile.cs); everything below renders into it while such a run is open
        UpdateHalfTile(d, fs, interlockMask);
        // (in a multisampled scene the draw takes sample interlock instead of the input attachment or the copy)
        bool interlock = !tw1 && fs.Gen.UsesFragColor && !_feedbackUsed && (_multisampled ? _renderTarget != null && _depth != null && !_tw1Active : SingleFetchPossible())
            && (!inputFetch || _multisampled) && InterlockDraw(interlockMask, fs.Gen);
        inputFetch &= !interlock;
        // (a program that reads and writes the pixel's words unconverted renders in the fetch pass through the surface's
        // unsigned view: its words come back exact and in primitive order; before, it read a copy taken before the draw)
        // (a draw of more than FetchSplitMax pieces too, up to FETCH_SPLIT_LARGE_MAX: without interlock or rasterization
        // order the pieces are the only ordered read; the copy from before the draw left every overlapped pixel read
        // once, TestGame fetch_overlap_large; past FETCH_SPLIT_LARGE_MAX the draw reads the copy, as before past 256)
        bool singleFetch = !interlock && !inputFetch && !tw1 && fs.Gen.UsesFragColor && (fs.Gen.RawColorBits == 0 || RawSingleFetch(fs.Gen)) && SingleFetchPossible()
            && (FetchLarge || FetchSplitDraw(d, topology, FETCH_SPLIT_LARGE_MAX));
        bool singleLarge = !singleFetch && _fetchSplitLarge;
        _fetchSplitLarge = false;
        // a draw that renders in a fetch pass without reading the colour: it reads the scene's depth in place, or the
        // scene's open fetch pass takes it instead of ending (VITASHARP_FETCH_PASS_JOIN)
        bool passDraw = !interlock && (singleFetch || _feedbackUsed
            || FetchPassJoin && !inputFetch && !tw1 && fs.Gen.RawColorBits == 0 && SingleFetchPossible()
               && FetchPassContinues(_rtAttachFormat, drawState.Front.DepthWrite, false));
        // a small programmable-blending draw of a multisampled scene that reads copies of the samples
        // (VITASHARP_MSAA_FETCH=copy): drawn piece by piece, each piece reading a new copy (what the earlier pieces drew)
        bool copySplit = _multisampled && !interlock && !inputFetch && !tw1 && fs.Gen.UsesFragColor && fs.Gen.RawColorBits == 0 && FetchSplitDraw(d, topology, FetchSplitMax);
        // a multisampled draw that reads the attachment itself: in pieces with barriers between them, unless the
        // device orders the reads (rasterization-order access); up to FETCH_SPLIT_LARGE_MAX pieces, as the one-sample
        // fetch pass (past it the draw is drawn whole, as before past 256)
        bool inputSplit = inputFetch && !_core.RasterizationOrderColor && FetchSplitDraw(d, topology, FETCH_SPLIT_LARGE_MAX);
        bool inputLarge = inputFetch && !inputSplit && _fetchSplitLarge;
        if (fs.Gen.UsesFragColor)
        {
            if ((singleLarge || inputLarge) && TracingThisFrame)
            {
                // F8 draws.txt: too many pieces for the split: the draw reads the copy from before it (one sample) or
                // the attachment without order (multisampled)
                TraceLine(FetchPiecesLine(NextDrawId - 1, FETCH_SPLIT_LARGE_MAX + 1, inputLarge));
            }

            // F8 targets.txt: the path this draw reads the colour through (VulkanRenderer.ColourReadPath.cs); one
            // primitive alone reads nothing of its own draw
            bool ordered = singleFetch || copySplit || (inputFetch && (_core.RasterizationOrderColor || inputSplit)) || _fetchSplitSingle;
            NoteColourRead(ClassifyColourRead(interlock, ordered, inputFetch));
        }

        if (inputFetch || tw1 || singleFetch || interlock)
        {
            fs = GetFragmentShader(d, fetchInput: inputFetch || singleFetch, tileWord1: tw1, fetchSingle: singleFetch, interlock: interlock);
            if (fs.Failed)
            {
                return;
            }

            if (((singleFetch && !_core.RasterizationOrderColor) || inputSplit) && TracingThisFrame)
            {
                // F8 draws.txt: the draw is drawn piece by piece with a barrier in between (large = more pieces than
                // the copy path splits, FetchSplitMax)
                TraceLine(FetchPiecesLine(NextDrawId - 1, _fetchPieces.Count));
            }

            if (interlock && TracingThisFrame)
            {
                // F8 draws.txt: the draw blends through pixel interlock; tests=early: depth/stencil before the colour
                // store, late: after it (the program discards or writes its depth: an occluded fragment still blends)
                TraceLine($"[interlock] id={NextDrawId - 1} tests={(fs.Gen?.InterlockEarlyTests == true ? "early" : "late")}");
            }
        }
        DescriptorSet fbSet = interlock ? BuildInterlockSet(fs.Gen!) : inputFetch ? BuildMsaaInputFetchSet(tw1)
            : singleFetch ? BuildSingleInputFetchSet(fs.Gen!.RawColorBits != 0 ? RawAttachmentFormat(_renderTarget!.Format, fs.Gen.RawColorBits) : _rtAttachFormat)
            : fs.Gen!.UsesFragColor || tw1 ? BuildFramebufferFetchSet(tw1, fs.Gen.FetchesRawWords) : _emptyFbSet ??= BuildEmptyFbSet();

        ProfMark(ProfPhase.Texture);
        // ---- pipeline
        // (an interlock draw writes the colour from its shader: its pipeline has no colour attachment)
        bool hasColor = _renderTarget != null && !interlock;
        GxmBlendInfo? blend = d.FragmentProgram.Blend;
        bool fragEnabled = drawState.Front.FragmentEnabled;
        // a program flagged OUTPUT_UNDEFINED writes no colour: its (uninitialised) output must not reach the surface, as
        // in Vita3K (Tearaway draws its stencil masks with such an empty program: the screen filled with random noise)
        byte mask = !fragEnabled || d.FragmentProgram.Info.Program.IsOutputUndefined ? (byte)0 : blend?.ColorMask ?? 0xF;
        // a fragment program that reads the current framebuffer colour carries its blend in the shader itself (the
        // shader patcher compiles the blend info into USSE code): the fixed-function blend must not be applied on top
        bool blendOn = blend is { } bi && !fs.Gen!.UsesFragColor && !(bi.ColorFunc == 0 && bi.AlphaFunc == 0) && !(bi.ColorSrc == 1 && bi.ColorDst == 0 && bi.AlphaSrc == 1 && bi.AlphaDst == 0);
        // a float colour joins a rendering that raw-bit programs keep open on the surface's integer view (FloatBitsJoin)
        if (FloatBitsJoinPossible(fs, blendOn, hasColor, passDraw || tw1 || inputFetch))
        {
            FsEntry bitsFs = GetFragmentShader(d, floatBits: true);
            if (!bitsFs.Failed && bitsFs.Gen!.RawColorBits == 32)
            {
                fs = bitsFs;
                _statFloatBitsDraws++;
            }
        }

        if (FragmentClip(d) != 0)
        {
            _statFragmentClipDraws++;
        }

        // raw register bits go through an integer view of the surface (exact bits; integer attachments do not blend)
        Format attachFormat = _rtAttachFormat;
        bool raw = hasColor && fs.Gen!.RawColorBits != 0;
        if (_stencilPlaneToStamp != null)
        {
            StampStencilPlane(); // VulkanRenderer.StencilMemory.cs
        }

        if (_renderTarget is { Scale: < 1f } scaled && ReadsPixelPosition(fs.Gen!)) // VulkanRenderer.ResScale.cs
        {
            CountScaledPositionDraw(scaled, fs);
            if (fs.Gen!.WritesMemory)
            {
                KeepTargetNative(scaled);
            }
        }

        if (raw)
        {
            attachFormat = RawAttachmentFormat(_renderTarget!.Format, fs.Gen!.RawColorBits);
            if (attachFormat == Format.Undefined)
            {
                Log.WarnOnce($"raw-out-{_renderTarget.Format}-{fs.Gen.RawColorBits}", $"[gpu] raw {fs.Gen.RawColorBits}-bit fragment output on render target 0x{_renderTarget.Address:X8} fmt 0x{_renderTarget.ColorFormat:X8} ({_renderTarget.Format}) has no integer view: draw skipped");
                return;
            }
            if (!_rawFormatOk.TryGetValue(attachFormat, out bool ok))
            {
                _rawFormatOk[attachFormat] = ok = _core.SupportsUnblendedColorAttachment(attachFormat);
            }

            if (ok && _multisampled && (_core.ImageSampleCounts(attachFormat, ImageUsageFlags.ColorAttachmentBit) & _msSamples) == 0)
            {
                Log.WarnOnce($"raw-ms-{attachFormat}-{_msSamples}", $"[gpu] {attachFormat} cannot be multisampled ({_msSamples}) on this GPU: raw fragment outputs in MSAA scenes skipped");
                return;
            }
            if (!ok)
            {
                Log.WarnOnce($"raw-att-{attachFormat}", $"[gpu] {attachFormat} is not a colour attachment format on this GPU: raw fragment outputs skipped");
                return;
            }
            blendOn = false;
            if (_rawLogged.Add((_renderTarget.Address, attachFormat)))
            {
                Log.Info($"[gpu] render target 0x{_renderTarget.Address:X8} {_renderTarget.Width}x{_renderTarget.Height} fmt 0x{_renderTarget.ColorFormat:X8}: raw {fs.Gen.RawColorBits}-bit fragment outputs written through a {attachFormat} view");
            }
        }
        // a surface format the GPU renders but cannot blend (32-bit float on Mali): the draw is drawn unblended
        if (blendOn && !raw && hasColor && !BlendSupported(attachFormat))
        {
            Log.WarnOnce($"noblend-{attachFormat}", $"[gpu] {attachFormat} cannot blend on this GPU: blended draws into render target 0x{_renderTarget!.Address:X8} drawn without blending");
            blendOn = false;
        }
        byte tw1Key = !_tw1Active ? (byte)0 : tw1 && mask != 0 && (fs.Gen!.TileWord1 & TileWord1Use.Writes) != 0 ? (byte)2 : (byte)1;
        // a one-component surface storing green or alpha: its mask bit and blend act on the host image's red channel
        if (hasColor && GxmColorSurface.StoredComponent(_renderTarget!.ColorFormat) is var stored && stored != GxmColorSurface.Red)
        {
            (mask, blend) = GxmColorSurface.HostBlend(stored, mask, blend);
            if (_storedComponentLogged.Add(_renderTarget.Address))
            {
                Log.Info($"[gpu] render target 0x{_renderTarget.Address:X8} {_renderTarget.Width}x{_renderTarget.Height} fmt 0x{_renderTarget.ColorFormat:X8}: one-component surface storing the fragment {(stored == GxmColorSurface.Alpha ? "alpha" : "green")}, written to the red channel of the host image ({_renderTarget.Format}) with that component's mask bit and blend");
            }
        }
        var key = new PipelineKey(vs.Module.Handle, fs.Module.Handle, vs.LayoutHash, attachFormat, hasColor,
            blendOn, blend?.ColorFunc ?? 0, blend?.AlphaFunc ?? 0, blend?.ColorSrc ?? 1, blend?.ColorDst ?? 0, blend?.AlphaSrc ?? 1, blend?.AlphaDst ?? 0,
            mask, TopologyClass(topology), Formats.Polygon(drawState.Front.PolygonMode), SceneSamples, StaticStateKey(in drawState, topology), tw1Key, passDraw, _multisampled && _msRtss,
            interlock, FragmentDepthClamp(fs.Gen));
        Pipeline pipeline = GetPipeline(key, vs, fs, topology);
        if (_frameStallTicks != stall0)
        {
            NoteDrawStall(d, mask, tw1Key, fs.Gen!.UsesFragColor || tw1, _frameStallTicks - stall0);
        }

        ProfMark(ProfPhase.Pipeline);
        if (pipeline.Handle == 0)
        {
            return;
        }

        // an F8 capture measures the z/w range of this draw with a second, unrasterized draw (VulkanRenderer.ClipZw.cs)
        Pipeline measuringPipeline = _clipZwOn ? ClipZwPipelineOf(d, in key, vs, topology) : default;

        // ---- geometry upload
        int indexSize = d.Index32 ? 4 : 2;
        (uint minIndex, uint maxIndex) = IndexRangeOf(d);
        ProfMark(ProfPhase.GeoMinMax);
        // per-vertex streams are uploaded from the lowest index used, the draw rebased with vertexOffset (meshes drawn in
        // pieces out of one big vertex buffer uploaded it whole for every piece: F1 2011's races copied tens of MB per
        // frame); not when the program reads the vertex index itself (gl_VertexIndex includes the offset)
        uint firstVertex = minIndex > 0 && (d.VertexProgram.Info.Program.Flags & Core.Gxm.Shader.GxpProgram.FlagIndexUsed) == 0 ? minIndex : 0;
        // (a device that loses draws with a negative offset gets the indices rewritten instead: GpuQuirk.AvoidNegativeVertexOffset)
        bool rewriteIndices = firstVertex != 0 && _core.Caps.Has(GpuQuirk.AvoidNegativeVertexOffset);
        int vertexOffset = rewriteIndices ? 0 : -(int)firstVertex;
        // a fan on a device that draws fans as lists: its indices rewritten into the upload ring (TriangleFanIndices)
        bool fanAsList = _core.TriangleFansAsLists && Formats.Topology(d.PrimitiveType) == PrimitiveTopology.TriangleFan;
        uint drawIndexCount = fanAsList ? TriangleFanIndices.ListIndexCount(d.IndexCount) : d.IndexCount;
        if (drawIndexCount == 0)
        {
            return;
        }

        Buffer ib;
        ulong ibOff;
        if (fanAsList)
        {
            (ib, ibOff) = UploadFanAsList(d.IndexAddress, d.IndexCount, d.Index32, drawIndexCount, rewriteIndices ? firstVertex : 0);
        }
        else if (rewriteIndices)
        {
            (ib, ibOff) = UploadIndicesFrom(d.IndexAddress, d.IndexCount, d.Index32, firstVertex);
        }
        else
        {
            (ib, ibOff) = UploadRange(d.IndexAddress, d.IndexCount * (uint)indexSize);
        }
        if (rewriteIndices)
        {
            _statIndexRewrites++;
        }

        ProfMark(ProfPhase.GeoIndex);
        Buffer* vbufs = stackalloc Buffer[17];
        ulong* voffs = stackalloc ulong[17];
        GxmVertexProgram gxmVertexProgram = d.VertexProgram;
        if (!ReferenceEquals(vs.StreamEndsVp, gxmVertexProgram) || vs.StreamEnds == null)
        {
            uint[] ends = new uint[16];
            foreach (GxmVertexAttribute gxmVertexAttribute in gxmVertexProgram.Attributes)
            {
                if (gxmVertexAttribute.StreamIndex >= 16)
                {
                    continue;
                }

                (Format _, int size) = Formats.Attribute(gxmVertexAttribute.Format, Math.Min((int)gxmVertexAttribute.ComponentCount, 4), 'f');
                uint attrBytes = (uint)(size * Math.Max(1, (gxmVertexAttribute.ComponentCount + 3) / 4));
                ends[gxmVertexAttribute.StreamIndex] = Math.Max(ends[gxmVertexAttribute.StreamIndex], gxmVertexAttribute.Offset + attrBytes);
            }
            vs.DummyBinding = vs.Bindings.Any(b => b.Binding == 16);
            vs.StreamEnds = ends;
            vs.StreamEndsVp = gxmVertexProgram;
        }
        for (int s = 0; s < 16; s++)
        {
            if ((vs.StreamMask & (1u << s)) == 0)
            {
                continue;
            }

            GxmVertexStream stream = gxmVertexProgram.Streams[s];
            bool instanced = stream.IndexSource is 2 or 3;
            uint end = vs.StreamEnds[s];
            uint count = instanced ? d.InstanceCount : maxIndex + 1 - firstVertex;
            uint length = (count - 1) * stream.Stride + end + 16;
            uint addr = d.Streams[s];
            if (addr == 0)
            {
                vbufs[s] = _dummyBuffer;
                voffs[s] = 0;
                continue;
            }
            if (!instanced)
            {
                addr += firstVertex * stream.Stride;
            }
            // vertices an earlier draw's program stored to memory are only in the mirror (VulkanRenderer.Mapped.cs)
            if (GpuWrittenStream(addr, length) is >= 0 and var mirrorOff)
            {
                vbufs[s] = _mirror;
                voffs[s] = (ulong)mirrorOff;
                if (_diagActive != null)
                {
                    TraceLine($"[stream] id={NextDrawId - 1} s{s}=0x{addr:X8}+{length}: read from the mirror (a program stored there)");
                }

                continue;
            }
            (Buffer b, ulong off) = UploadRange(addr, length);
            vbufs[s] = b;
            voffs[s] = off;
        }

        ProfMark(ProfPhase.GeoStreams);
        // ---- uniforms
        DescriptorBufferInfo* bufInfos = stackalloc DescriptorBufferInfo[8];
        // the draw's arena chunks may be another renderer's heap memory, freed when that renderer ends (a draw rented
        // them while it was attached): read only inside the scope, which its UniformArena.Detach waits for
        using (UniformArena.Access())
        {
            bufInfos[2] = ResolveMappedSlots(d.VertexProgram.Info.UniformSlots, d.VertexUniformSpan, d.VertexUniformAddrs, vs.Gen?.WritesMemory == true);
            bufInfos[3] = ResolveMappedSlots(d.FragmentProgram.Info.UniformSlots, d.FragmentUniformSpan, d.FragmentUniformAddrs, fs.Gen?.WritesMemory == true);
            DrawUniformInfos(d, bufInfos);
        }

        // dynamic offsets in binding order: 0, 1, then the split slots 5-8 (bufInfos 4-7)
        uint* dynOffsets = stackalloc uint[6] { (uint)bufInfos[0].Offset, (uint)bufInfos[1].Offset, (uint)bufInfos[4].Offset, (uint)bufInfos[5].Offset, (uint)bufInfos[6].Offset, (uint)bufInfos[7].Offset };
        DescriptorSet uSet = UniformSet(bufInfos);

        ProfMark(ProfPhase.Uniform);
        // ---- record
        // copySplit: one pass of this loop per piece, each after a new copy of the samples (the rendering ends for it)
        int passes = copySplit ? _fetchPieces.Count : 1;
        DescriptorSet* sets = stackalloc DescriptorSet[4] { uSet, vSet, fSet, fbSet };
        if (copySplit)
        {
            _statFetchSplitDraws++;
        }

        for (int piece = 0; piece < passes; piece++)
        {
            if (piece > 0)
            {
                // the same copy as the first piece's: a raw-word shader reads the integer copy
                fbSet = BuildFramebufferFetchSet(fs.Gen!.FetchesRawWords);
            }

            _halfTileUnstored |= HalfTileOpen && mask != 0;

            if (_rendering && (_renderRaw != raw || (raw && _rawFormat != attachFormat)))
            {
                if (_diagActive != null)
                {
                    TraceLine($"[raw] id={NextDrawId} raw {_renderRaw} -> {raw}, format {_rawFormat} -> {attachFormat}");
                }

                EndRendering(resolve: false);
            }

            _renderRaw = raw;
            if (raw)
            {
                _rawFormat = attachFormat;
            }

            CommandBuffer cmd;
            if (passDraw && FetchPassMerge && FetchPassContinues(attachFormat, drawState.Front.DepthWrite, _feedbackUsed))
            {
                cmd = F.Cmd;
                ContinueSingleFetchPass();
                if (singleFetch && !_core.RasterizationOrderColor)
                {
                    InputFetchBarrier(cmd);
                }
            }
            // a pass begun without depth writes keeps its depth read-only, ready for draws that read it in place
            else if (passDraw)
            {
                cmd = BeginSingleFetchPass(attachFormat, DepthFeedback && !drawState.Front.DepthWrite);
            }
            else if (interlock)
            {
                cmd = BeginInterlockPass();
            }
            else
            {
                BeginRendering();
                cmd = Cmd;
                // with rasterization-order attachment access the reads are ordered without barriers (and need no split)
                if (inputFetch && !_core.RasterizationOrderColor)
                {
                    InputFetchBarrier(cmd);
                }
            }
            ProfMark(ProfPhase.Begin);
            BeginCostQuery(cmd, d);
            if (_clipOn)
            {
                BeginClipQuery(cmd);
            }

            // dynamic state set by an earlier draw holds in this command buffer while only draw pipelines were bound
            // (they all declare the same dynamic state); another pipeline or command buffer starts over
            if (_boundPipeline.Handle == 0 || cmd.Handle != _dyn.Cmd)
            {
                _dyn = new DynShadow { Cmd = cmd.Handle };
            }

            if (_boundPipeline.Handle != pipeline.Handle)
            {
                _cmd.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, pipeline);
                _statPipelineBinds++;
                _boundPipeline = pipeline;
            }

            ProfMark(ProfPhase.RecPipeline);
            sets[3] = fbSet;
            // set 0 is bound for every draw (its dynamic offsets); sets 1-3 only from the first one that changed
            uint setCount = 1;
            for (uint i = 3; i >= 1; i--)
            {
                if (!_dyn.SetsBound || sets[i].Handle != _dyn.Sets[(int)i])
                {
                    setCount = i + 1;
                    break;
                }
            }

            // set 0 with the same dynamic offsets as the last draw's, and sets 1-3 unchanged: nothing to bind
            // (Dolphin's StateTracker binds descriptor sets only when one of them or the uniform offsets changed)
            bool sameSets = s_drawDedup && setCount == 1 && _dyn.SetsBound && sets[0].Handle == _dyn.Sets[0] && SameOffsets(dynOffsets, DynamicUniformBindings);
            if (!sameSets)
            {
                _cmd.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _pipelineLayout, 0, setCount, sets, (uint)DynamicUniformBindings, dynOffsets);
                _statSetBinds++;
            }

            for (int i = 0; i < 4; i++)
            {
                _dyn.Sets[i] = sets[i].Handle;
            }

            for (int i = 0; i < DynamicUniformBindings; i++)
            {
                _dyn.Offsets[i] = dynOffsets[i];
            }

            _dyn.SetsBound = true;
            ProfMark(ProfPhase.RecSets);
            // one call for every stream (the bindings between them get the dummy buffer): each vkCmd* costs driver CPU
            if (vs.StreamMask != 0)
            {
                int lo = System.Numerics.BitOperations.TrailingZeroCount(vs.StreamMask), hi = 31 - System.Numerics.BitOperations.LeadingZeroCount(vs.StreamMask);
                for (int s = lo + 1; s < hi; s++)
                {
                    if ((vs.StreamMask & (1u << s)) == 0)
                    {
                        vbufs[s] = _dummyBuffer;
                        voffs[s] = 0;
                    }
                }

                if (!s_drawDedup || !SameVertexBuffers(lo, hi, vbufs, voffs))
                {
                    _cmd.CmdBindVertexBuffers(cmd, (uint)lo, (uint)(hi - lo + 1), &vbufs[lo], &voffs[lo]);
                    _statVertexBinds++;
                    NoteVertexBuffers(lo, hi, vbufs, voffs);
                }
            }
            if (vs.DummyBinding && (!s_drawDedup || !_dyn.DummyBound))
            {
                Buffer db = _dummyBuffer;
                ulong dz = 0;
                _cmd.CmdBindVertexBuffers(cmd, 16, 1, &db, &dz);
                _dyn.DummyBound = true;
            }
            // the index buffer the last draw bound serves again when this draw's indices are in the same buffer at or
            // after its offset: the draw starts at the index the offset difference gives (uploads are 4-byte aligned)
            IndexType indexType = d.Index32 ? IndexType.Uint32 : IndexType.Uint16;
            uint firstIndex = 0;
            if (s_drawDedup && _dyn.IndexBound && ib.Handle == _dyn.IndexBuffer && indexType == _dyn.IndexType && ibOff >= _dyn.IndexOffset
                && (ibOff - _dyn.IndexOffset) % (ulong)indexSize == 0 && (ibOff - _dyn.IndexOffset) / (ulong)indexSize <= int.MaxValue)
            {
                firstIndex = (uint)((ibOff - _dyn.IndexOffset) / (ulong)indexSize);
            }
            else
            {
                _cmd.CmdBindIndexBuffer(cmd, ib, ibOff, indexType);
                _statIndexBinds++;
                _dyn.IndexBuffer = ib.Handle;
                _dyn.IndexOffset = ibOff;
                _dyn.IndexType = indexType;
                _dyn.IndexBound = true;
            }

            ProfMark(ProfPhase.RecBuffers);
            SetDynamicState(cmd, drawState, topology);
            ProfMark(ProfPhase.RecDynamic);
            // Programmable blending reads the attachment behind a barrier placed before the draw, but on hardware every
            // fragment reads what earlier primitives of the same draw wrote. Small draws (glyph quads of a text string
            // blending over each other, strips of particle quads) are drawn piece by piece with a barrier in between.
            // Input attachments: multisampled render passes, and one-sample images (surface or supersample image) in a
            // render pass of their own for this (VulkanRenderer.SingleFetch.cs). Copies of a one-sample image would be
            // re-taken for every piece (Uncharted's thousands of small particle draws went from 6.7 to 32 ms of GPU
            // time per frame); only the multisampled copy path (VITASHARP_MSAA_FETCH=copy, a fallback) does that
            // (copySplit). The pieces of a singleFetch / copySplit draw were built when it was chosen (_fetchPieces).
            // Region clip INSIDE (mode 3) clips the pixels inside the rectangle: the draw is made once per band of the
            // surface around it (SetDynamicState), each under its own scissor. The bands never overlap, so every pixel is
            // drawn once, blending included. The other modes are one pass under the scissor SetDynamicState set.
            bool insideClip = drawState.RegionClipMode == 3;
            int bandCount = insideClip ? _insideBandCount : 1;
            if (copySplit)
            {
                for (int band = 0; band < bandCount; band++)
                {
                    if (insideClip)
                    {
                        SetInsideBandScissor(cmd, band);
                    }

                    _cmd.CmdDrawIndexed(cmd, _fetchPieces[piece].Count, 1, firstIndex + _fetchPieces[piece].First, vertexOffset, 0);
                }
            }
            else if ((singleFetch && !_core.RasterizationOrderColor) || inputSplit)
            {
                for (int band = 0; band < bandCount; band++)
                {
                    if (insideClip)
                    {
                        SetInsideBandScissor(cmd, band);
                    }

                    for (int c = 0; c < _fetchPieces.Count; c++)
                    {
                        if (c > 0)
                        {
                            InputFetchBarrier(cmd);
                        }

                        _cmd.CmdDrawIndexed(cmd, _fetchPieces[c].Count, 1, firstIndex + _fetchPieces[c].First, vertexOffset, 0);
                    }
                }
                _statFetchSplitDraws++;
            }
            else
            {
                bool visQuery = BeginVisibilityQuery(cmd, d, out uint query);
                for (int band = 0; band < bandCount; band++)
                {
                    if (insideClip)
                    {
                        SetInsideBandScissor(cmd, band);
                    }

                    _cmd.CmdDrawIndexed(cmd, drawIndexCount, d.InstanceCount, firstIndex, vertexOffset, 0);
                }
                _statDraws++;
                if (visQuery)
                {
                    EndVisibilityQuery(cmd, query);
                    CostNoteVisQuery(query);
                }
            }
            EndCostQuery(cmd);
            EndClipQuery(cmd);
            if (measuringPipeline.Handle != 0 && piece == passes - 1)
            {
                ClipZwRecordDraw(cmd, measuringPipeline, drawIndexCount, d.InstanceCount, firstIndex, vertexOffset);
            }

            if (passDraw && !FetchPassMerge)
            {
                EndSingleFetchPass();
            }

            if (interlock)
            {
                EndInterlockPass();
            }
        }
        ProfMark(ProfPhase.RecDraw);
        if (ShaderGenerator.NanDraws)
        {
            NanNoteDraw(d, vs, fs);
        }

        if (CostOn)
        {
            CostNoteDraw(d, vs, fs);
        }

        if (_clipOn)
        {
            ClipNoteDraw(fs.Gen?.WritesDepth == true, key.DepthClamp);
        }

        if (_clipZwSlot >= 0)
        {
            ClipZwNoteDraw();
        }

        _drawsSinceSubmit++;
        if (_renderTarget != null)
        {
            _renderTarget.Dirty = true;
            _renderTarget.Version++;
            _renderTarget.LastUsedFrame = FrameCount;
            _renderTarget.Draws++;
            _renderTarget.LastFragmentProgram = d.FragmentProgram.Info.Program.Hash;
            NoteWritebackRegion(in drawState);
            if (_resScale < 1f)
            {
                KeepBlockTargetNative(in drawState); // VulkanRenderer.ResScale.cs
                KeepVisibilityTargetNative(d);
                if (DebugMode.Enabled)
                {
                    NoteFloatCell(in drawState); // VulkanRenderer.FloatBlocks.cs
                }
            }

            NoteDrawn();
            LogDraw(_renderTarget);
        }
    }

    /// <summary>VITASHARP_FETCH_SPLIT=0 disables the piece-by-piece split of programmable-blending draws.</summary>
    private static readonly bool s_fetchSplit = Environment.GetEnvironmentVariable(EnvVars.FetchSplit)?.Trim() != "0";
    /// <summary>Largest programmable-blending draw drawn piece by piece through copies (VITASHARP_MSAA_FETCH=copy: each
    /// piece costs a copy of the samples); the input-attachment paths (a barrier per piece) go up to
    /// <see cref="FETCH_SPLIT_LARGE_MAX"/>.</summary>
    private const int FetchSplitMax = 256;

    /// <summary>
    /// Largest programmable-blending draw drawn piece by piece through input attachments (the one-sample fetch pass and
    /// the multisampled input attachment), on devices without interlock or rasterization-order access. Each piece costs
    /// a barrier per band of the region clip, and on a tiler (the Mali-G57 of the phone) every barrier is a flush of the
    /// tile, so the cap stays: high enough for the TestGame's gfx/fetch_overlap_large (300 overlapping triangles in one
    /// draw, read wrong from the copy past the old cap of 256), low enough that a draw of thousands of triangles keeps
    /// the copy from before the draw (one copy instead of thousands of barriers), as every draw past 256 did before.
    /// </summary>
    private const int FETCH_SPLIT_LARGE_MAX = 1024;

    private long _statFetchSplitDraws;
    private readonly List<(uint First, uint Count)> _fetchPieces = new();

    /// <summary>The last <see cref="FetchSplitDraw"/> found more pieces than its maximum (not split for that).</summary>
    private bool _fetchSplitLarge;

    /// <summary>F8 draws.txt line of a programmable-blending draw drawn piece by piece: its pieces, and "large" past
    /// <see cref="FetchSplitMax"/>; past <see cref="FETCH_SPLIT_LARGE_MAX"/> (not split) the path it takes instead: the
    /// copy from before the draw, or the multisampled attachment read whole (<paramref name="inputAttachment"/>).</summary>
    internal static string FetchPiecesLine(int drawId, int pieces, bool inputAttachment = false) =>
        pieces > FETCH_SPLIT_LARGE_MAX
            ? $"[fetch] id={drawId} pieces={pieces}+ (large: past {FETCH_SPLIT_LARGE_MAX}, {(inputAttachment ? "whole, unordered" : "copy")})"
            : $"[fetch] id={drawId} pieces={pieces}{(pieces > FetchSplitMax ? $" (large: past {FetchSplitMax}, a barrier between every two)" : "")}";

    /// <summary>
    /// Splits a programmable-blending draw into pieces drawn one by one with a barrier in between (false = draw it
    /// whole): triangle lists and strips without instancing or visibility queries, up to <paramref name="max"/>
    /// pieces (<see cref="Core.Gpu.FetchSplit.Pieces"/>: one triangle each in lists, two in strips).
    /// </summary>
    private bool FetchSplitDraw(DrawCommand d, PrimitiveTopology topology, int max)
    {
        _fetchSplitSingle = false;
        if (!s_fetchSplit || d.InstanceCount != 1 || d.VisAddress != 0)
        {
            return false;
        }

        // a fan drawn as a list (fans as lists) has no list indices in guest memory to split
        if (topology is not (PrimitiveTopology.TriangleList or PrimitiveTopology.TriangleStrip) || Formats.Topology(d.PrimitiveType) == PrimitiveTopology.TriangleFan)
        {
            return false;
        }

        ReadOnlySpan<byte> raw = GuestMemory.ReadSpan(d.IndexAddress, (int)(d.IndexCount * (d.Index32 ? 4 : 2)));
        bool split = Core.Gpu.FetchSplit.Pieces(raw, d.Index32, topology == PrimitiveTopology.TriangleStrip, _fetchPieces, max);
        // not split for having at most one piece (not for having too many): nothing of the draw overlaps
        _fetchSplitSingle = !split && _fetchPieces.Count <= 1;
        // (Pieces stops at the piece past max: max pieces found and not split = more than max)
        _fetchSplitLarge = !split && max > 1 && _fetchPieces.Count == max;
        return split;
    }

    /// <summary>A program that reads the pixel's words unconverted and writes them as raw bits can render in the fetch
    /// pass through the surface's unsigned view (an input attachment of that view, VulkanRenderer.SingleFetch.cs).</summary>
    private bool RawSingleFetch(GeneratedShader gen) =>
        gen.FetchesRawWords && _renderTarget != null && RawAttachmentFormat(_renderTarget.Format, gen.RawColorBits) is var format && format != Format.Undefined
        && _renderTarget.CanView(format) && RawFormatAttachable(format);

    /// <summary>The integer format is a colour attachment format on this GPU (cached).</summary>
    private bool RawFormatAttachable(Format format)
    {
        if (!_rawFormatOk.TryGetValue(format, out bool ok))
        {
            _rawFormatOk[format] = ok = _core.SupportsUnblendedColorAttachment(format);
        }

        return ok;
    }

    /// <summary>The last <see cref="FetchSplitDraw"/> found at most one piece to draw (F8 colour-read path: ordered).</summary>
    private bool _fetchSplitSingle;

    /// <summary>Draws whose indices were rewritten (<see cref="GpuQuirk.AvoidNegativeVertexOffset"/>; PERF sync line).</summary>
    private long _statIndexRewrites;

    /// <summary>A draw's guest indices in the upload ring, each less <paramref name="firstVertex"/> (the lowest of them).</summary>
    private (Buffer Buffer, ulong Offset) UploadIndicesFrom(uint indexAddress, uint indexCount, bool index32, uint firstVertex)
    {
        int byteCount = (int)indexCount * (index32 ? 4 : 2);
        (Buffer buffer, ulong offset, nint pointer) = Upload((ulong)byteCount, 4);
        Span<byte> indices = new((void*)pointer, byteCount);
        GuestMemory.ReadSpan(indexAddress, byteCount).CopyTo(indices);
        SubtractFromIndices(indices, index32, firstVertex);
        return (buffer, offset);
    }

    private static void SubtractFromIndices(Span<byte> indices, bool index32, uint firstVertex)
    {
        if (index32)
        {
            foreach (ref uint index in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(indices))
            {
                index -= firstVertex;
            }

            return;
        }

        foreach (ref ushort index in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(indices))
        {
            index = (ushort)(index - firstVertex);
        }
    }

    /// <summary>A fan's guest indices as a triangle list in the upload ring (<see cref="TriangleFanIndices.ToList"/>), each
    /// less <paramref name="firstVertex"/>.</summary>
    private (Buffer Buffer, ulong Offset) UploadFanAsList(uint indexAddress, uint fanIndexCount, bool index32, uint listIndexCount, uint firstVertex)
    {
        int indexSize = index32 ? 4 : 2;
        int listBytes = (int)listIndexCount * indexSize;
        (Buffer buffer, ulong offset, nint pointer) = Upload((ulong)listBytes, 4);
        ReadOnlySpan<byte> fan = GuestMemory.ReadSpan(indexAddress, (int)fanIndexCount * indexSize);
        Span<byte> list = new((void*)pointer, listBytes);
        TriangleFanIndices.ToList(fan, index32, list);
        if (firstVertex != 0)
        {
            SubtractFromIndices(list, index32, firstVertex);
        }

        return (buffer, offset);
    }

    private DescriptorBufferInfo UniformInfo(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            return new DescriptorBufferInfo(_dummyBuffer, 0, 256);
        }

        ulong align = Math.Max(_core.Properties.Limits.MinStorageBufferOffsetAlignment, 16);
        (Buffer b, ulong off) = UploadSpan(data, align);
        _statUniformBytes += data.Length;
        return new DescriptorBufferInfo(b, off, (ulong)data.Length);
    }

    private void SetDynamicState(CommandBuffer cmd, in DrawState drawState, PrimitiveTopology topology)
    {
        float w = _sceneW, h = _sceneH;
        Viewport vpRect;
        var pc = new PushConstants
        {
            ScreenWidth = w,
            ScreenHeight = h,
            ResMultiplier = SceneScale,
            ZOffset = 0,
            ZScale = 1,
            DrawId = ShaderGenerator.ReadsDrawId || !s_drawDedup ? _drawSerial : 0,
            FbSamples = _multisampled ? (_msSamples == SampleCountFlags.Count4Bit ? 4 : 2) : 1,
            FaceCull = drawState.CullMode != 0 ? 1 : 0
        };
        if (drawState.ViewportEnabled)
        {
            float vw = Math.Abs(2 * drawState.VpScaleX), vh = 2 * drawState.VpScaleY;
            float x = drawState.VpOffX - Math.Abs(drawState.VpScaleX), y = drawState.VpOffY - drawState.VpScaleY;
            vpRect = new Viewport(x, y, vw, vh, 0, 1);
            pc.ViewportFlag = 1;
            pc.ZOffset = drawState.VpOffZ;
            pc.ZScale = drawState.VpScaleZ;
        }
        else
        {
            vpRect = new Viewport(0, 0, w, h, 0, 1);
        }

        if (vpRect.Height == 0)
        {
            vpRect.Height = 1;
        }

        if (vpRect.Width == 0)
        {
            vpRect.Width = 1;
        }

        float scale = SceneScale; // 2x surfaces, internal resolution (VulkanRenderer.ResScale.cs)
        if (scale != 1f)
        {
            vpRect.X *= scale;
            vpRect.Y *= scale;
            vpRect.Width *= scale;
            vpRect.Height *= scale;
        }
        if (!_dyn.Valid || !SameViewport(vpRect, _dyn.Vp))
        {
            _cmd.CmdSetViewport(cmd, 0, 1, in vpRect);
            _dyn.Vp = vpRect;
        }

        Rect2D scissor;
        _insideBandCount = 0;
        if (drawState.RegionClipMode == 3)
        {
            ComputeInsideBands(in drawState, (int)w, (int)h, scale);
            scissor = _insideBandCount > 0 ? _insideBands[0] : new Rect2D(new Offset2D(0, 0), new Extent2D((uint)w, (uint)h));
        }
        else if (drawState.RegionClipMode == 2)
        {
            int x0 = Math.Clamp(drawState.ClipMinX, 0, (int)w), y0 = Math.Clamp(drawState.ClipMinY, 0, (int)h);
            int x1 = Math.Clamp(drawState.ClipMaxX + 1, x0, (int)w), y1 = Math.Clamp(drawState.ClipMaxY + 1, y0, (int)h);
            scissor = new Rect2D(new Offset2D(x0, y0), new Extent2D((uint)(x1 - x0), (uint)(y1 - y0)));
        }
        else
        {
            scissor = new Rect2D(new Offset2D(0, 0), new Extent2D((uint)w, (uint)h));
        }

        bool bandsScaled = drawState.RegionClipMode == 3 && _insideBandCount > 0; // in surface pixels already (ComputeInsideBands)
        if (!bandsScaled && scale == 2f)
        {
            scissor = new Rect2D(new Offset2D(scissor.Offset.X * 2, scissor.Offset.Y * 2), new Extent2D(scissor.Extent.Width * 2, scissor.Extent.Height * 2));
        }
        else if (!bandsScaled && scale != 1f)
        {
            scissor = ScaleScissor(scissor, scale);
        }

        if (!_dyn.Valid || !SameRect(scissor, _dyn.Scissor))
        {
            _cmd.CmdSetScissor(cmd, 0, 1, in scissor);
            _dyn.Scissor = scissor;
        }
        // push constants hold across draws (and pipeline binds) of the command buffer: equal ones are not pushed again
        if (!s_drawDedup || !_dyn.PushSet || !SamePush(in pc, in _dyn.Push))
        {
            _cmd.CmdPushConstants(cmd, _pipelineLayout, ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0, (uint)sizeof(PushConstants), &pc);
            _statPushes++;
            _dyn.Push = pc;
            _dyn.PushSet = true;
        }

        // extended dynamic state, unless a driver quirk baked it into the pipeline (VulkanRenderer.StaticState.cs)
        bool staticEds = StaticEds;
        bool valid = _dyn.Valid;
        if (!staticEds)
        {
            CullModeFlags cull = drawState.CullMode switch
            {
                1 => CullModeFlags.BackBit,
                2 => CullModeFlags.FrontBit,
                _ => CullModeFlags.None
            };
            if (!valid || topology != _dyn.Topology)
            {
                _cmd.CmdSetPrimitiveTopology(cmd, topology);
                _dyn.Topology = topology;
            }
            if (!valid || cull != _dyn.Cull)
            {
                _cmd.CmdSetCullMode(cmd, cull);
                _dyn.Cull = cull;
            }
            if (!valid)
            {
                _cmd.CmdSetFrontFace(cmd, FrontFace.CounterClockwise);
            }
        }
        float lineWidth = _core.WideLines ? Math.Max(1f, Math.Max(1, (int)drawState.Front.PointLineWidth) * scale) : 1;
        if (!valid || lineWidth != _dyn.LineWidth)
        {
            _cmd.CmdSetLineWidth(cmd, lineWidth);
            _dyn.LineWidth = lineWidth;
        }

        SideState front = drawState.Front;
        SideState back = drawState.TwoSided ? drawState.Back : drawState.Front;
        bool depthTest = !(front.DepthFunc == 7 && !front.DepthWrite);
        if (!staticEds)
        {
            if (!valid || depthTest != _dyn.DepthTest)
            {
                _cmd.CmdSetDepthTestEnable(cmd, depthTest);
                _dyn.DepthTest = depthTest;
            }
            if (!valid || front.DepthWrite != _dyn.DepthWrite)
            {
                _cmd.CmdSetDepthWriteEnable(cmd, front.DepthWrite);
                _dyn.DepthWrite = front.DepthWrite;
            }
            if (!valid || front.DepthFunc != _dyn.DepthFunc)
            {
                _cmd.CmdSetDepthCompareOp(cmd, (CompareOp)front.DepthFunc);
                _dyn.DepthFunc = front.DepthFunc;
            }
        }

        bool stencil = !(IsTrivial(front.Stencil) && IsTrivial(back.Stencil));
        // VITASHARP_DEPTH_OPS_NONE: what the pending tiled renderings do with depth/stencil (a stencil test counts as a write)
        _chainDepthUse |= depthTest || stencil;
        _chainDepthWrite |= front.DepthWrite || back.DepthWrite || stencil;
        if (!staticEds && (!valid || stencil != _dyn.Stencil))
        {
            _cmd.CmdSetStencilTestEnable(cmd, stencil);
            _dyn.Stencil = stencil;
        }
        if (stencil)
        {
            if (!valid || !_dyn.StencilSet || !SameStencil(front.Stencil, _dyn.Front))
            {
                SetStencil(cmd, StencilFaceFlags.FaceFrontBit, front.Stencil, !staticEds);
                _dyn.Front = front.Stencil;
            }
            if (!valid || !_dyn.StencilSet || !SameStencil(back.Stencil, _dyn.Back))
            {
                SetStencil(cmd, StencilFaceFlags.FaceBackBit, back.Stencil, !staticEds);
                _dyn.Back = back.Stencil;
            }
            _dyn.StencilSet = true;
        }
        _dyn.Valid = true;
        bool bias = front.DepthBiasFactor != 0 || front.DepthBiasUnits != 0;
        if (StaticBias)
        {
            // depth bias is enabled in every pipeline: no bias = zero constant and slope (exact)
            float bu = bias ? front.DepthBiasUnits : 0, bf = bias ? front.DepthBiasFactor : 0;
            if (!valid || !_dyn.BiasSet || bu != _dyn.BiasUnits || bf != _dyn.BiasFactor)
            {
                _cmd.CmdSetDepthBias(cmd, bu, 0, bf);
                _dyn.BiasUnits = bu;
                _dyn.BiasFactor = bf;
                _dyn.BiasSet = true;
            }
            return;
        }
        if (!valid || bias != _dyn.Bias)
        {
            _cmd.CmdSetDepthBiasEnable(cmd, bias);
            _dyn.Bias = bias;
        }
        if (bias && (!valid || !_dyn.BiasSet || front.DepthBiasUnits != _dyn.BiasUnits || front.DepthBiasFactor != _dyn.BiasFactor))
        {
            _cmd.CmdSetDepthBias(cmd, front.DepthBiasUnits, 0, front.DepthBiasFactor);
            _dyn.BiasUnits = front.DepthBiasUnits;
            _dyn.BiasFactor = front.DepthBiasFactor;
            _dyn.BiasSet = true;
        }
    }

    /// <summary>The dynamic state last set in <see cref="Cmd"/> by a draw (calls that would set the same value again
    /// are skipped: a draw set about 15 of them).</summary>
    private struct DynShadow
    {
        public nint Cmd;
        public bool Valid, DepthTest, DepthWrite, Stencil, StencilSet, Bias, BiasSet, SetsBound;
        /// <summary>Descriptor sets 0-3 bound by the last draw, and set 0's dynamic offsets.</summary>
        public SetHandles Sets;
        public OffsetWords Offsets;
        /// <summary>VITASHARP_DRAW_DEDUP: the vertex buffers (bindings 0-15) and index buffer the last draws bound, the
        /// last push constants.</summary>
        public BufferHandles VertexBuffers;
        public BufferOffsets VertexOffsets;
        public uint VertexBound;
        public bool DummyBound, IndexBound, PushSet;
        public ulong IndexBuffer, IndexOffset;
        public IndexType IndexType;
        public PushConstants Push;
        public Viewport Vp;
        public Rect2D Scissor;
        public PrimitiveTopology Topology;
        public CullModeFlags Cull;
        public float LineWidth, BiasUnits, BiasFactor;
        public byte DepthFunc;
        public StencilState Front, Back;
    }
    private DynShadow _dyn;

    /// <summary>VITASHARP_DRAW_DEDUP=0 binds the vertex/index buffers, set 0 and the push constants for every draw again;
    /// default on: a vkCmd* call is skipped when it would bind what is bound (Dolphin's StateTracker, yuzu's dirty
    /// flags). The index buffer is rebased with the draw's first index instead of bound at the new offset.</summary>
    private static readonly bool s_drawDedup = Environment.GetEnvironmentVariable(EnvVars.DrawDedup)?.Trim() != "0";
    private long _statSetBinds, _statVertexBinds, _statIndexBinds, _statPushes;

    [System.Runtime.CompilerServices.InlineArray(6)]
    private struct OffsetWords
    {
        private uint _element0;
    }

    [System.Runtime.CompilerServices.InlineArray(16)]
    private struct BufferHandles
    {
        private ulong _element0;
    }

    [System.Runtime.CompilerServices.InlineArray(16)]
    private struct BufferOffsets
    {
        private ulong _element0;
    }

    private bool SameOffsets(uint* offsets, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (offsets[i] != _dyn.Offsets[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Bindings <paramref name="lo"/>-<paramref name="hi"/> (below 16) hold these buffers and offsets already.</summary>
    private bool SameVertexBuffers(int lo, int hi, Buffer* buffers, ulong* offsets)
    {
        for (int s = lo; s <= hi; s++)
        {
            if ((_dyn.VertexBound & (1u << s)) == 0 || _dyn.VertexBuffers[s] != buffers[s].Handle || _dyn.VertexOffsets[s] != offsets[s])
            {
                return false;
            }
        }

        return true;
    }

    private void NoteVertexBuffers(int lo, int hi, Buffer* buffers, ulong* offsets)
    {
        for (int s = lo; s <= hi; s++)
        {
            _dyn.VertexBuffers[s] = buffers[s].Handle;
            _dyn.VertexOffsets[s] = offsets[s];
            _dyn.VertexBound |= 1u << s;
        }
    }

    private static bool SamePush(in PushConstants a, in PushConstants b) => a.ViewportFlag == b.ViewportFlag && a.ScreenWidth == b.ScreenWidth
        && a.ScreenHeight == b.ScreenHeight && a.ZOffset == b.ZOffset && a.ZScale == b.ZScale && a.ResMultiplier == b.ResMultiplier
        && a.DrawId == b.DrawId && a.FbSamples == b.FbSamples && a.FaceCull == b.FaceCull;

    [System.Runtime.CompilerServices.InlineArray(4)]
    private struct SetHandles
    {
        private ulong _element0;
    }

    private static bool SameViewport(in Viewport a, in Viewport b) => a.X == b.X && a.Y == b.Y && a.Width == b.Width && a.Height == b.Height;
    /// <summary>The bands of region clip INSIDE (SCE_GXM_REGION_CLIP_INSIDE, mode 3): the surface minus the clip
    /// rectangle (inclusive bounds) as up to four rectangles that do not overlap (the rows above and below it across the
    /// whole width, then the columns left and right of it), in surface pixels at <paramref name="scale"/>. A rectangle
    /// that covers the surface leaves none (everything is clipped), an empty one leaves the whole surface. Shared edges
    /// are scaled from the same guest coordinate, so the bands neither overlap nor leave a gap.</summary>
    private void ComputeInsideBands(in DrawState drawState, int width, int height, float scale)
    {
        int x0 = Math.Clamp(drawState.ClipMinX, 0, width), y0 = Math.Clamp(drawState.ClipMinY, 0, height);
        int x1 = Math.Clamp(drawState.ClipMaxX + 1, x0, width), y1 = Math.Clamp(drawState.ClipMaxY + 1, y0, height);
        int count = 0;
        void Add(int left, int top, int right, int bottom)
        {
            if (right > left && bottom > top)
            {
                Rect2D band = new(new Offset2D(left, top), new Extent2D((uint)(right - left), (uint)(bottom - top)));
                _insideBands[count++] = scale == 1f ? band : scale == 2f
                    ? new Rect2D(new Offset2D(left * 2, top * 2), new Extent2D((uint)(right - left) * 2, (uint)(bottom - top) * 2))
                    : ScaleScissor(band, scale);
            }
        }

        if (x1 <= x0 || y1 <= y0)
        {
            Add(0, 0, width, height);
        }
        else
        {
            Add(0, 0, width, y0);
            Add(0, y1, width, height);
            Add(0, y0, x0, y1);
            Add(x1, y0, width, y1);
        }

        _insideBandCount = count;
    }

    private void SetInsideBandScissor(CommandBuffer cmd, int band)
    {
        Rect2D scissor = _insideBands[band];
        if (!_dyn.Valid || !SameRect(scissor, _dyn.Scissor))
        {
            _cmd.CmdSetScissor(cmd, 0, 1, in scissor);
            _dyn.Scissor = scissor;
        }
    }

    /// <summary>The bands of the draw being recorded when its region clip is INSIDE (<see cref="ComputeInsideBands"/>).</summary>
    private readonly Rect2D[] _insideBands = new Rect2D[4];
    private int _insideBandCount;

    private static bool SameRect(in Rect2D a, in Rect2D b) => a.Offset.X == b.Offset.X && a.Offset.Y == b.Offset.Y && a.Extent.Width == b.Extent.Width && a.Extent.Height == b.Extent.Height;
    private static bool SameStencil(in StencilState a, in StencilState b) => a.Func == b.Func && a.StencilFail == b.StencilFail && a.DepthFail == b.DepthFail
        && a.DepthPass == b.DepthPass && a.CompareMask == b.CompareMask && a.WriteMask == b.WriteMask && a.Ref == b.Ref;

    /// <summary>VITASHARP_TRACE_UNIFORMS=&lt;dir&gt;: each traced draw's vertex and fragment uniform blocks as raw files.</summary>
    private static readonly string? s_traceUniformsDir = Environment.GetEnvironmentVariable(VitaSharp.Core.Util.EnvVars.TraceUniforms) is { Length: > 0 } tu ? tu : null;

    /// <summary>Stencil side for the draw trace: the function alone when the ops keep the buffer, else
    /// func.sfail.dfail.dpass:ref/compareMask/writeMask (SceGxmStencilOp: 0 keep, 1 zero, 2 replace, 3 incr, 4 decr, 5 invert, 6 incr wrap, 7 decr wrap).</summary>
    private static string StencilText(in StencilState stencilState) =>
        stencilState.StencilFail == 0 && stencilState.DepthFail == 0 && stencilState.DepthPass == 0 && stencilState.Func is 0 or 7 ? stencilState.Func.ToString()
        : $"{stencilState.Func}.{stencilState.StencilFail}.{stencilState.DepthFail}.{stencilState.DepthPass}:{stencilState.Ref:X}/{stencilState.CompareMask:X}/{stencilState.WriteMask:X}";

    private void TraceDraw(DrawCommand d, VsEntry vs, FsEntry fs)
    {
        DrawState drawState = d.State;
        GxmBlendInfo? gxmBlendInfo = d.FragmentProgram.Blend;
        var sb = new System.Text.StringBuilder();
        sb.Append($"[draw] id={NextDrawId - 1} f={_presentCount} rt=0x{_renderTarget?.Address ?? 0:X8}:{_renderTarget?.ColorFormat ?? 0:X8} ds=0x{_depth?.Address ?? 0:X8}/{_depth?.Width ?? 0}x{_depth?.Height ?? 0} vs={d.VertexProgram.Info.Program.Hash:X16} fs={d.FragmentProgram.Info.Program.Hash:X16} prim={d.PrimitiveType} n={d.IndexCount}x{d.InstanceCount}");
        if (d.VisAddress != 0)
        {
            sb.Append($" vis=0x{d.VisAddress:X8}{(d.VisIncrement ? "+" : "=")}");
        }

        sb.Append($" blend={(gxmBlendInfo is { } bb ? $"{bb.ColorMask:X}:{bb.ColorFunc}/{bb.ColorSrc}/{bb.ColorDst}" : "none")} fragEn={drawState.Front.FragmentEnabled} cull={drawState.CullMode} twoSided={drawState.TwoSided} depth={drawState.Front.DepthFunc}/{drawState.Front.DepthWrite} bias={drawState.Front.DepthBiasFactor}/{drawState.Front.DepthBiasUnits} st={StencilText(drawState.Front.Stencil)}/{StencilText(drawState.Back.Stencil)} vp={drawState.ViewportEnabled}({drawState.VpOffX},{drawState.VpOffY},{drawState.VpScaleX},{drawState.VpScaleY},{drawState.VpOffZ},{drawState.VpScaleZ}) clip={drawState.RegionClipMode}[{drawState.ClipMinX},{drawState.ClipMinY}-{drawState.ClipMaxX},{drawState.ClipMaxY}]");
        uint userClipPlanes = d.VertexProgram.Info.Program.VertexOutputs1 & 0xFF;
        if (userClipPlanes != 0)
        {
            // user clip planes of the vertex program (vo1 bits 0-7, plane 0 = bit 0)
            sb.Append($" ucp={userClipPlanes:X2}");
            Core.Gxm.Shader.ShaderGenerator.ClipDistanceLayout clipLayout = Core.Gxm.Shader.ShaderGenerator.ClipDistances(userClipPlanes, _generatorOptions.FarPlane);
            AppendClipDistances(sb, System.Globalization.CultureInfo.InvariantCulture, clipLayout.Written, clipLayout.Filled);
        }

        AppendFragmentClip(sb, System.Globalization.CultureInfo.InvariantCulture, FragmentClip(d));

        for (int i = 0; i < 16; i++)
        {
            if ((d.FragmentProgram.Info.TexturesUsed & (1u << i)) != 0)
            {
                sb.Append($" t{i}=0x{d.FragmentTextures[i].DataAddress:X8}:{d.FragmentTextures[i].Format:X8}:{d.FragmentTextures[i].Width}x{d.FragmentTextures[i].Height}:T{d.FragmentTextures[i].TextureType >> 29}:S{d.FragmentTextures[i].StrideBytes}:G{d.FragmentTextures[i].GammaMode}:F{d.FragmentTextures[i].MagFilter}{d.FragmentTextures[i].MinFilter}{d.FragmentTextures[i].MipFilter}:B{d.FragmentTextures[i].LodBias}:L{d.FragmentTextures[i].LodMin}:M{d.FragmentTextures[i].MipCount}:A{d.FragmentTextures[i].UAddr}{d.FragmentTextures[i].VAddr}:W0={d.FragmentTextures[i].W0:X8}");
            }
        }

        foreach (GxmVertexAttribute gxmVertexAttribute in d.VertexProgram.Attributes)
        {
            sb.Append($" a[r{gxmVertexAttribute.RegIndex} s{gxmVertexAttribute.StreamIndex}+{gxmVertexAttribute.Offset} f{gxmVertexAttribute.Format}x{gxmVertexAttribute.ComponentCount}]");
        }

        foreach (GxmVertexStream gxmVertexStream in d.VertexProgram.Streams)
        {
            sb.Append($" st[{gxmVertexStream.Stride}/{gxmVertexStream.IndexSource}]");
        }
        // first two vertices of stream 0 as raw bytes: lets attribute formats/offsets be checked against real data
        if (d.VertexProgram.Streams.Length > 0 && d.Streams[0] != 0)
        {
            int stride = Math.Clamp((int)d.VertexProgram.Streams[0].Stride, 4, 64);
            sb.Append($" v0@0x{d.Streams[0]:X8}=").Append(Convert.ToHexString(GuestMemory.ReadSpan(d.Streams[0], stride)));
            sb.Append(" v1=").Append(Convert.ToHexString(GuestMemory.ReadSpan(d.Streams[0] + (uint)stride, stride)));
        }
        sb.Append($" vu={d.VertexUniformsLength} fu={d.FragmentUniformsLength}");
        foreach (UniformBufferSlot s in d.FragmentProgram.Info.UniformSlots)
        {
            sb.Append($" fub{s.GuestIndex}=0x{d.FragmentUniformAddrs[Math.Min(s.GuestIndex, 14)]:X8}+{s.ByteSize}");
        }

        foreach (UniformBufferSlot s in d.VertexProgram.Info.UniformSlots)
        {
            sb.Append($" vub{s.GuestIndex}=0x{d.VertexUniformAddrs[Math.Min(s.GuestIndex, 14)]:X8}+{s.ByteSize}");
        }

        byte[] vu;
        byte[] fu;
        using (UniformArena.Access())
        {
            vu = d.VertexUniformSpan.ToArray();
            fu = d.FragmentUniformSpan.ToArray();
        }

        if (s_traceUniformsDir is { } tud)
        {
            Directory.CreateDirectory(tud);
            File.WriteAllBytes(Path.Combine(tud, $"f{_presentCount}_d{_drawSerial}_v.bin"), vu);
            File.WriteAllBytes(Path.Combine(tud, $"f{_presentCount}_d{_drawSerial}_f.bin"), fu);
            // the indices and each vertex stream up to the highest index: lets a bad vertex be traced on the CPU
            if (d.IndexAddress != 0 && d.IndexCount is > 0 and <= 1u << 20)
            {
                int isz = d.Index32 ? 4 : 2;
                byte[] ix = GuestMemory.ReadSpan(d.IndexAddress, (int)d.IndexCount * isz).ToArray();
                File.WriteAllBytes(Path.Combine(tud, $"f{_presentCount}_d{_drawSerial}_ix{isz * 8}.bin"), ix);
                uint max = 0;
                for (int k = 0; k < (int)d.IndexCount; k++)
                {
                    max = Math.Max(max, d.Index32 ? BitConverter.ToUInt32(ix, k * 4) : BitConverter.ToUInt16(ix, k * 2));
                }

                for (int si = 0; si < d.VertexProgram.Streams.Length && si < d.Streams.Length; si++)
                {
                    if (d.Streams[si] != 0 && max < 1u << 20)
                    {
                        File.WriteAllBytes(Path.Combine(tud, $"f{_presentCount}_d{_drawSerial}_s{si}_stride{d.VertexProgram.Streams[si].Stride}.bin"),
                            GuestMemory.ReadSpan(d.Streams[si], (int)((max + 1) * d.VertexProgram.Streams[si].Stride)).ToArray());
                    }
                }
            }
        }
        if (d.VertexUniformsLength > 0)
        {
            sb.Append(" vuf=" + string.Join(",", Enumerable.Range(0, Math.Min(d.VertexUniformsLength / 4, 48)).Select(k => BitConverter.ToSingle(vu, k * 4).ToString("G4", System.Globalization.CultureInfo.InvariantCulture))));
        }

        if (d.FragmentUniformsLength > 0)
        {
            sb.Append(" fuh=" + string.Join(",", Enumerable.Range(0, Math.Min(d.FragmentUniformsLength / 2, 24)).Select(k => ((float)BitConverter.ToHalf(fu, k * 2)).ToString("G4", System.Globalization.CultureInfo.InvariantCulture))));
        }

        if (d.FragmentUniformsLength >= 16)
        {
            sb.Append($" fu0=({BitConverter.ToSingle(fu)},{BitConverter.ToSingle(fu, 4)},{BitConverter.ToSingle(fu, 8)},{BitConverter.ToSingle(fu, 12)})");
        }

        sb.Append($" msaa={(_multisampled ? ((int)_msSamples).ToString() + "x" : _supersampled ? "ss2x" : "off")}");
        if (vs.Gen?.WritesMemory == true || fs.Gen?.WritesMemory == true)
        {
            // programs that store to memory (VLDST): the mapped slots they may write (VulkanRenderer.Mapped.cs)
            sb.Append(vs.Gen?.WritesMemory == true ? " vsStore" : " fsStore");
            uint[] addrs = vs.Gen?.WritesMemory == true ? d.VertexUniformAddrs : d.FragmentUniformAddrs;
            if (fs.Gen?.WritesMemory == true)
            {
                sb.Append(fs.Gen.TestsEarly ? " tests=early" : " tests=late");
            }

            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $" stencilPlane=0x{StoredStencilPlane(addrs):X8} scale={RtScale:0.##}");
            for (int i = 0; i < addrs.Length; i++)
            {
                if (addrs[i] != 0)
                {
                    sb.Append($" ub{i}@0x{addrs[i]:X8}");
                }
            }
        }
        if (_diagActive is { } capture)
        {
            // capture: the list goes to draws.txt, each program once to shaders/
            capture.DrawCount++;
            TraceLine(sb.ToString());
            string dir = Path.Combine(capture.Dir, "shaders");
            Directory.CreateDirectory(dir);
            Func<ShaderHints> vertexHints = () => VertexHints(d, VertexVaryingMask(d)) with { FragmentClip = FragmentClip(d) };
            if (capture.ShadersWritten.Add((vs.ProgramHash, vs.HintKey)))
            {
                string file = Path.Combine(dir, $"{vs.ProgramHash:x16}_{vs.HintKey:x16}.vert");
                WriteTraceProgram(file, d.VertexProgram.Info.Program, vs.HintKey, vs.Gen, vs.Origin, vs.Failed, vertexHints);
            }

            uint colorFormat = _renderTarget?.ColorFormat ?? 0;
            Func<ShaderHints> fragmentHints = () => FragmentHints(d, colorFormat) with { FragmentClip = FragmentClip(d) };
            if (capture.ShadersWritten.Add((fs.ProgramHash, fs.HintKey)))
            {
                string file = Path.Combine(dir, $"{fs.ProgramHash:x16}_{fs.HintKey:x16}.frag");
                WriteTraceProgram(file, d.FragmentProgram.Info.Program, fs.HintKey, fs.Gen, fs.Origin, fs.Failed, fragmentHints);
            }

            return;
        }
        Log.Info(sb.ToString());
        if (_options.ShaderCacheDir != null)
        {
            string dir = Path.Combine(_options.ShaderCacheDir, "trace");
            Directory.CreateDirectory(dir);
            string vertexFile = Path.Combine(dir, $"{d.VertexProgram.Info.Program.Hash:x16}.vert");
            string fragmentFile = Path.Combine(dir, $"{d.FragmentProgram.Info.Program.Hash:x16}.frag");
            _traceShadersWritten ??= [];
            if (_traceShadersWritten.Add((vs.ProgramHash, vs.HintKey)))
            {
                WriteTraceProgram(vertexFile, d.VertexProgram.Info.Program, vs.HintKey, vs.Gen, vs.Origin, vs.Failed,
                    () => VertexHints(d, VertexVaryingMask(d)) with { FragmentClip = FragmentClip(d) });
            }

            if (_traceShadersWritten.Add((fs.ProgramHash, fs.HintKey)))
            {
                uint colorFormat = _renderTarget?.ColorFormat ?? 0;
                WriteTraceProgram(fragmentFile, d.FragmentProgram.Info.Program, fs.HintKey, fs.Gen, fs.Origin, fs.Failed,
                    () => FragmentHints(d, colorFormat) with { FragmentClip = FragmentClip(d) });
            }
        }
    }

    /// <summary>What explains a shader, each file named <paramref name="file"/> and its own extension: the game's program (.gxp), its
    /// instructions and the origin of the module as text (.usse.txt), and the module the draw ran (.spv).</summary>
    private void WriteTraceProgram(string file, GxpProgram program, ulong hintKey, GeneratedShader? gen, ShaderOrigin origin, bool failed, Func<ShaderHints> hints)
    {
        try
        {
            File.WriteAllBytes(file + ".gxp", program.Data);
            // the module the draw ran, never one made for the capture
            byte[]? spirv = gen?.Spirv ?? PackedSpirv(program, hintKey, hints);
            if (spirv != null)
            {
                File.WriteAllBytes(file + ".spv", spirv);
            }

            IReadOnlyCollection<string> warnings = gen != null ? gen.Warnings : [];
            File.WriteAllText(file + ".usse.txt", UsseListing.Write(program, hintKey, ShaderOrigins.Describe(failed, origin, gen), spirv != null, warnings));
        }
        catch (Exception e)
        {
            Log.Warn($"[diag] program {program.Hash:X16} not written: {e.Message}");
        }
    }

    private static bool IsTrivial(in StencilState stencilState) => stencilState.Func == 7 && stencilState.StencilFail == 0 && stencilState.DepthFail == 0 && stencilState.DepthPass == 0;

    private void SetStencil(CommandBuffer cmd, StencilFaceFlags face, in StencilState stencilState, bool ops = true)
    {
        if (ops)
        {
            _cmd.CmdSetStencilOp(cmd, face, (StencilOp)stencilState.StencilFail, (StencilOp)stencilState.DepthPass, (StencilOp)stencilState.DepthFail, (CompareOp)stencilState.Func);
        }

        _cmd.CmdSetStencilCompareMask(cmd, face, stencilState.CompareMask);
        _cmd.CmdSetStencilWriteMask(cmd, face, stencilState.WriteMask);
        _cmd.CmdSetStencilReference(cmd, face, stencilState.Ref);
    }
}
