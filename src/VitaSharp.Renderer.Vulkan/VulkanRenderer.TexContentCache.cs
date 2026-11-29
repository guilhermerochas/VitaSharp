using Silk.NET.Vulkan;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Images of texture contents a texture no longer shows, kept by content: a texture whose memory goes back to a content
/// it had (Killzone's streamed textures switch between a few contents: ~1.6 of its ~2.1 uploads per frame in gameplay
/// re-upload a content uploaded before) takes that image back instead of decoding, transcoding and uploading it again.
/// A texture starts keeping images from its second content change on (one that changed once may never change again), the
/// cache holds at most <see cref="ContentCacheBudget"/> bytes (least recently kept go first) and is emptied when GPU
/// memory runs out. The key is the content hash plus everything else the image depends on except the address (format,
/// size, type, mips and LOD min, stride, palette, gamma), so another texture with the same layout and content may take
/// it too. VITASHARP_TEX_CONTENT_CACHE=0 turns it off (A/B).
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private static readonly bool s_contentCacheOn = Environment.GetEnvironmentVariable(EnvVars.TexContentCache) != "0";
    private const ulong ContentCacheBudget = 48ul << 20;
    /// <summary><see cref="ContentCacheBudget"/>; tests lower it to reach the steady keep-one-evict-one state at once.</summary>
    internal ulong ContentCacheBudgetBytes { get; set; } = ContentCacheBudget;
    /// <summary>Larger textures are uploaded in place as before (one image would take much of the budget).</summary>
    private const uint ContentCacheMaxTexture = 4u << 20;

    private readonly record struct ContentKey(ulong Hash, uint Format, uint Width, uint Height, uint Type, uint Mips, uint Stride, uint Palette, bool Gamma);

    private sealed class KeptImage
    {
        public Image Image;
        public ImageView View;
        public ImageMemoryPool.Allocation Mem;
        public long Order;
        /// <summary>Where the content was read from: guest address, bytes and <see cref="Texture.SpaceId"/> (its
        /// process's end releases it, VulkanRenderer.ProcessEnd.cs).</summary>
        public uint Address, Bytes;
        public int SpaceId;
    }

    private readonly Dictionary<ContentKey, KeptImage> _contentCache = new();
    private ulong _contentCacheBytes;
    private long _contentOrder, _texContentHits;

    private static ContentKey ContentKeyOf(TexKey k, ulong hash) => new(hash, k.Format, k.Width, k.Height, k.Type, k.Mips, k.Stride, k.Palette, k.Gamma);

    /// <summary>The kept image of <paramref name="hash"/> for this key's layout, removed from the cache (now the caller's).</summary>
    private (Image, ImageView, ImageMemoryPool.Allocation)? TakeCachedContent(TexKey key, ulong hash)
    {
        if (_contentCache.Count == 0 || !_contentCache.Remove(ContentKeyOf(key, hash), out KeptImage? k))
        {
            return null;
        }

        _contentCacheBytes -= k.Mem.Size;
        (Image, ImageView, ImageMemoryPool.Allocation) taken = (k.Image, k.View, k.Mem);
        k.Mem = default;
        _spareKept = k;
        return taken;
    }

    /// <summary>The record of the last image taken back, for the next <see cref="KeepContent"/>: a texture whose
    /// contents alternate (a video picture, a double-buffered effect) takes one image back and keeps another every
    /// frame, and a new record each time was its resolve's only allocation.</summary>
    private KeptImage? _spareKept;

    /// <summary>Keeps an image the texture stops showing under its content <paramref name="hash"/> (0: unknown content,
    /// the image goes); evicts the oldest kept images over the budget.</summary>
    private void KeepContent(TexKey key, ulong hash, Image image, ImageView view, ImageMemoryPool.Allocation mem, uint bytes, int spaceId)
    {
        ContentKey contentKey = ContentKeyOf(key, hash);
        if (hash == 0 || bytes > ContentCacheMaxTexture || _contentCache.ContainsKey(contentKey))
        {
            ReleaseImage(image, view, mem, now: false);
            return;
        }
        KeptImage kept = _spareKept ?? new KeptImage();
        _spareKept = null;
        (kept.Image, kept.View, kept.Mem, kept.Order, kept.Address, kept.Bytes, kept.SpaceId) = (image, view, mem, ++_contentOrder, key.Data, bytes, spaceId);
        _contentCache[contentKey] = kept;
        _contentCacheBytes += mem.Size;
        while (_contentCacheBytes > ContentCacheBudgetBytes && _contentCache.Count > 0)
        {
            var oldest = default(KeyValuePair<ContentKey, KeptImage>);
            foreach (KeyValuePair<ContentKey, KeptImage> kv in _contentCache)
            {
                if (oldest.Value == null || kv.Value.Order < oldest.Value.Order)
                {
                    oldest = kv;
                }
            }

            _contentCache.Remove(oldest.Key);
            _contentCacheBytes -= oldest.Value.Mem.Size;
            ReleaseImage(oldest.Value.Image, oldest.Value.View, oldest.Value.Mem, now: false);
            // a video keeps one new content and evicts the oldest every frame: its record is the next one kept
            oldest.Value.Mem = default;
            _spareKept = oldest.Value;
        }
    }

    /// <summary>Releases every kept image (out of GPU memory, renderer shutdown); returns the bytes freed.</summary>
    private ulong FlushContentCache(bool now)
    {
        ulong freed = _contentCacheBytes;
        foreach (KeptImage k in _contentCache.Values)
        {
            ReleaseImage(k.Image, k.View, k.Mem, now);
        }

        _contentCache.Clear();
        _contentCacheBytes = 0;
        return freed;
    }
}
