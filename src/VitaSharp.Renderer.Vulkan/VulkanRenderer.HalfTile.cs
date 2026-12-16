using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Half-float output registers on a U8U8U8U8 surface. On the PS Vita the tile buffer keeps every pixel's output
/// registers for the whole scene and converts them to the surface's format only when the tile is stored: programs
/// created with the HALF4 output register format that read the pixel back and write it again (programmable blending)
/// accumulate in half floats. The host renders straight into the 8-bit surface, which rounded and clamped the colour at
/// every draw: Killzone Mercenary's light passes over a small U8 target showed rings and a red tint.
/// <para>
/// The first such draw of a scene copies the surface into an R16G16B16A16_SFLOAT image of the same size and the scene
/// goes on there (a run), until a draw of another kind writes colour or the scene ends. What ends a rendering in between
/// (a texture over the scene's own surface, a copy) finds the colour so far stored to the surface (rounded and clamped to
/// 0..1, as the tile's store does), but the run goes on from its half floats: on the console reading memory changes no
/// register. Begun again from the stored bytes, Killzone's glow lost its last bits before the pass that adds it.
/// </para>
/// <para>
/// Only native-colour programs created with HALF4 that read the colour and keep it in halves
/// (<see cref="ShaderGenerator.MayKeepHalfColour"/>, <see cref="GeneratedShader.HalfColour"/>) start a run, in a
/// one-sample scene without surface gamma or tile-word attachment; every other scene renders exactly as before and makes
/// no image. VITASHARP_HALF_TILE=0 turns it off (A/B).
/// </para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>The format of a run's image: the HALF4 output registers as they are. Vulkan requires every device to
    /// render, blend, blit and store to it, and to blit the surface's two formats both ways.</summary>
    private const Format HalfTileFormat = Format.R16G16B16A16Sfloat;

    /// <summary>Stores per scene at most: each one copies the surface. A scene beyond it goes on in 8 bits.</summary>
    private const int MaxHalfTileStores = 8;

    private sealed class HalfTileImage
    {
        public Image Image;
        public ImageView View;
        public ImageMemoryPool.Allocation Mem;
    }

    /// <summary>VITASHARP_HALF_TILE=0 keeps the colour in the surface's 8 bits (an instance field, so that a test
    /// can compare the two).</summary>
    private readonly bool _halfTileOn = Environment.GetEnvironmentVariable(EnvVars.HalfTile)?.Trim() != "0";

    /// <summary>Run images by size (their content lives for one run).</summary>
    private readonly Dictionary<(uint Width, uint Height), HalfTileImage> _halfTileImages = new();

    /// <summary>The image of the open run, which the scene renders into instead of its surface; null without one.</summary>
    private HalfTileImage? _halfTileImage;
    private bool HalfTileOpen => _halfTileImage != null;

    /// <summary>The run drew since its image was last stored to the surface.</summary>
    private bool _halfTileUnstored;

    /// <summary>Stores in the current scene (<see cref="MaxHalfTileStores"/>).</summary>
    private int _halfTileStores;
    private long _statHalfTileRuns, _statHalfTileDraws, _statHalfTileNoMemory;

    /// <summary>A U8U8U8U8 surface (any swizzle) kept in a host image of four unsigned 8-bit channels.</summary>
    private static bool HalfTileSurface(uint colorFormat, Format hostFormat) =>
        (colorFormat & 0xF1800000) == 0 && hostFormat is Format.R8G8B8A8Unorm or Format.B8G8R8A8Unorm;

    /// <summary>The current scene can keep half floats: a one-sample U8U8U8U8 scene with 64-bit output registers rendered
    /// straight into its surface, without surface gamma or tile-word attachment.</summary>
    private bool HalfTileScene() =>
        _halfTileOn && _halfTileStores < MaxHalfTileStores && _renderTarget is { } target && _depth != null && _scene is { Multisample: 0 }
        && _scene.Color?.OutputRegisterSize != 0 // four halves take 64 bits (unknown: a GPU dump older than version 5)
        && !_multisampled && !_supersampled && !_msaaNoDownscale && !_rtGamma && !_tw1Active
        && HalfTileSurface(target.ColorFormat, target.Format);

    /// <summary>The draw reads the pixel's HALF4 registers and leaves half floats there.</summary>
    private bool HalfTileDraw(DrawCommand d, FsEntry fs)
    {
        GeneratedShader shader = fs.Gen!;
        if (!shader.UsesFragColor || shader.RawColorBits != 0 || shader.TileWord1 != TileWord1Use.None)
        {
            return false;
        }

        return fs.HalfColour ??= KeepsHalfColour(d.FragmentProgram.Info!.Program, shader, FragmentHints(d, _renderTarget?.ColorFormat ?? 0));
    }

    /// <summary>Whether the program's colour stays in halves from the read to the write. The packed shader cache does not
    /// keep that answer: a shader that came from it is translated once more (only programs that may qualify).</summary>
    private bool KeepsHalfColour(GxpProgram program, GeneratedShader shader, ShaderHints hints) =>
        ShaderGenerator.MayKeepHalfColour(program, hints)
        && (shader.HalfColour ?? ShaderGenerator.Generate(program, hints, _generatorOptions).HalfColour) == true;

    /// <summary>Before a draw is prepared: begins a run for a draw that reads its half floats back, or ends the open one
    /// when the draw is of another kind and writes colour (a draw that writes none goes on in it).</summary>
    /// <param name="mask">the draw's colour write mask</param>
    private void UpdateHalfTile(DrawCommand d, FsEntry fs, byte mask)
    {
        GeneratedShader shader = fs.Gen!;
        if (!HalfTileOpen && (mask == 0 || !shader.UsesFragColor))
        {
            return; // every other draw
        }

        if (HalfTileOpen)
        {
            bool leavesTheColour = mask == 0 && !shader.UsesFragColor && shader.RawColorBits == 0;
            if (_tw1Active || _halfTileStores >= MaxHalfTileStores || !(leavesTheColour || HalfTileDraw(d, fs)))
            {
                EndRendering();
                EndHalfTile();
            }
        }
        else if (HalfTileScene() && HalfTileDraw(d, fs))
        {
            BeginHalfTile();
        }

        if (HalfTileOpen)
        {
            _statHalfTileDraws++;
        }
    }

    private HalfTileImage GetHalfTileImage(uint width, uint height)
    {
        if (_halfTileImages.TryGetValue((width, height), out HalfTileImage? image))
        {
            return image;
        }

        image = new HalfTileImage();
        (image.Image, image.View, image.Mem) = CreateImage(MemCat.Region, width, height, HalfTileFormat, HalfTileUsage(), ImageAspectFlags.ColorBit);
        _halfTileImages[(width, height)] = image;
        return image;
    }

    private ImageUsageFlags HalfTileUsage() =>
        ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.InputAttachmentBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit
        | (HalfTileInterlock(0xF) ? ImageUsageFlags.StorageBit : 0);

    /// <summary>With pixel interlock a draw of a run reads and writes the run's image as a storage image, in primitive
    /// order, as <see cref="InterlockDraw"/> does with the surface (VulkanRenderer.Interlock.cs). Without it a draw too
    /// large for pieces would read a copy from before the draw.</summary>
    private bool HalfTileInterlock(byte mask) => _core.PixelInterlock && mask == 0xF && StorageFormatSupported(HalfTileFormat);

    /// <summary>Worker: the draws of this fragment program into a scene of surface format <paramref name="attach"/> will
    /// render into a run's image (as <see cref="UpdateHalfTile"/> decides at the draw, from what a prediction knows).</summary>
    private bool HalfTilePredicted(PipelineJob job, GeneratedShader plain, byte mask, Format attach) =>
        _halfTileOn && mask != 0 && attach == job.Scene.RtFormat && HalfTileSurface(job.Scene.ColorFormat, attach)
        && plain.UsesFragColor && plain.RawColorBits == 0 && plain.TileWord1 == TileWord1Use.None && KeepsHalfColour(job.Fs, plain, job.FetchHints!);

    /// <summary>The shader variant those draws take, from the one predicted for the surface itself.</summary>
    private ShaderHints HalfTileFetchHints(ShaderHints hints, byte mask)
    {
        bool interlock = HalfTileInterlock(mask);
        return hints with
        {
            FetchInterlock = interlock,
            FetchHalfImage = interlock,
            FetchInputAttachment = !interlock,
            FetchInputSingleSample = !interlock,
        };
    }

    /// <summary>The scene's surface is copied into a half-float image and the scene renders there from now on.</summary>
    private void BeginHalfTile()
    {
        RenderTarget target = _renderTarget!;
        HalfTileImage image;
        try
        {
            image = GetHalfTileImage(target.ImgW, target.ImgH);
        }
        catch (VkOutOfMemoryException e)
        {
            _statHalfTileNoMemory++;
            _halfTileStores = MaxHalfTileStores; // the rest of the scene blends in the surface's 8 bits
            LogOom($"[vram] out of GPU memory, half-float image {target.ImgW}x{target.ImgH}: the scene on 0x{target.Address:X8} blends in 8 bits: {e.Message}");
            return;
        }

        EndRendering();
        Barrier(target.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        // (its last run's content is not needed: the copy covers everything the scene can draw)
        Barrier(image.Image, ImageLayout.Undefined, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
        BlitSceneArea(target.Image, image.Image);
        Barrier(image.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferWriteBit,
            AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.InputAttachmentReadBit | AccessFlags.TransferReadBit);
        _halfTileImage = image;
        _rtAttachFormat = HalfTileFormat;
        target.Dirty = true;
        _statHalfTileRuns++;
        if (_drawRing is { ScenesWritten: > 0, FrameDroppedScenes: 0 } ring)
        {
            ring.Scenes[(ring.ScenesWritten - 1) & (ScenePool - 1)].HalfTileRuns++;
        }

        if (TracingScenes)
        {
            TraceLine($"[halftile] run {_statHalfTileRuns} begins before draw id={NextDrawId - 1} rt=0x{target.Address:X8}");
        }
    }

    /// <summary>The scene goes back to rendering into its surface, which holds the run's colour by now.</summary>
    private void EndHalfTile()
    {
        if (HalfTileOpen)
        {
            _halfTileImage = null;
            _rtAttachFormat = _renderTarget!.Format; // (a run never has surface gamma)
        }
    }

    /// <summary>Stores the run's image to the surface; the run goes on. Called by <see cref="EndRendering"/> when the
    /// surface must hold what the scene drew.</summary>
    private void StoreHalfTile()
    {
        RenderTarget target = _renderTarget!;
        HalfTileImage image = _halfTileImage!;
        _halfTileUnstored = false;
        _halfTileStores++;
        // (an open fetch pass ends with the first command recorded here)
        Barrier(image.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        Barrier(target.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit | PipelineStageFlags.TransferBit,
            PipelineStageFlags.TransferBit, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit | AccessFlags.ColorAttachmentWriteBit, AccessFlags.TransferWriteBit);
        BlitSceneArea(image.Image, target.Image);
        Barrier(target.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit,
            PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit | PipelineStageFlags.TransferBit | PipelineStageFlags.ColorAttachmentOutputBit,
            AccessFlags.TransferWriteBit,
            AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit | AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.InputAttachmentReadBit);
        target.Dirty = true;
        target.Version++;
        target.LastTouchedFrame = FrameCount;
        if (TracingScenes)
        {
            TraceLine($"[halftile] run {_statHalfTileRuns} stored to rt=0x{target.Address:X8} (next draw id={NextDrawId})");
        }
    }

    /// <summary>Copies the scene's render area between the surface and a run's image, texel by texel (both have the same
    /// size); the conversion to 8 bits rounds and clamps.</summary>
    private void BlitSceneArea(Image source, Image destination)
    {
        RenderTarget target = _renderTarget!;
        Extent2D area = SceneArea;
        var corner = new Offset3D((int)Math.Min(area.Width, target.ImgW), (int)Math.Min(area.Height, target.ImgH), 1);
        var blit = new ImageBlit
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
        };
        blit.SrcOffsets[1] = corner;
        blit.DstOffsets[1] = corner;
        CostCopy(2L * corner.X * corner.Y, Format.Undefined);
        _vk.CmdBlitImage(Cmd, source, ImageLayout.General, destination, ImageLayout.General, 1, in blit, Filter.Nearest);
    }

    /// <summary>"; half-float runs ..." for the PERF gpu line (and so the F8 capture); empty when no scene had one.</summary>
    private string HalfTileReport() => FormatHalfTileRuns(_statHalfTileRuns, _statHalfTileDraws, _presentCount, _statHalfTileNoMemory);

    internal static string FormatHalfTileRuns(long runs, long draws, long presents, long noMemory) =>
        runs == 0 && noMemory == 0 ? "" : string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"; half-float runs (HALF4 colour read back on U8 surfaces): {runs}, {runs / (double)Math.Max(1, presents):F2} per presented frame, {draws} draws, {noMemory} scenes in 8 bits without memory");

    private void DestroyHalfTile()
    {
        foreach (HalfTileImage image in _halfTileImages.Values)
        {
            _vk.DestroyImageView(_dev, image.View, null);
            _vk.DestroyImage(_dev, image.Image, null);
        }

        _halfTileImages.Clear();
        _halfTileImage = null;
    }
}
