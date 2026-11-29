using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>Renderer side of <see cref="AstcTranscoder"/>: when it is used and where its disk cache lives.</summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>VITASHARP_ASTC=0: BC/PVRTC fall back to RGBA8 even when the GPU samples ASTC.</summary>
    private static readonly bool s_astcAllowed = Environment.GetEnvironmentVariable(EnvVars.Astc)?.Trim() != "0";
    /// <summary>VITASHARP_ASTC_CACHE_MB: size limit of a title's ASTC disk cache (default 512 MB).</summary>
    private static readonly long s_astcCacheBytes = (long.TryParse(Environment.GetEnvironmentVariable(EnvVars.AstcCacheMb), out long mb) && mb > 0 ? mb : 512) << 20;

    private bool? _astcUsable;

    /// <summary>textureCompressionASTC_LDR is enabled and the 4x4 formats can be sampled with linear filtering.</summary>
    private bool AstcUsable => _astcUsable ??= s_astcAllowed && _core.Caps.Has(GpuFeature.TextureCompressionAstc)
        && _core.SupportsSampled(Format.Astc4x4UnormBlock) && _core.SupportsSampled(Format.Astc4x4SrgbBlock);

    private static bool IsAstc(in TexFormatInfo info) => info.Convert is TexConvert.AstcFromBc or TexConvert.AstcFromPvrtc;

    /// <summary>VITASHARP_ASTC_PRELOAD_MB: how much of the title's ASTC disk cache is read into memory at the title start,
    /// most recently used first (default TranscodeDiskCache.DefaultPreloadMb; 0 off).</summary>
    private static readonly long s_astcPreloadBytes = (long.TryParse(Environment.GetEnvironmentVariable(Core.Util.EnvVars.AstcPreloadMb), out long mb) ? mb : TranscodeDiskCache.DefaultPreloadMb) << 20;

    /// <summary>Title start: the ASTC disk cache goes into the title's shader cache folder.</summary>
    private void OpenAstcCache(string titleDir)
    {
        // a GPU that samples BCn natively never transcodes (desktop GPUs, the Android emulator's host GPU)
        if (!AstcUsable || _core.TextureCompressionBC)
        {
            return;
        }

        string dir = Path.Combine(titleDir, "astc");
        // the same title started again (a state load): keep the cache and what its read-ahead already has in memory
        if (AstcTranscoder.Disk?.Directory == dir)
        {
            return;
        }

        AstcTranscoder.Disk?.ReleasePreloaded();
        AstcTranscoder.Disk = new TranscodeDiskCache(dir, s_astcCacheBytes);
        AstcTranscoder.Disk.StartPreload(s_astcPreloadBytes);
        Log.Info($"[texcache] BC/PVRTC textures are transcoded to ASTC 4x4; disk cache {AstcTranscoder.Disk.Directory} (limit {s_astcCacheBytes >> 20} MB, {AstcTranscoder.Disk.Bytes >> 20} MB used)");
    }

    // ------------------------------------------------------------------ provisional textures (AstcMode.Provisional)

    /// <summary>VITASHARP_ASTC_PROVISIONAL_MB: memory of the uncompressed (RGBA8) images shown while their ASTC encode
    /// runs in the background (default 64 MB); a texture that would pass it is encoded on the GPU thread as before.</summary>
    internal static long AstcProvisionalLimit { get; set; } = (long.TryParse(Environment.GetEnvironmentVariable(EnvVars.AstcProvisionalMb), out long provisionalMb) && provisionalMb >= 0 ? provisionalMb : 64) << 20;

    /// <summary>Source bytes of provisional textures uploaded again as ASTC per frame, at least one texture (the swap
    /// costs an image and a staging copy on the GPU thread: spread over frames when many encodes finish at once).</summary>
    internal static long AstcRefineBytesPerFrame { get; set; } = 8L << 20;

    /// <summary>Bytes of the provisional images alive now, textures uploaded provisionally, and the ones encoded on the
    /// GPU thread instead because the provisional memory or the transcoder queue was full.</summary>
    private long _astcProvisionalBytes, _texAstcProvisional, _texAstcProvisionalOverBudget, _texAstcProvisionalQueueFull;
    private long _astcRefineFrame = -1, _astcRefineBytes;

    /// <summary>Tests: the provisional state of the texture at <paramref name="addr"/> (its image format, whether it is
    /// provisional, the levels pending), null when it is not cached.</summary>
    internal (Format ImageFormat, bool Provisional, int Pending, ImageView View)? TextureStateAt(uint addr)
    {
        foreach ((TexKey key, Texture texture) in _textures)
        {
            if (key.Data == addr)
            {
                return (texture.ImageFormat, texture.ProvisionalBytes > 0, texture.AstcPending?.Length ?? 0, texture.View);
            }
        }

        return null;
    }

    /// <summary>Host time spent in texture uploads so far (decode, transcode, staging copy) on the GPU thread
    /// (replay-gpu's frame time report).</summary>
    public long TextureUploadTicks => _texUploadTicks;

    /// <summary>Tests: bytes of the provisional images alive now.</summary>
    internal long AstcProvisionalBytes => _astcProvisionalBytes;

    /// <summary>Tests: this device transcodes BC/PVRTC to ASTC (no BCn, ASTC LDR sampled).</summary>
    internal bool AstcTranscodes => AstcUsable && !_core.TextureCompressionBC;

    /// <summary>Tests: drops the cached textures of <paramref name="addr"/> (as an eviction does), with the GPU idle.</summary>
    internal void ReleaseTexturesAt(uint addr)
    {
        List<TexKey> keys = [];
        foreach (TexKey key in _textures.Keys)
        {
            if (key.Data == addr)
            {
                keys.Add(key);
            }
        }

        foreach (TexKey key in keys)
        {
            ReleaseTexture(key, _textures[key], now: false);
        }
    }

    /// <summary>A refine of a provisional texture may run this frame (<see cref="AstcRefineBytesPerFrame"/>).</summary>
    private bool TakeAstcRefineBudget(uint bytes)
    {
        if (_astcRefineFrame != FrameCount)
        {
            _astcRefineFrame = FrameCount;
            _astcRefineBytes = 0;
        }

        if (_astcRefineBytes > 0 && _astcRefineBytes + bytes > AstcRefineBytesPerFrame)
        {
            return false;
        }

        _astcRefineBytes += bytes;
        return true;
    }

    /// <summary>RGBA8 bytes of the levels an upload of the texture writes (what its provisional image holds).</summary>
    private static long ProvisionalBytesOf(in TexLayout layout, uint baseLevel, uint mips, uint faces)
    {
        long bytes = 0;
        for (uint m = baseLevel; m < mips; m++)
        {
            bytes += (long)layout.Levels[(int)m].Width * layout.Levels[(int)m].Height * 4;
        }

        return bytes * faces;
    }

    /// <summary>
    /// Provisional mode, before an ASTC upload: probes every level the upload would transcode (memory, read-ahead,
    /// disk index; nothing is encoded) and queues the missing ones for the transcoder threads. Returns their keys
    /// (the texture is then uploaded uncompressed and again once they are settled), or null when the ASTC upload can
    /// run now, or when the provisional memory or the transcoder queue is full (it then encodes on this thread).
    /// </summary>
    private ulong[]? ProbeAstcLevels(GxmTextureDesc gxmTextureDesc, TexFormatInfo info, in TexLayout layout, uint mips, uint faces, uint baseLevel, long provisionalBytes)
    {
        if (_astcProvisionalBytes + provisionalBytes > AstcProvisionalLimit)
        {
            _texAstcProvisionalOverBudget++;
            Log.WarnOnce("astc-provisional-full", $"[texcache] the uncompressed textures shown while their ASTC encode runs reached {AstcProvisionalLimit >> 20} MB (VITASHARP_ASTC_PROVISIONAL_MB): the next ones are encoded on the GPU thread until some are done");
            return null;
        }

        ulong[]? missing;
        bool queueFull;
        AstcTranscoder.BeginProbe();
        try
        {
            for (uint face = 0; face < faces; face++)
            {
                for (uint m = baseLevel; m < mips; m++)
                {
                    MipLayout mipLayout = layout.Levels[(int)m];
                    uint baseAddr = gxmTextureDesc.DataAddress + face * layout.FaceStride + mipLayout.Offset;
                    using Texels probed = TextureDecoder.Decode(gxmTextureDesc, info, baseAddr, mipLayout.Width, mipLayout.Height, mipLayout.RowPitch, SceneYuvProfiles, out _, out _);
                }
            }
        }
        finally
        {
            missing = AstcTranscoder.EndProbe(out queueFull);
        }

        if (queueFull)
        {
            _texAstcProvisionalQueueFull++;
            Log.WarnOnce("astc-queue-full", $"[texcache] the ASTC transcoder queue holds {AstcTranscoder.QueuedSourceBytes >> 20} MB of levels: further levels are encoded on the GPU thread until it drains");
        }

        return missing;
    }

    /// <summary>The texture no longer holds a provisional image (replaced, released or kept for its content).</summary>
    private void ForgetProvisional(Texture texture)
    {
        if (texture.ProvisionalBytes > 0)
        {
            _astcProvisionalBytes -= texture.ProvisionalBytes;
            texture.ProvisionalBytes = 0;
            Volatile.Write(ref FrameLedger.AstcProvisionalBytesNow, _astcProvisionalBytes);
        }
    }

    /// <summary>The texture's image was created in another format than <paramref name="format"/> (a provisional RGBA8
    /// image whose ASTC levels are ready, or the reverse for new contents): the old image goes once the frames in flight
    /// are done with it (never into the content cache when it is provisional), and true asks the caller for a new image
    /// (then <see cref="BumpTexEpoch"/>: the texture's view changed). No delegate for the new image: passing the
    /// caller's local function as one made every texture resolve allocate its captured locals.</summary>
    private bool ReleaseImageOfOtherFormat(Texture texture, Format format)
    {
        if (texture.ImageFormat == format)
        {
            return false;
        }

        bool replace = texture.ImageFormat != Format.Undefined;
        if (replace)
        {
            ReleaseImage(texture.Image, texture.View, texture.Mem, now: false);
            ForgetProvisional(texture);
        }

        texture.ImageFormat = format;
        return replace;
    }

    private string AstcProvisionalReport() => _texAstcProvisional + _texAstcProvisionalOverBudget + _texAstcProvisionalQueueFull == 0 ? ""
        : $", {_texAstcProvisional} uploads shown uncompressed while their ASTC encode ran ({_astcProvisionalBytes >> 20} MB now, {_texAstcProvisionalOverBudget} encoded on the GPU thread over the {AstcProvisionalLimit >> 20} MB limit, {_texAstcProvisionalQueueFull} with the transcoder queue full)";
}
