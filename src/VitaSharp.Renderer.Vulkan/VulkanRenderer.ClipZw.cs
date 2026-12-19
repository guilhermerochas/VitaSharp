using Silk.NET.Vulkan;
using System.Globalization;
using System.Text;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// F8 capture: the z/w range of the vertices of the draws whose vertex program had a fully clipped draw
/// (VulkanRenderer.ClipStats.cs names those draws; this says where their vertices were: behind the near plane, past the
/// far plane, w &lt; 0...). While the clip statistics run on a device with vertex stores, a draw of such a program runs
/// the <see cref="ShaderHints.PositionRange"/> variant of its vertex shader, which folds every clip-space z, w and z/w
/// into the draw's slot (its push-constant draw id) of the frame's position range buffer (set 0 binding
/// <see cref="ShaderGenerator.PositionRangeBinding"/>). The slot is read when the frame's fence signalled, and every
/// <see cref="ClipLinePresents"/> presents the measured draws become one "[clip-zw]" line of the detailed log, which
/// the capture's report.txt lists under its clipping section. The variants are never stored in a persistent cache
/// (shader pack, recipes, pipeline list, SPIR-V cache). Off (no capture), a draw reads one flag: the shaders, the
/// pipelines and the push constants are those of before.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Measured draws named per line.</summary>
    private const int ClipZwNamedDraws = 8;
    /// <summary>Vertex programs remembered as having had a fully clipped draw.</summary>
    private const int ClipZwMaxPrograms = 1024;

    /// <summary>One measured draw (its slot is its index).</summary>
    private struct ClipZwDraw
    {
        public long Present;
        public int Id;
        public uint Surface;
        public ulong Vs;
        public bool Recorded;
    }

    /// <summary>A frame's position range buffer (host-visible) and the draws of its slots.</summary>
    private sealed class ClipZwFrame
    {
        public Buffer Buf;
        public DeviceMemory Mem;
        public uint* Words;
        public int Used;
        public readonly ClipZwDraw[] Draws = new ClipZwDraw[ShaderGenerator.PositionRangeSlots];
    }

    private readonly bool _clipZwAll;
    /// <summary>The frame being recorded measures (decided when its command buffer begins).</summary>
    private bool _clipZwOn;
    /// <summary>Slot of the draw being recorded (-1: not measured): its push-constant draw id.</summary>
    private int _clipZwSlot = -1;
    /// <summary>Vertex program of the draw being recorded (ClipNoteDraw keeps it with the draw's counts).</summary>
    private ulong _clipDrawVs;
    private readonly HashSet<ulong> _clipZwPrograms = new();
    private readonly List<string> _clipZwNamed = new();
    private readonly List<ShaderModule> _clipZwModules = new();
    private ShaderCompiler? _clipZwCompiler;
    /// <summary>Tests: a position range variant of this renderer needed the GLSL compiler.</summary>
    internal bool ClipZwUsedGlslCompiler => _clipZwCompiler != null;
    private long _clipZwWindowStart = -1, _clipZwWindowDraws;
    private bool _clipZwNoticeGiven;

    /// <summary>The last "[clip-zw]" line (tests).</summary>
    internal string? LastClipZwLine { get; private set; }

    /// <summary>Draws that ran the position range variant of their vertex shader (tests).</summary>
    internal long ClipZwDrawsMeasured { get; private set; }

    /// <summary>Start of a frame's command buffer: whether its draws may be measured.</summary>
    private void ResetClipZw(Frame f)
    {
        _clipZwOn = false;
        _clipZwSlot = -1;
        if (!ClipStatsActive(_clipOption, DebugMode.Enabled))
        {
            if (_clipZwWindowStart >= 0 || _clipZwNoticeGiven)
            {
                FlushClipZw();
                _clipZwNoticeGiven = false;
            }

            return;
        }

        if (!_generatorOptions.VertexStores)
        {
            if (!_clipZwNoticeGiven)
            {
                _clipZwNoticeGiven = true;
                LastClipZwLine = "[clip-zw] not measured: the GPU driver has no vertex stores (vertexPipelineStoresAndAtomics), so the z/w range of the fully clipped draws is not in this capture";
                Log.Info(LastClipZwLine);
            }

            return;
        }

        // without pipeline statistics no draw is known to be fully clipped (tests measure every draw)
        if (!_core.PipelineStatisticsQuery && !_clipZwAll)
        {
            return;
        }

        f.ClipZw ??= new ClipZwFrame();
        if (f.ClipZw.Buf.Handle == 0)
        {
            ulong size = (ulong)ShaderGenerator.PositionRangeSlots * ShaderGenerator.PositionRangeWords * sizeof(uint);
            (Buffer buffer, DeviceMemory memory, nint mapped) = _core.CreateHostBuffer(size, BufferUsageFlags.StorageBufferBit, MemCat.DebugRing);
            f.ClipZw.Buf = buffer;
            f.ClipZw.Mem = memory;
            f.ClipZw.Words = (uint*)mapped;
        }

        f.ClipZw.Used = 0;
        _clipZwOn = true;
        _clipZwNoticeGiven = true;
        if (_clipZwWindowStart < 0)
        {
            _clipZwWindowStart = _presentCount;
        }
    }

    /// <summary>The draw's vertex shader when the draw is measured (its slot taken and cleared), else null.</summary>
    private VsEntry? ClipZwVertexShader(DrawCommand d)
    {
        _clipZwSlot = -1;
        _clipDrawVs = d.VertexProgram.Info.Program.Hash;
        if (!_clipZwOn || (!_clipZwAll && !_clipZwPrograms.Contains(_clipDrawVs)))
        {
            return null;
        }

        ClipZwFrame frame = F.ClipZw!;
        if (frame.Used >= ShaderGenerator.PositionRangeSlots || ClipZwVariant(d) is not { } vs)
        {
            return null;
        }

        _clipZwSlot = frame.Used++;
        PositionRangeBuffer.Clear(new Span<uint>(frame.Words + _clipZwSlot * ShaderGenerator.PositionRangeWords, ShaderGenerator.PositionRangeWords));
        frame.Draws[_clipZwSlot] = default;
        return vs;
    }

    /// <summary>The position range variant of the draw's vertex shader (translated and compiled now, kept in memory
    /// only), or null when the program cannot be measured.</summary>
    private VsEntry? ClipZwVariant(DrawCommand d)
    {
        GxmVertexProgram gxmVertexProgram = d.VertexProgram;
        uint mask = VertexVaryingMask(d);
        uint fragmentClip = FragmentClip(d);
        ulong hintKey = ShaderHints.Fnv.Mix(HintKey(d.VertexTextures, gxmVertexProgram.Info.TexturesUsed, gxmVertexProgram.Attributes, gxmVertexProgram.Streams, 0,
            varyingMask: mask, scaledPointSize: gxmVertexProgram.Info.Program.WritesPointSize, texcoordRemap: d.FragmentProgram.TexcoordRemap,
            fragmentClip: fragmentClip), ShaderHints.PositionRangeKey);
        if (_vsCache.TryGetValue((gxmVertexProgram, hintKey), out VsEntry? cached))
        {
            return cached.Failed ? null : cached;
        }

        var entry = new VsEntry { Failed = true, ProgramHash = gxmVertexProgram.Info.Program.Hash, HintKey = hintKey, Vp = gxmVertexProgram, PositionRange = true };
        try
        {
            GeneratedShader gen = ShaderGenerator.Generate(gxmVertexProgram.Info.Program, VertexHints(d, mask) with { PositionRange = true, FragmentClip = fragmentClip }, _generatorOptions, _spirvDirect);
            if (gen.MeasuresPositionRange)
            {
                string? error = null;
                byte[]? spv = gen.Spirv;
                if (spv == null)
                {
                    // a compiler without a disk cache: the variants exist only while a capture records
                    _clipZwCompiler ??= new ShaderCompiler(null);
                    spv = _clipZwCompiler.Compile(gen.Glsl, true, out error, new ShadercNeed(gxmVertexProgram.Info.Program.Hash, gen.GlslReason ?? "position range variant"));
                }

                if (spv != null)
                {
                    entry.Module = CreateShaderModule(spv);
                    _clipZwModules.Add(entry.Module);
                    entry.Gen = gen;
                    entry.Origin = ShaderOrigins.Of(gen);
                    entry.Failed = false;
                    BuildVertexInput(gxmVertexProgram, gen, entry);
                }
                else
                {
                    Log.WarnOnce($"clipzw{gxmVertexProgram.Info.Program.Hash:X16}", $"[clip-zw] vertex shader {gxmVertexProgram.Info.Program.Hash:X16}: the position range variant failed to compile: {error}");
                }
            }
        }
        catch (Exception e)
        {
            Log.WarnOnce($"clipzw{gxmVertexProgram.Info.Program.Hash:X16}", $"[clip-zw] vertex shader {gxmVertexProgram.Info.Program.Hash:X16}: no position range variant: {e.Message}");
        }

        _vsCache[(gxmVertexProgram, hintKey)] = entry;
        return entry.Failed ? null : entry;
    }

    /// <summary>A new set 0 of a measuring frame: binding 9 is the frame's position range buffer.</summary>
    private void ClipZwBindBuffer(DescriptorSet set)
    {
        var bufferInfo = new DescriptorBufferInfo(F.ClipZw!.Buf, 0, Vk.WholeSize);
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = set,
            DstBinding = (uint)ShaderGenerator.PositionRangeBinding,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageBuffer,
            PBufferInfo = &bufferInfo
        };
        _vk.UpdateDescriptorSets(_dev, 1, &write, 0, null);
    }

    /// <summary>After a measured draw was recorded: which draw its slot belongs to.</summary>
    private void ClipZwNoteDraw()
    {
        ref ClipZwDraw draw = ref F.ClipZw!.Draws[_clipZwSlot];
        draw.Present = _presentCount + 1;
        draw.Id = _drawSerial;
        draw.Surface = _renderTarget?.Address ?? _depth?.Address ?? 0;
        draw.Vs = _clipDrawVs;
        draw.Recorded = true;
        ClipZwDrawsMeasured++;
        _clipZwSlot = -1;
    }

    /// <summary>A fully clipped draw (ClipStats): later draws of its vertex program are measured.</summary>
    private void ClipZwNoteFullyClipped(ulong vertexProgram)
    {
        if (_generatorOptions.VertexStores && _clipZwPrograms.Count < ClipZwMaxPrograms)
        {
            _clipZwPrograms.Add(vertexProgram);
        }
    }

    /// <summary>The frame's fence signalled: its measured draws are read (no wait: the buffer is host-coherent).</summary>
    private void CompleteClipZw(Frame f)
    {
        if (f.ClipZw is not { Used: > 0 } frame)
        {
            return;
        }

        for (int slot = 0; slot < frame.Used; slot++)
        {
            ref ClipZwDraw draw = ref frame.Draws[slot];
            if (!draw.Recorded)
            {
                continue;
            }

            draw.Recorded = false;
            _clipZwWindowDraws++;
            if (_clipZwNamed.Count < ClipZwNamedDraws)
            {
                var words = new ReadOnlySpan<uint>(frame.Words + slot * ShaderGenerator.PositionRangeWords, ShaderGenerator.PositionRangeWords);
                _clipZwNamed.Add(string.Create(CultureInfo.InvariantCulture, $"p{draw.Present}#{draw.Id}@0x{draw.Surface:X8} vs {draw.Vs:X16} {PositionRangeBuffer.Format(words)}"));
            }
        }

        frame.Used = 0;
        if (_clipZwWindowStart >= 0 && _presentCount - _clipZwWindowStart >= ClipLinePresents)
        {
            FlushClipZw();
        }
    }

    /// <summary>Logs the window's "[clip-zw] presents #A-#B: N draws measured (...): p#present#id@0xSURFACE vs
    /// HASH z [..] w [..] z/w [..]; ..." line (when a draw was measured) and starts a new window.</summary>
    internal void FlushClipZw()
    {
        if (_clipZwWindowStart >= 0 && _clipZwWindowDraws > 0)
        {
            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"[clip-zw] presents #{_clipZwWindowStart + 1}-#{_presentCount}: {_clipZwWindowDraws} draws measured");
            sb.Append(_clipZwAll ? " (every draw)" : " (vertex programs with a fully clipped draw)");
            for (int i = 0; i < _clipZwNamed.Count; i++)
            {
                sb.Append(i == 0 ? ": " : "; ");
                sb.Append(_clipZwNamed[i]);
            }

            if (_clipZwWindowDraws > _clipZwNamed.Count)
            {
                sb.Append(" ...");
            }

            LastClipZwLine = sb.ToString();
            Log.Info(LastClipZwLine);
        }

        _clipZwNamed.Clear();
        _clipZwWindowDraws = 0;
        _clipZwWindowStart = _clipZwOn ? _presentCount : -1;
    }

    private void DestroyClipZw(Frame f)
    {
        if (f.ClipZw is { Buf.Handle: not 0 } frame)
        {
            _core.DestroyBuffer(frame.Buf, frame.Mem);
            frame.Buf = default;
        }

        f.ClipZw = null;
    }

    private void DestroyClipZwShaders()
    {
        foreach (ShaderModule module in _clipZwModules)
        {
            _vk.DestroyShaderModule(_dev, module, null);
        }

        _clipZwModules.Clear();
        _clipZwCompiler?.Dispose();
        _clipZwCompiler = null;
    }
}
