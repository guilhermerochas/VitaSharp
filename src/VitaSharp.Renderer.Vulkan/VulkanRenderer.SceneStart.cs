using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Textures that read the surface of the scene being rendered. The Vita renders a scene in on-chip tile memory and
/// stores it when the scene ends, so a texture pointing at the current colour surface reads its memory: the content
/// from before the scene, never pixels drawn earlier in the same scene. Killzone Mercenary clears its environment
/// map target and then blends last frame's map (sampled from the same surface) into it; reading the live image gave
/// the cleared white instead. Surfaces seen doing this get a copy taken at the start of each of their scenes, which
/// is what such textures sample.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private sealed class SceneStartCopy
    {
        public RenderTarget Shadow = null!;
        public ImageMemoryPool.Allocation Mem;
        /// <summary>The surface as a draw that writes only part of it sees it: what the scene drew so far, with the
        /// scene-start content over the area the draw writes (<see cref="MixedSceneStartSource"/>); created on first use.</summary>
        public RenderTarget? Mixed;
        public ImageMemoryPool.Allocation MixedMem;
        public bool Valid;
        /// <summary>A draw sampled the surface while rendering it (the copy serves textures, not only the MSAA load).</summary>
        public bool SelfSampled;
        /// <summary>Views in other formats (sRGB, raw integer) for the MSAA scene-start load.</summary>
        public readonly Dictionary<Format, ImageView> Views = new();
    }

    private readonly Dictionary<RenderTarget, SceneStartCopy> _sceneStartCopies = new();

    /// <summary>Pixel rectangle the current draw can write (region clip, else the whole scene).</summary>
    private int _drawMinX, _drawMinY, _drawMaxX = int.MaxValue, _drawMaxY = int.MaxValue;

    /// <summary>The draw whose area <see cref="SamplesOwnTiles"/> may narrow to the box of its vertices (once, on the
    /// first texture over its own surface), and the vertex inputs of its translated program.</summary>
    private DrawCommand? _areaDraw;
    private GeneratedShader? _areaGen;
    private bool _areaTried;
    /// <summary>The draw area was narrowed to the box of the draw's vertices.</summary>
    private bool _areaFromVertices;

    /// <summary>Textures of a draw over its own surface served by the mixed copy (<see cref="MixedSceneStartSource"/>) and by
    /// the scene-start copy (<see cref="SceneStartSource"/>), for the PERF gpu line (<see cref="SelfSampleReport"/>).</summary>
    private long _statMixedSelfSamples, _statSceneStartSelfSamples;

    /// <summary>Vertex programs whose unknown vertex box was logged (<see cref="VertexBoxUnknownNote"/>, once per program).</summary>
    private readonly HashSet<ulong> _vertexBoxUnknownLogged = new();

    /// <summary>"textures read from their own surface per presented frame: mixed copy a, scene-start copy b" for the PERF gpu line.</summary>
    internal static string SelfSampleReport(long frames, long mixed, long sceneStart)
    {
        frames = Math.Max(1, frames);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"textures read from their own surface per presented frame: mixed copy {(double)mixed / frames:F2}, scene-start copy {(double)sceneStart / frames:F2}");
    }

    /// <summary>Output position sources per vertex program (<see cref="ShaderGenerator.PositionSources"/>).</summary>
    private readonly Dictionary<ulong, (ValueSource?[]? Sources, IReadOnlyDictionary<int, int> UniformOffsets)> _positionSources = new();

    /// <summary>Most vertices read to find the box a draw writes: post-processing passes are quads and triangles.</summary>
    internal const int VertexBoxMaxIndices = 64;

    private void SetDrawArea(in DrawState st, DrawCommand? draw = null, GeneratedShader? vertexGen = null)
    {
        _areaDraw = draw;
        _areaGen = vertexGen;
        _areaTried = false;
        _areaFromVertices = false;
        if (st.RegionClipMode == 2)
        {
            _drawMinX = st.ClipMinX;
            _drawMinY = st.ClipMinY;
            _drawMaxX = st.ClipMaxX;
            _drawMaxY = st.ClipMaxY;
        }
        else
        {
            _drawMinX = _drawMinY = 0;
            _drawMaxX = _drawMaxY = int.MaxValue;
        }
        // the draw is rendered through a Vulkan viewport of the GXM viewport's rectangle, which clips it to that
        // rectangle: post-processing passes chained through regions of one surface (Croixleur Sigma's bloom blurs one
        // half of a 1024x512 target into the other with a full-surface region clip) do not render where they sample
        if (st.ViewportEnabled && float.IsFinite(st.VpOffX) && float.IsFinite(st.VpOffY) && float.IsFinite(st.VpScaleX) && float.IsFinite(st.VpScaleY))
        {
            float x0 = st.VpOffX - MathF.Abs(st.VpScaleX), x1 = st.VpOffX + MathF.Abs(st.VpScaleX);
            float y0 = st.VpOffY - MathF.Abs(st.VpScaleY), y1 = st.VpOffY + MathF.Abs(st.VpScaleY);
            if (x1 > x0 && y1 > y0 && x1 < int.MaxValue && y1 < int.MaxValue)
            {
                _drawMinX = Math.Max(_drawMinX, (int)MathF.Floor(x0));
                _drawMinY = Math.Max(_drawMinY, (int)MathF.Floor(y0));
                _drawMaxX = Math.Min(_drawMaxX, (int)MathF.Ceiling(x1) - 1);
                _drawMaxY = Math.Min(_drawMaxY, (int)MathF.Ceiling(y1) - 1);
            }
        }
    }

    /// <summary>
    /// Whether a texture region of the current surface overlaps the pixels the draw renders. Other parts of the
    /// surface may already have been stored by tiles that finished (post-processing atlases chain passes through
    /// different regions of one scene), so only the overlapping case reads the scene-start content.
    /// </summary>
    private bool SamplesOwnTiles(uint x0, uint y0, uint w, uint h)
    {
        if (!AreaOverlaps(x0, y0, w, h))
        {
            return false;
        }
        // the viewport and region clip often cover the whole surface (Call of Duty Declassified's bloom chains five
        // passes through regions of one 1024x256 atlas in one scene, each quad placed by its vertices): the box of the
        // vertices is the area the draw really writes, when the program copies its position from an attribute
        if (_areaDraw is { } draw && _areaGen is { } gen && !_areaTried)
        {
            _areaTried = true;
            (int MinX, int MinY, int MaxX, int MaxY)? vertexBox = VertexArea(draw, gen, out string? unknownReason);
            ulong programHash = draw.VertexProgram.Info.Program.Hash;
            if (unknownReason != null && _vertexBoxUnknownLogged.Add(programHash))
            {
                Log.Info(VertexBoxUnknownNote(programHash, _renderTarget?.Address ?? 0, unknownReason));
            }

            if (vertexBox is { } box)
            {
                _areaFromVertices = true;
                _drawMinX = Math.Max(_drawMinX, box.MinX);
                _drawMinY = Math.Max(_drawMinY, box.MinY);
                _drawMaxX = Math.Min(_drawMaxX, box.MaxX);
                _drawMaxY = Math.Min(_drawMaxY, box.MaxY);
                if (!AreaOverlaps(x0, y0, w, h))
                {
                    Log.InfoOnce($"vertexarea-{draw.VertexProgram.Info.Program.Hash:X16}-{_renderTarget?.Address ?? 0:X8}",
                        $"[gpu] a draw into render target 0x{_renderTarget?.Address ?? 0:X8} samples it outside the area its vertices cover " +
                        $"({box.MinX},{box.MinY}-{box.MaxX},{box.MaxY}, vertex program {draw.VertexProgram.Info.Program.Hash:X16}): it reads what the scene drew so far");
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>The draw area (narrowed to its vertices) covers only part of a texture region of its own surface.</summary>
    private bool WritesPartOf(uint x0, uint y0, uint w, uint h) =>
        _areaFromVertices && ((int)x0 < _drawMinX || (int)(x0 + w - 1) > _drawMaxX || (int)y0 < _drawMinY || (int)(y0 + h - 1) > _drawMaxY);

    private bool AreaOverlaps(uint x0, uint y0, uint w, uint h) =>
        (int)x0 <= _drawMaxX && (int)(x0 + w - 1) >= _drawMinX && (int)y0 <= _drawMaxY && (int)(y0 + h - 1) >= _drawMinY;

    /// <summary>The pixel box the draw's vertices cover, when its program copies the output position from F32
    /// attributes (and w is a constant or an attribute); null when it cannot be known without running the program.</summary>
    private (int MinX, int MinY, int MaxX, int MaxY)? VertexArea(DrawCommand draw, GeneratedShader gen, out string? unknownReason)
    {
        GxpProgram program = draw.VertexProgram.Info.Program;
        if (!_positionSources.TryGetValue(program.Hash, out (ValueSource?[]? Sources, IReadOnlyDictionary<int, int> UniformOffsets) position))
        {
            position.Sources = ShaderGenerator.PositionSources(program, out position.UniformOffsets);
            _positionSources[program.Hash] = position;
        }

        ValueSource?[]? sources = position.Sources;

        unknownReason = VertexBoxUnknownReason(sources, draw.PrimitiveType, draw.IndexCount, draw.IndexAddress);
        if (unknownReason != null)
        {
            return null;
        }

        Span<float> xs = stackalloc float[VertexBoxMaxIndices];
        Span<float> ys = stackalloc float[VertexBoxMaxIndices];
        Span<float> ws = stackalloc float[VertexBoxMaxIndices];
        int count = (int)draw.IndexCount;
        ReadOnlySpan<byte> indices = GuestMemory.ReadSpan(draw.IndexAddress, count * (draw.Index32 ? 4 : 2));
        for (int k = 0; k < count; k++)
        {
            uint index = draw.Index32 ? BitConverter.ToUInt32(indices.Slice(k * 4, 4)) : BitConverter.ToUInt16(indices.Slice(k * 2, 2));
            if (!PositionComponent(draw, gen, position.UniformOffsets, sources![0], index, out xs[k]) || !PositionComponent(draw, gen, position.UniformOffsets, sources[1], index, out ys[k])
                || !PositionComponent(draw, gen, position.UniformOffsets, sources[3], index, out ws[k]))
            {
                unknownReason = "the position is computed from an attribute that is not F32 or not read per vertex, or from a uniform outside the draw's data";
                return null;
            }
        }

        ref readonly DrawState state = ref draw.State;
        (int MinX, int MinY, int MaxX, int MaxY)? result = VertexBox(xs[..count], ys[..count], ws[..count], state.ViewportEnabled, state.VpOffX, state.VpOffY, state.VpScaleX, state.VpScaleY);
        if (result == null)
        {
            unknownReason = "a vertex is at or behind w = 0, not finite, or off the surface";
        }

        return result;
    }

    /// <summary>Why the box of a draw's vertices cannot be known before reading them (null = it can be tried): the
    /// program does not copy x, y and w from attributes or constants, the primitive is not a list of triangles or
    /// strips, or there are too many indices.</summary>
    internal static string? VertexBoxUnknownReason(ValueSource?[]? sources, uint primitiveType, uint indexCount, uint indexAddress)
    {
        if (sources is not { Length: 4 })
        {
            return "the vertex program does not copy its output position (x, y, w) from an attribute or a constant (no component is known)";
        }

        if (sources[0] == null || sources[1] == null || sources[3] == null)
        {
            string unknown = string.Join(", ", new[] { sources[0] == null ? "x" : null, sources[1] == null ? "y" : null, sources[3] == null ? "w" : null }.Where(name => name != null));
            return $"the vertex program does not copy its output position (x, y, w) from an attribute or a constant (unknown: {unknown}; " +
                "only sums of attributes times constants or uniforms are followed)";
        }

        if (primitiveType is 1 or 2 or 5)
        {
            return "the primitive is points or lines";
        }

        if (indexCount == 0 || indexAddress == 0)
        {
            return "the draw has no indices";
        }

        if (indexCount > VertexBoxMaxIndices)
        {
            return s_tooManyIndices;
        }

        return null;
    }

    private static readonly string s_tooManyIndices = $"more than {VertexBoxMaxIndices} indices";

    /// <summary>The log line (F8), once per vertex program, when the area a self-sampling draw writes cannot be narrowed to
    /// its vertices: the draw then counts as writing its whole viewport and region clip.</summary>
    internal static string VertexBoxUnknownNote(ulong programHash, uint surfaceAddress, string reason) =>
        $"[gpu] a draw into render target 0x{surfaceAddress:X8} samples it and the area it writes is taken from its viewport and region clip, " +
        $"not its vertices (vertex program {programHash:X16}: {reason})";

    /// <summary>
    /// The pixel box (inclusive) of clip-space vertices through the GXM viewport (offset + scale * x / w), or of
    /// screen-space vertices without it (w must then be 1). Null for a vertex at or behind w = 0 or not finite.
    /// </summary>
    internal static (int MinX, int MinY, int MaxX, int MaxY)? VertexBox(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, ReadOnlySpan<float> ws, bool viewportEnabled,
        float offsetX, float offsetY, float scaleX, float scaleY)
    {
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        for (int k = 0; k < xs.Length; k++)
        {
            float x = xs[k], y = ys[k], w = ws[k];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(w) || w <= 0)
            {
                return null;
            }

            if (viewportEnabled)
            {
                x = offsetX + scaleX * (x / w);
                y = offsetY + scaleY * (y / w);
            }
            else if (w != 1f)
            {
                return null;
            }

            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        if (xs.Length == 0 || !float.IsFinite(minX) || !float.IsFinite(minY) || !float.IsFinite(maxX) || !float.IsFinite(maxY)
            || Math.Max(Math.Abs(minX), Math.Max(Math.Abs(maxX), Math.Max(Math.Abs(minY), Math.Abs(maxY)))) > 1 << 20)
        {
            return null;
        }
        // pixel centres inside [min, max): the pixels a rasterised primitive inside the box can cover
        return ((int)MathF.Floor(minX), (int)MathF.Floor(minY), (int)MathF.Ceiling(maxX) - 1, (int)MathF.Ceiling(maxY) - 1);
    }

    /// <summary>A component of the output position for vertex <paramref name="index"/>: the sum of its terms, each a
    /// constant times the F32 attribute component it names (missing components read 0, w reads 1, as the vertex fetch
    /// fills them) times the uniform word it names (read from the draw's vertex uniform data).</summary>
    private static bool PositionComponent(DrawCommand draw, GeneratedShader gen, IReadOnlyDictionary<int, int> uniformOffsets, ValueSource? source, uint index, out float value)
    {
        value = 0;
        if (source is not { } known)
        {
            return false;
        }

        foreach (ValueTerm term in known.Terms)
        {
            float termValue = term.Factor;
            if (term.AttrWord >= 0)
            {
                if (!AttributeWord(draw, gen, term.AttrWord, index, out float attribute))
                {
                    return false;
                }

                termValue *= attribute;
            }

            if (term.SaWord >= 0)
            {
                ReadOnlySpan<byte> uniforms = draw.VertexUniformSpan;
                if (!uniformOffsets.TryGetValue(term.SaWord, out int offset) || offset < 0 || offset + 4 > uniforms.Length)
                {
                    return false;
                }

                termValue *= BitConverter.ToSingle(uniforms.Slice(offset, 4));
            }

            value += termValue;
        }

        return true;
    }

    /// <summary>Primary attribute word <paramref name="attrWord"/> of vertex <paramref name="index"/>, when it is an F32
    /// attribute of a stream indexed per vertex (missing components read 0, w reads 1).</summary>
    private static bool AttributeWord(DrawCommand draw, GeneratedShader gen, int attrWord, uint index, out float value)
    {
        value = 0;
        foreach (VertexInputInfo input in gen.VertexInputs)
        {
            if (input.Kind != 'f' || input.RawSize != 0 || input.LocationCount != 1 || attrWord < input.RegIndex || attrWord >= input.RegIndex + 4)
            {
                continue;
            }

            int component = attrWord - (int)input.RegIndex;
            foreach (GxmVertexAttribute attribute in draw.VertexProgram.Attributes)
            {
                if (attribute.RegIndex != input.RegIndex || attribute.StreamIndex >= draw.VertexProgram.Streams.Length || attribute.StreamIndex >= draw.Streams.Length)
                {
                    continue;
                }

                GxmVertexStream stream = draw.VertexProgram.Streams[attribute.StreamIndex];
                // F32 attributes of a stream indexed per vertex only (format 9 = SCE_GXM_ATTRIBUTE_FORMAT_F32)
                if (attribute.Format != 9 || stream.IndexSource >= 2 || draw.Streams[attribute.StreamIndex] == 0)
                {
                    return false;
                }

                if (component >= attribute.ComponentCount)
                {
                    value = component == 3 ? 1f : 0f;
                    return true;
                }

                value = GuestMemory.Read<float>(draw.Streams[attribute.StreamIndex] + index * stream.Stride + attribute.Offset + (uint)component * 4);
                return true;
            }

            return false;
        }

        return false;
    }

    /// <summary>The scene-start copy of the current surface (created the first time a draw samples it).</summary>
    private RenderTarget SceneStartSource(RenderTarget rt)
    {
        _statSceneStartSelfSamples++;
        if (_sceneStartCopies.TryGetValue(rt, out SceneStartCopy? sceneStartCopy))
        {
            sceneStartCopy.SelfSampled = true;
            return sceneStartCopy.Valid ? sceneStartCopy.Shadow : rt;
        }

        Log.WarnOnce($"selfsample-{rt.Address:X8}", SelfSampleNote(rt.Address, rt.Width, rt.Height, _drawMinX, _drawMinY, _drawMaxX, _drawMaxY, _areaFromVertices));
        CreateSceneStartCopy(rt);
        _sceneStartCopies[rt].SelfSampled = true;
        // usable from the next scene of this surface on
        return rt;
    }

    /// <summary>The log line (and so the F8 capture) for the first draw that samples the surface it renders: the area the
    /// renderer took as the one the draw writes, which decides between the scene-start content and what the scene drew so far.</summary>
    internal static string SelfSampleNote(uint address, uint width, uint height, int minX, int minY, int maxX, int maxY, bool fromVertices)
    {
        string area = maxX == int.MaxValue && maxY == int.MaxValue && minX == 0 && minY == 0
            ? "the whole surface"
            : $"{minX},{minY}-{Math.Min(maxX, (int)width - 1)},{Math.Min(maxY, (int)height - 1)}";
        return $"[gpu] render target 0x{address:X8} {width}x{height} is sampled while it is rendered: textures read its content from the start of the scene " +
            $"where the draw writes (taken as {area}, from its {(fromVertices ? "vertices, viewport and region clip" : "viewport and region clip")})";
    }

    /// <summary>
    /// The surface as a texture of a draw that writes only part of it (the box of its vertices): its own tiles are still
    /// on chip, so there it reads the content from the start of the scene; elsewhere the tiles the scene finished were
    /// stored, so it reads what the scene drew so far. Call of Duty Declassified's bloom renders a chain of passes into
    /// regions of one atlas in one scene, each reading the region the previous pass wrote; read whole from the scene
    /// start, every pass used the previous frame's result and the glow trailed behind the camera as loose squares.
    /// Null until the surface has a valid scene-start copy (the caller then takes <see cref="SceneStartSource"/>).
    /// </summary>
    private RenderTarget? MixedSceneStartSource(RenderTarget rt)
    {
        if (!_sceneStartCopies.TryGetValue(rt, out SceneStartCopy? sceneStartCopy) || !sceneStartCopy.Valid)
        {
            return null;
        }

        sceneStartCopy.SelfSampled = true;
        _statMixedSelfSamples++;
        if (sceneStartCopy.Mixed == null)
        {
            (Image img, ImageView view, ImageMemoryPool.Allocation mem) = CreateImage(MemCat.Region, rt.ImgW, rt.ImgH, rt.Format,
                ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit, ImageAspectFlags.ColorBit, mutable: true);
            sceneStartCopy.Mixed = new RenderTarget
            {
                Address = rt.Address,
                Width = rt.Width,
                Height = rt.Height,
                ColorFormat = rt.ColorFormat,
                Stride = rt.Stride,
                Format = rt.Format,
                Image = img,
                View = view,
                Version = 0,
                Scale = rt.Scale,
            };
            sceneStartCopy.MixedMem = mem;
            Barrier(img, ImageLayout.Undefined, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit,
                0, AccessFlags.TransferWriteBit);
        }

        Log.InfoOnce($"mixedsample-{rt.Address:X8}", $"[gpu] a draw into render target 0x{rt.Address:X8} {rt.Width}x{rt.Height} writes only {_drawMinX},{_drawMinY}-" +
            $"{Math.Min(_drawMaxX, (int)rt.Width - 1)},{Math.Min(_drawMaxY, (int)rt.Height - 1)} of it (the box of its vertices) and samples it: its own area reads the " +
            "content from the start of the scene, the rest what the scene drew so far");
        RenderTarget mixedTarget = sceneStartCopy.Mixed;
        int minX = Math.Clamp((int)MathF.Floor(_drawMinX * rt.Scale), 0, (int)rt.ImgW);
        int minY = Math.Clamp((int)MathF.Floor(_drawMinY * rt.Scale), 0, (int)rt.ImgH);
        int maxX = Math.Clamp((int)MathF.Ceiling((Math.Min(_drawMaxX, (int)rt.Width - 1) + 1L) * rt.Scale), 0, (int)rt.ImgW);
        int maxY = Math.Clamp((int)MathF.Ceiling((Math.Min(_drawMaxY, (int)rt.Height - 1) + 1L) * rt.Scale), 0, (int)rt.ImgH);
        EndRendering();
        rt.Dirty = true;
        SyncRenderTargetForRead(rt);
        Barrier(mixedTarget.Image, ImageLayout.General, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit,
            AccessFlags.TransferWriteBit);
        var whole = new ImageCopy
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            Extent = new Extent3D(rt.ImgW, rt.ImgH, 1),
        };
        DevStampOp();
        CostCopy(whole.Extent, rt.Format);
        _vk.CmdCopyImage(Cmd, rt.Image, ImageLayout.General, mixedTarget.Image, ImageLayout.TransferDstOptimal, 1, in whole);
        if (maxX > minX && maxY > minY)
        {
            Barrier(mixedTarget.Image, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit, PipelineStageFlags.TransferBit,
                PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
            var own = new ImageCopy
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                SrcOffset = new Offset3D(minX, minY, 0),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                DstOffset = new Offset3D(minX, minY, 0),
                Extent = new Extent3D((uint)(maxX - minX), (uint)(maxY - minY), 1),
            };
            CostCopy(own.Extent, rt.Format);
            _vk.CmdCopyImage(Cmd, sceneStartCopy.Shadow.Image, ImageLayout.General, mixedTarget.Image, ImageLayout.TransferDstOptimal, 1, in own);
        }

        Barrier(mixedTarget.Image, ImageLayout.TransferDstOptimal, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit);
        mixedTarget.Version++;
        mixedTarget.Dirty = false;
        return mixedTarget;
    }

    /// <summary>Multisampled scenes always keep a scene-start copy: their first rendering loads the samples from it.</summary>
    private void EnsureSceneStartCopy(RenderTarget rt)
    {
        if (!_sceneStartCopies.ContainsKey(rt))
        {
            CreateSceneStartCopy(rt);
        }
    }

    /// <summary>The scene-start copy viewed as <paramref name="format"/> (same texel size as the surface).</summary>
    private ImageView SceneStartCopyView(RenderTarget rt, Format format)
    {
        SceneStartCopy sceneStartCopy = _sceneStartCopies[rt];
        if (format == sceneStartCopy.Shadow.Format)
        {
            return sceneStartCopy.Shadow.View;
        }

        if (sceneStartCopy.Views.TryGetValue(format, out ImageView v))
        {
            return v;
        }

        return sceneStartCopy.Views[format] = CreateView(sceneStartCopy.Shadow.Image, format, ImageAspectFlags.ColorBit, 1, 1, false, default);
    }

    private void DestroySceneStartCopyLater(RenderTarget rt, bool now = false)
    {
        if (!_sceneStartCopies.Remove(rt, out SceneStartCopy? sceneStartCopy))
        {
            return;
        }

        Release(() =>
        {
            foreach (ImageView v in sceneStartCopy.Views.Values)
            {
                _vk.DestroyImageView(_dev, v, null);
            }

            _vk.DestroyImageView(_dev, sceneStartCopy.Shadow.View, null);
            _vk.DestroyImage(_dev, sceneStartCopy.Shadow.Image, null);
            _imagePool.Free(sceneStartCopy.Mem);
            if (sceneStartCopy.Mixed is { } mixed)
            {
                if (mixed.SampledView.Handle != 0)
                {
                    _vk.DestroyImageView(_dev, mixed.SampledView, null);
                }

                _vk.DestroyImageView(_dev, mixed.View, null);
                _vk.DestroyImage(_dev, mixed.Image, null);
                _imagePool.Free(sceneStartCopy.MixedMem);
            }
        }, now);
    }

    /// <summary>At dispose: the scene-start copies of the surfaces still alive (a copy is otherwise released only with
    /// its surface, DestroySceneStartCopyLater).</summary>
    private void DestroySceneStartCopies()
    {
        foreach (RenderTarget rt in _sceneStartCopies.Keys.ToArray())
        {
            DestroySceneStartCopyLater(rt, now: true);
        }
    }

    private void CreateSceneStartCopy(RenderTarget rt)
    {
        (Image img, ImageView view, ImageMemoryPool.Allocation mem) = CreateImage(MemCat.Region, rt.ImgW, rt.ImgH, rt.Format, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit,
            ImageAspectFlags.ColorBit, mutable: true);
        var shadow = new RenderTarget
        {
            Address = rt.Address,
            Width = rt.Width,
            Height = rt.Height,
            ColorFormat = rt.ColorFormat,
            Stride = rt.Stride,
            Format = rt.Format,
            Image = img,
            View = view,
            Version = 0,
            Scale = rt.Scale,
        };
        _sceneStartCopies[rt] = new SceneStartCopy { Shadow = shadow, Mem = mem };
    }

    /// <summary>Called when a scene begins: refreshes the copy of a surface that its own draws sample.</summary>
    private void CaptureSceneStart(RenderTarget rt)
    {
        if (!_sceneStartCopies.TryGetValue(rt, out SceneStartCopy? sceneStartCopy))
        {
            return;
        }

        // a render-to-single-sampled MSAA scene loads its samples from the surface itself: the copy is only for
        // textures that sample the surface, refreshed when one did
        if (_multisampled && _msRtss && !sceneStartCopy.SelfSampled)
        {
            sceneStartCopy.Valid = false;
            return;
        }

        RenderTarget renderTarget = sceneStartCopy.Shadow;
        EndRendering();
        rt.Dirty = true;
        SyncRenderTargetForRead(rt);
        Barrier(renderTarget.Image, sceneStartCopy.Valid ? ImageLayout.General : ImageLayout.Undefined, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit, AccessFlags.TransferWriteBit);
        var copy = new ImageCopy
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            Extent = new Extent3D(rt.ImgW, rt.ImgH, 1),
        };
        DevStampOp();
        CostCopy(copy.Extent, rt.Format);
        _vk.CmdCopyImage(Cmd, rt.Image, ImageLayout.General, renderTarget.Image, ImageLayout.TransferDstOptimal, 1, in copy);
        Barrier(renderTarget.Image, ImageLayout.TransferDstOptimal, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit);
        renderTarget.Version++;
        renderTarget.Dirty = false;
        sceneStartCopy.Valid = true;
    }
}
