using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Internal resolution below native (VITASHARP_RES_SCALE=0.75 or 0.5, for slow phone GPUs) or above it (2, 3 or 4: the
/// desktop's "Resolução interna" per game, like PCSX2's upscaling); native by default. Like Vita3K's resolution
/// multiplier: colour targets and their depth/stencil images are created at <see cref="_resScale"/> times the guest
/// size, scenes render with the viewport, scissor, render area and line width scaled (shaders see gl_FragCoord in
/// guest pixels through res_multiplier), and textures that sample a target read the scaled image directly through
/// normalised coordinates. Fragment work and attachment bandwidth drop with the pixel count.
/// <para>
/// Guest pixel coordinates stay the API of every target (<see cref="RenderTarget.Width"/>): transfers that need guest
/// layout (writebacks, the CDRAM mirror that reinterpreted and mapped reads use, frame dumps) go through a native-size
/// copy (<see cref="NativeImageOf"/>, a nearest blit), and the guest memory a target starts from is uploaded at native
/// size and blitted down. Region, scene-start and framebuffer-fetch copies work in scaled pixels. Depth and stencil
/// planes of scaled scenes are not mirrored for mapped reads (those read guest memory, as with an unsynchronised
/// surface in Vita3K). Above native, stencil textures go through a scratch buffer (the scaled plane is larger than the
/// guest surface), so do the packed scaled rows of reinterpreted reads, and frame dumps/screenshots are taken at the internal
/// resolution. Targets smaller than <see cref="ResScaleMinSize"/> pixels in either direction, and formats the
/// GPU cannot blit, stay native.
/// </para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>VITASHARP_RES_SCALE: 1 (native) unless set to a value in [0.25, 1) or to a whole factor 2-4.</summary>
    private static readonly float s_envResScale = ParseResScale(Environment.GetEnvironmentVariable(EnvVars.ResScale));

    /// <summary>This renderer's scale: <see cref="VulkanRendererOptions.ResScale"/> when set, else <see cref="s_envResScale"/>.</summary>
    internal readonly float _resScale;

    /// <summary>This renderer's internal resolution factor (1 = native).</summary>
    public float InternalScale => _resScale;

    /// <summary>Largest internal resolution factor (4x: 3840x2176 for a 960x544 surface).</summary>
    internal const float MaxResScale = 4f;

    /// <summary>Targets with a side below this stay at native size (lookup tables, luminance reductions).</summary>
    private const uint ResScaleMinSize = 32;

    internal static float ParseResScale(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return 1f;
        }

        if (!float.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v))
        {
            return 1f;
        }

        if (v is >= 0.25f and < 1f)
        {
            return v;
        }
        // above native only whole factors (PCSX2's 2x-4x): every guest pixel is a block of attachment pixels, so
        // scissors, region copies and fetch copies stay on pixel edges
        float k = MathF.Round(v);
        return k is >= 2f and <= MaxResScale && MathF.Abs(v - k) < 0.01f ? k : 1f;
    }

    /// <summary>The session log's line for a renderer's scale: "Internal resolution: 2x (1920x1088)", or "native".</summary>
    public static string InternalResolutionLine(float scale)
    {
        if (scale == 1f)
        {
            return "Internal resolution: native (960x544)";
        }

        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Internal resolution: {scale:0.##}x ({ScaleDim(960, scale)}x{ScaleDim(544, scale)})");
    }

    /// <summary>A guest dimension at scale <paramref name="s"/> (at least 1 pixel).</summary>
    private static uint ScaleDim(uint v, float s) => s == 1f ? v : Math.Max(1u, (uint)MathF.Round(v * s));

    private readonly Dictionary<Format, bool> _blitOk = new();

    /// <summary>The scale a new colour target of this size and host format gets.</summary>
    private float TargetScale(uint w, uint h, Format f)
    {
        if (_resScale == 1f || w < ResScaleMinSize || h < ResScaleMinSize)
        {
            return 1f;
        }

        if (!_blitOk.TryGetValue(f, out bool ok))
        {
            _core.Vk.GetPhysicalDeviceFormatProperties(_core.Physical, f, out FormatProperties props);
            const FormatFeatureFlags Need = FormatFeatureFlags.BlitSrcBit | FormatFeatureFlags.BlitDstBit;
            _blitOk[f] = ok = (props.OptimalTilingFeatures & Need) == Need;
            if (!ok)
            {
                Log.Warn($"[gpu] resolution scale: {f} cannot be blitted, its targets stay at native size");
            }
        }
        return ok ? _resScale : 1f;
    }

    /// <summary>Targets kept at guest size below native scale (<see cref="KeepTargetNative"/>), by the key of
    /// _renderTargets.</summary>
    private readonly HashSet<(uint Address, uint Width, uint Height, uint ColorFormat)> _nativeTargets = new();

    /// <summary>Targets kept native at most (a game has one or two).</summary>
    private const int MaxNativeTargets = 256;

    /// <summary>
    /// A fragment program that stores to memory and reads its own pixel position (global registers: the pixel, the
    /// tile) writes one place per guest pixel. Below native scale the target has fewer pixels than the surface, so some
    /// places would never be written, whatever the registers say: such a target is made at guest size from its next
    /// scene on, with the pixels it has. Targets no such program draws into keep the internal resolution. A scene that
    /// loads or stores its depth shares that surface with scaled scenes: its target stays scaled.
    /// </summary>
    private void KeepTargetNative(RenderTarget target)
    {
        if (_scene?.Depth is { } depth && (depth.ForceLoad || depth.ForceStore))
        {
            Log.WarnOnce($"native-target-depth-{target.Address:X8}", $"[gpu] resolution scale: a program that stores by pixel position draws into 0x{target.Address:X8} {target.Width}x{target.Height} with a loaded or stored depth surface: the target stays at scale {target.Scale:0.##} and some stores are missing");
            return;
        }

        AddNativeTarget(target, "a program that stores by pixel position draws into it");
    }

    /// <summary>The program reads its pixel's position from the global registers (Core.Gxm.Shader.GlobalRegisters).</summary>
    private static bool ReadsPixelPosition(Core.Gxm.Shader.GeneratedShader shader) =>
        (shader.OptionsRead & shader.OptionValues & Core.Gxm.Shader.ShaderOptions.PixelPositionRegisters) != 0;

    private readonly HashSet<ulong> _scaledPositionPrograms = new();
    private long _statScaledPositionDraws;

    /// <summary>For the log and the F8 report: below native scale a program that reads its pixel's position gets the
    /// guest's, but it does not run for every guest pixel.</summary>
    private void CountScaledPositionDraw(RenderTarget target, FsEntry fs)
    {
        _statScaledPositionDraws++;
        if (_scaledPositionPrograms.Add(fs.ProgramHash))
        {
            Log.Warn($"[gpu] resolution scale: fragment program {fs.ProgramHash:X16} reads the pixel position on 0x{target.Address:X8} {target.Width}x{target.Height} at scale {target.Scale:0.##}: not every guest pixel is drawn");
        }
    }

    private void AddNativeTarget(RenderTarget target, string reason)
    {
        if (_nativeTargets.Count < MaxNativeTargets && _nativeTargets.Add((target.Address, target.Width, target.Height, target.ColorFormat)))
        {
            Log.Info($"[gpu] resolution scale: render target 0x{target.Address:X8} {target.Width}x{target.Height} fmt 0x{target.ColorFormat:X8} is kept at native size from its next scene on: {reason}");
        }
    }

    /// <summary>VITASHARP_BLOCK_NATIVE=0 (A/B): <see cref="KeepBlockTargetNative"/> off.</summary>
    internal static bool KeepBlockTargets { get; set; } = Environment.GetEnvironmentVariable(EnvVars.BlockNative) != "0";

    /// <summary>
    /// A draw limited to a small rectangle (<see cref="s_writebackRegionMaxPixels"/>) of a target whose pixels go back
    /// to guest memory after every scene: the last step of a reduction, a block of values the CPU reads (exposure,
    /// picking). Below native scale the block's last column or row may fall between pixel centres and is then never
    /// drawn; the CPU reads the clear colour there, and Killzone Mercenary's floats became -1.7e38 (exposure_* in the
    /// test game). The target is made at guest size from its next scene on, like one that programs store by position
    /// into (<see cref="KeepTargetNative"/>). Such targets have at most <see cref="s_writebackMaxPixels"/> pixels.
    /// </summary>
    private void KeepBlockTargetNative(in DrawState drawState)
    {
        RenderTarget target = _renderTarget!;
        if (!KeepBlockTargets || !SmallScaledTarget(target))
        {
            return;
        }

        (int x0, int y0, int x1, int y1) = DrawnRectangle(in drawState, target);
        uint pixels = (uint)(x1 - x0) * (uint)(y1 - y0);
        if (pixels != 0 && pixels <= s_writebackRegionMaxPixels && pixels != _sceneW * _sceneH) // (not a small target drawn whole)
        {
            AddNativeTarget(target, "a draw was limited to a small block of it, which the CPU may read");
        }
    }

    /// <summary>A scaled target small enough to go back to guest memory whole, whose scene neither loads nor stores its
    /// depth (a surface shared with scaled scenes): one that may be made at guest size.</summary>
    private bool SmallScaledTarget(RenderTarget target) =>
        target.Scale < 1f && target.Address != 0 && !_msaaNoDownscale && target.Width * target.Height <= s_writebackMaxPixels
        && _scene?.Depth is not ({ ForceLoad: true } or { ForceStore: true });

    /// <summary>VITASHARP_VIS_NATIVE=0 (A/B): <see cref="KeepVisibilityTargetNative"/> off.</summary>
    internal static bool KeepVisibilityTargets { get; set; } = Environment.GetEnvironmentVariable(EnvVars.VisNative) != "0";

    /// <summary>
    /// A visibility test in a small target: the boxes of distant objects cover a pixel or two there. Below native scale
    /// such a box may lie between the pixel centres: it passes no sample and the game reads "hidden". Killzone Mercenary
    /// tests about 70 boxes a frame in 128x64 pixels of a 384x192 target; in a replayed capture without MSAA, 12 of the
    /// 70 sets of answers had a box that was visible at 1x and hidden at 0.75x, and none with this rule. The target is
    /// made at guest size from its next scene on, as in
    /// <see cref="KeepBlockTargetNative"/>. Larger targets keep the scale, their counts divided by its area.
    /// </summary>
    private void KeepVisibilityTargetNative(DrawCommand draw)
    {
        RenderTarget target = _renderTarget!;
        if (KeepVisibilityTargets && draw.VisAddress != 0 && SmallScaledTarget(target))
        {
            AddNativeTarget(target, "visibility tests are drawn into it");
        }
    }

    /// <summary>Whether the target of this key is kept at guest size (<see cref="KeepTargetNative"/>).</summary>
    private bool KeptNative(uint address, uint width, uint height, uint colorFormat) =>
        _resScale < 1f && _nativeTargets.Count > 0 && _nativeTargets.Contains((address, width, height, colorFormat));

    /// <summary>Scale of the current scene's attachments: the colour target's, or <see cref="_colorlessSceneScale"/> in a
    /// scene without a colour surface.</summary>
    private float RtScale => _renderTarget?.Scale ?? _colorlessSceneScale;

    /// <summary>Scale of the current scene when it has no colour surface (<see cref="ColorlessSceneScale"/>).</summary>
    private float _colorlessSceneScale = 1f;

    /// <summary>
    /// The scale a scene without a colour surface renders its depth/stencil at. On the Vita a depth/stencil surface is
    /// one block of memory whatever scene uses it, so a depth-only scene (a depth pre-pass, occlusion queries, a stencil
    /// mask) and the colour scenes that load the surface after it must share one image here too, of the scale the
    /// colour scenes give it: the scale of the image of that surface a colour scene used last, else the scale a colour
    /// target of the scene's size would get. At native scale the colour-less scene rendered into a separate native image; Assassin's
    /// Creed III Liberation clears its depth/stencil in such a scene before the 3D scene loads it, so at 2x the 3D scene
    /// loaded the 2x image the HUD had written stencil into the frame before, and its geometry failed the stencil test
    /// under the HUD panels, which then blended over black.
    /// </summary>
    private float ColorlessSceneScale(DepthSurfaceInfo? depthSurfaceInfo, uint width, uint height)
    {
        if (_resScale == 1f)
        {
            return 1f;
        }

        uint depthAddr = depthSurfaceInfo?.DepthData ?? 0;
        uint keyAddr = depthAddr != 0 ? depthAddr : depthSurfaceInfo?.StencilData ?? 0;
        if (keyAddr != 0)
        {
            DepthTarget? latest = null;
            foreach (KeyValuePair<(uint KeyAddr, uint W, uint H, SampleCountFlags Samples), DepthTarget> entry in _depthTargets)
            {
                if (entry.Key.KeyAddr == keyAddr && entry.Value.LastColorScene > (latest?.LastColorScene ?? 0))
                {
                    latest = entry.Value;
                }
            }

            if (latest != null)
            {
                return latest.Scale;
            }
        }
        return width < ResScaleMinSize || height < ResScaleMinSize ? 1f : _resScale;
    }

    /// <summary>A scene-space length (guest pixels) in attachment pixels at <paramref name="scale"/>.</summary>
    private static uint ScaledLen(uint v, float scale) => scale == 1f ? v : scale == 2f ? v * 2 : (uint)MathF.Round(v * scale);

    /// <summary>Start (floor) and end (ceiling) of a guest pixel range at <paramref name="scale"/>: the scaled range covers it.</summary>
    private static long ScaledLo(long v, float scale) => scale == 1f ? v : scale == 2f ? v * 2 : (long)MathF.Floor(v * scale);
    private static long ScaledHi(long v, float scale) => scale == 1f ? v : scale == 2f ? v * 2 : (long)MathF.Ceiling(v * scale);

    /// <summary>A scissor in guest pixels at a fractional scale: the attachment pixels whose centres lie inside it.</summary>
    private Rect2D ScaleScissor(Rect2D r, float scale)
    {
        Extent2D area = SceneArea;
        int x0 = (int)Math.Min(MathF.Round(r.Offset.X * scale), area.Width), y0 = (int)Math.Min(MathF.Round(r.Offset.Y * scale), area.Height);
        int x1 = (int)Math.Clamp(MathF.Round((r.Offset.X + r.Extent.Width) * scale), x0, area.Width);
        int y1 = (int)Math.Clamp(MathF.Round((r.Offset.Y + r.Extent.Height) * scale), y0, area.Height);
        return new Rect2D(new Offset2D(x0, y0), new Extent2D((uint)(x1 - x0), (uint)(y1 - y0)));
    }

    private void EnsureNativeImage(RenderTarget rt)
    {
        if (rt.NativeImage.Handle != 0)
        {
            return;
        }

        (rt.NativeImage, rt.NativeView, rt.NativeMem) = CreateImage(MemCat.Region, rt.Width, rt.Height, rt.Format,
            ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit, ImageAspectFlags.ColorBit, mutable: true);
        Barrier(rt.NativeImage, ImageLayout.Undefined, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit, 0, AccessFlags.TransferWriteBit);
        rt.NativeVersion = -1;
    }

    /// <summary>
    /// The target's pixels at guest size in GENERAL layout, for transfers that address guest pixels: the image itself
    /// at native scale, else its native copy, refreshed (nearest blit, raw bits kept for same-format copies) when the
    /// target changed. Recorded outside renderings (callers end or pause the rendering first).
    /// </summary>
    private Image NativeImageOf(RenderTarget rt)
    {
        if (rt.Scale == 1f)
        {
            return rt.Image;
        }

        EnsureNativeImage(rt);
        if (rt.NativeVersion == rt.Version)
        {
            return rt.NativeImage;
        }

        rt.NativeVersion = rt.Version;
        Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        Barrier(rt.NativeImage, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit | AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
        Blit(rt.Image, rt.ImgW, rt.ImgH, rt.NativeImage, rt.Width, rt.Height, Filter.Nearest);
        Barrier(rt.NativeImage, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit);
        return rt.NativeImage;
    }

    /// <summary>
    /// <see cref="NativeImageOf"/> for one guest-pixel rectangle (region writebacks of large targets): only that part
    /// of the native copy is refreshed, unless the whole copy is current anyway.
    /// </summary>
    private Image NativeRectOf(RenderTarget rt, uint x, uint y, uint w, uint h)
    {
        if (rt.Scale == 1f)
        {
            return rt.Image;
        }

        if (x == 0 && y == 0 && w >= rt.Width && h >= rt.Height)
        {
            return NativeImageOf(rt);
        }

        EnsureNativeImage(rt);
        if (rt.NativeVersion == rt.Version)
        {
            return rt.NativeImage;
        }

        Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        Barrier(rt.NativeImage, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit | AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
        var blit = new ImageBlit
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
        };
        float s = rt.Scale;
        int sx0 = (int)ScaledLo(x, s), sy0 = (int)ScaledLo(y, s);
        int sx1 = (int)Math.Min(ScaledHi(x + w, s), rt.ImgW), sy1 = (int)Math.Min(ScaledHi(y + h, s), rt.ImgH);
        if (sx1 <= sx0 || sy1 <= sy0)
        {
            return rt.NativeImage;
        }

        blit.SrcOffsets[0] = new Offset3D(sx0, sy0, 0);
        blit.SrcOffsets[1] = new Offset3D(sx1, sy1, 1);
        blit.DstOffsets[0] = new Offset3D((int)x, (int)y, 0);
        blit.DstOffsets[1] = new Offset3D((int)(x + w), (int)(y + h), 1);
        _vk.CmdBlitImage(Cmd, rt.Image, ImageLayout.General, rt.NativeImage, ImageLayout.General, 1, in blit, Filter.Nearest);
        Barrier(rt.NativeImage, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit);
        return rt.NativeImage;
    }

    /// <summary>Upload target of guest-layout pixels for <paramref name="rt"/>: its native copy when scaled (then
    /// <see cref="NativeToScaled"/> brings them into the image), else the image.</summary>
    private Image UploadImageOf(RenderTarget rt)
    {
        if (rt.Scale == 1f)
        {
            return rt.Image;
        }

        EnsureNativeImage(rt);
        Barrier(rt.NativeImage, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit | AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
        return rt.NativeImage;
    }

    /// <summary>After an upload into <see cref="UploadImageOf"/>: the native copy is blitted into the scaled image.</summary>
    private void NativeToScaled(RenderTarget rt)
    {
        if (rt.Scale == 1f)
        {
            return;
        }

        Barrier(rt.NativeImage, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        Blit(rt.NativeImage, rt.Width, rt.Height, rt.Image, rt.ImgW, rt.ImgH, Filter.Nearest);
        rt.NativeVersion = rt.Version;
    }

    // ------------------------------------------------------------------ reinterpretation at the internal resolution

    /// <summary>Targets whose image is in the CDRAM mirror in scaled layout (packed rows of <see cref="RenderTarget.ImgW"/>
    /// pixels at the target's address), with the version copied. The native layout (<see cref="_mirroredRt"/>) and this
    /// one share the memory: writing either drops the other.</summary>
    private readonly Dictionary<RenderTarget, long> _mirroredRtScaled = new();

    /// <param name="Own">The offset is in the target's own buffer (<see cref="RenderTarget.ScaledRows"/>, above native), not in the mirror.</param>
    private readonly record struct ReinterpretGeo(ulong Offset, uint RowTexels, uint W, uint H, uint CopyW, uint CopyH, bool Own = false);

    /// <summary>
    /// Where a linear texture of another texel size that reads a scaled target's memory lies in the scaled mirror
    /// layout (Uncharted's 720x408 F32F32 G-buffer sampled as two 1440x408 U8U8U8U8 / S8S8S8S8 textures at +0 and
    /// +4): rows of the texture must be rows of the surface, and the bytes of a scaled row must split into whole
    /// texels. Null at native scale or when the layouts do not line up (the native mirror is used then).
    /// </summary>
    private ReinterpretGeo? ScaledReinterpretGeometry(RenderTarget rt, uint addr, uint w, uint h, uint texRow, uint rtBpp, uint texBpp)
    {
        if (rt.Scale == 1f)
        {
            return null;
        }

        uint rowBytes = rt.Stride * rtBpp;
        if (texRow != rowBytes || addr < rt.Address)
        {
            return null;
        }

        uint scaledRowBytes = rt.ImgW * rtBpp;
        if (scaledRowBytes % texBpp != 0)
        {
            return null;
        }

        uint off = addr - rt.Address, y0 = off / rowBytes, xb = off % rowBytes;
        uint px = xb / rtBpp, within = xb % rtBpp;
        if (y0 >= rt.Height || px >= rt.Width)
        {
            return null;
        }

        float s = rt.Scale;
        uint sy0 = Math.Min((uint)ScaledLo(y0, s), rt.ImgH - 1), spx = Math.Min((uint)ScaledLo(px, s), rt.ImgW - 1);
        ulong start = (ulong)sy0 * scaledRowBytes + (ulong)spx * rtBpp + within;
        if (start % texBpp != 0)
        {
            return null;
        }
        // the texture's width in surface pixels, scaled, then in texels of the texture
        uint spanPx = Math.Max(1, (uint)((ulong)w * texBpp / rtBpp));
        uint sw = Math.Max(1, (uint)((ulong)ScaleDim(spanPx, s) * rtBpp / texBpp));
        uint maxW = (uint)((scaledRowBytes - (start % scaledRowBytes)) / texBpp);
        uint sh = ScaleDim(h, s);
        uint copyW = Math.Min(sw, maxW), copyH = Math.Min(sh, rt.ImgH - sy0);
        if (copyW == 0 || copyH == 0)
        {
            return null;
        }
        // above native a scaled row is longer than the surface's stride and the scaled layout does not fit in the
        // target's memory: it goes into a buffer of the target's own (ScaledRowsOf)
        if (s > 1f)
        {
            return new ReinterpretGeo(start, scaledRowBytes / texBpp, sw, sh, copyW, copyH, Own: true);
        }

        return new ReinterpretGeo(rt.Address - Core.Memory.GuestMemory.CdramStart + start, scaledRowBytes / texBpp, sw, sh, copyW, copyH);
    }

    /// <summary>Copies a scaled target into the mirror in scaled layout when it changed (see <see cref="_mirroredRtScaled"/>).</summary>
    private bool MirrorRenderTargetScaled(RenderTarget rt)
    {
        if (!ImageHoldsGuestBytes(rt) || rt.ImgW > rt.Stride)
        {
            return false;
        }

        rt.LastTouchedFrame = FrameCount;
        if (_mirroredRtScaled.TryGetValue(rt, out long v) && v == rt.Version)
        {
            return true;
        }

        _mirroredRtScaled[rt] = rt.Version;
        _mirroredRt.Remove(rt);
        rt.Dirty = true;
        SyncRenderTargetForRead(rt);
        EndRendering();
        BufferBarrier(_mirror, PipelineStageFlags.VertexShaderBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
            AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit, AccessFlags.TransferWriteBit);
        var region = new BufferImageCopy
        {
            BufferOffset = rt.Address - Core.Memory.GuestMemory.CdramStart,
            BufferRowLength = rt.ImgW,
            BufferImageHeight = rt.ImgH,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(rt.ImgW, rt.ImgH, 1),
        };
        _vk.CmdCopyImageToBuffer(Cmd, rt.Image, ImageLayout.General, _mirror, 1, in region);
        BufferBarrier(_mirror, PipelineStageFlags.TransferBit, PipelineStageFlags.VertexShaderBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit);
        return true;
    }

    /// <summary>
    /// Above native: the target's image in packed scaled rows in its own buffer (refreshed when it changed), for
    /// reinterpreted reads at the internal resolution. Default when the format cannot be copied raw.
    /// </summary>
    private Silk.NET.Vulkan.Buffer ScaledRowsOf(RenderTarget rt)
    {
        int guestBpp = Formats.ColorBytesPerPixel(rt.ColorFormat);
        if (!ImageHoldsGuestBytes(rt))
        {
            return default;
        }

        rt.LastTouchedFrame = FrameCount;
        if (rt.ScaledRows.Handle == 0)
        {
            (rt.ScaledRows, rt.ScaledRowsMem) = _core.CreateDeviceBuffer((ulong)rt.ImgW * rt.ImgH * (uint)guestBpp,
                BufferUsageFlags.TransferDstBit | BufferUsageFlags.TransferSrcBit, MemCat.Region);
        }

        if (rt.ScaledRowsVersion == rt.Version)
        {
            return rt.ScaledRows;
        }

        rt.ScaledRowsVersion = rt.Version;
        rt.Dirty = true;
        SyncRenderTargetForRead(rt);
        EndRendering();
        BufferBarrier(rt.ScaledRows, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit, AccessFlags.TransferWriteBit);
        var region = new BufferImageCopy
        {
            BufferRowLength = rt.ImgW,
            BufferImageHeight = rt.ImgH,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(rt.ImgW, rt.ImgH, 1),
        };
        _vk.CmdCopyImageToBuffer(Cmd, rt.Image, ImageLayout.General, rt.ScaledRows, 1, in region);
        BufferBarrier(rt.ScaledRows, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        return rt.ScaledRows;
    }

    /// <summary>
    /// Above native: the <see cref="Core.Gxm.Shader.ShaderGenerator.RtReinterpretFlag"/> bits of each fragment texture
    /// unit that will read a render target through <see cref="ReinterpretRenderTarget"/> with a smaller texel (null when
    /// none does, always at native or below). Such units are sampled at the native texel mapping in the shader.
    /// Whatever the filter: a game reads such bytes at texel centres (Resistance's G-buffer has a linear min filter, and
    /// at native its uv lands on the centre, where filtering returns the texel), and a blend of reinterpreted bytes
    /// has no meaning to keep.
    /// </summary>
    private uint[]? RtReinterpretHints(GxmTextureDesc[] tex, uint used)
    {
        if (_resScale <= 1f || used == 0)
        {
            return null;
        }

        uint[]? bits = null;
        for (int i = 0; i < 16 && i < tex.Length; i++)
        {
            if ((used & (1u << i)) == 0)
            {
                continue;
            }

            GxmTextureDesc gxmTextureDesc = tex[i];
            if (gxmTextureDesc.TextureType is not (GxmTextureDesc.TypeLinear or GxmTextureDesc.TypeLinearStrided))
            {
                continue;
            }

            uint addr = gxmTextureDesc.DataAddress;
            if (addr < Core.Memory.GuestMemory.CdramStart || addr >= Core.Memory.GuestMemory.CdramEnd)
            {
                continue;
            }

            TexFormatInfo info = Formats.Texture(GxmFormats.BaseOf(gxmTextureDesc.Format));
            if (info.Compressed || info.Convert != TexConvert.None || info.BitsPerPixel < 8 || info.BitsPerPixel % 8 != 0)
            {
                continue;
            }

            uint texBpp = (uint)info.BitsPerPixel / 8;
            foreach (RenderTarget rt in TargetsContaining(addr))
            {
                uint rtBpp = (uint)Formats.ColorBytesPerPixel(rt.ColorFormat);
                if (addr < rt.Address || addr >= rt.Address + rt.Stride * rtBpp * rt.Height)
                {
                    continue;
                }
                // texels that split a pixel (r texels per pixel); wider texels keep sampling as before
                if (texBpp >= rtBpp || rtBpp % texBpp != 0)
                {
                    break;
                }

                uint texRow = gxmTextureDesc.TextureType == GxmTextureDesc.TypeLinearStrided ? gxmTextureDesc.StrideBytes : Align(gxmTextureDesc.Width, 8) * texBpp;
                ReinterpretGeo? geo = ScaledReinterpretGeometry(rt, addr, gxmTextureDesc.Width, gxmTextureDesc.Height, texRow, rtBpp, texBpp);
                int k = geo is { Own: true } && !ImageHoldsGuestBytes(rt) ? 1 : geo != null ? (int)rt.Scale : 1;
                // a native target read by a native scene needs nothing
                if (k == 1 && RtScale <= 1f)
                {
                    break;
                }

                bits ??= new uint[16];
                bits[i] = Core.Gxm.Shader.ShaderGenerator.RtReinterpretHint(k, (int)(rtBpp / texBpp));
                break;
            }
        }
        return bits;
    }

    private void ReleaseNativeImage(RenderTarget rt, bool now)
    {
        _mirroredRtScaled.Remove(rt);
        if (rt.ScaledRows.Handle != 0)
        {
            (Silk.NET.Vulkan.Buffer b, DeviceMemory m) = (rt.ScaledRows, rt.ScaledRowsMem);
            rt.ScaledRows = default;
            rt.ScaledRowsVersion = -1;
            Release(() => _core.DestroyBuffer(b, m), now);
        }
        if (rt.NativeImage.Handle == 0)
        {
            return;
        }

        (Image img, ImageView view, ImageMemoryPool.Allocation mem) = (rt.NativeImage, rt.NativeView, rt.NativeMem);
        rt.NativeImage = default;
        Release(() =>
        {
            _vk.DestroyImageView(_dev, view, null);
            _vk.DestroyImage(_dev, img, null);
            _imagePool.Free(mem);
        }, now);
    }

    private long _statNativeScenes, _statNativeExtraPixels;

    /// <summary>A scene on a target kept at guest size: what it renders more than at the internal resolution, at most
    /// (its whole surface), for the report.</summary>
    private void CountNativeScene(RenderTarget target)
    {
        if (target.Scale != 1f || !KeptNative(target.Address, target.Width, target.Height, target.ColorFormat))
        {
            return;
        }

        _statNativeScenes++;
        _statNativeExtraPixels += (long)target.Width * target.Height - (long)ScaleDim(target.Width, _resScale) * ScaleDim(target.Height, _resScale);
    }

    private string ResScaleReport()
    {
        if (_resScale == 1f)
        {
            return "";
        }

        string scale = $"; resolution scale {_resScale:0.##}";
        return (_nativeTargets.Count == 0
            ? scale
            : $"{scale} ({_nativeTargets.Count} targets kept native), {_statNativeScenes} scenes on them with {_statNativeExtraPixels / 1000} k pixels more than scaled in {_presentCount} frames")
            + (_statScaledPositionDraws == 0 ? "" : $"; {_statScaledPositionDraws} draws of {_scaledPositionPrograms.Count} programs read the pixel position on a scaled target")
            + FloatBlockReport();
    }
}
