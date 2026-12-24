using VitaSharp.Core.Io;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// ScePhotoExport / SceVideoExport / SceMusicExport: copy a file of the game into the system media library. Here the
/// file is copied (synchronously) into photo0:/video0:/music0: through the VFS, under a &lt;TITLEID&gt; folder, with a
/// numeric suffix when the name is taken; the Vita path of the copy is returned. Error codes are not documented:
/// INVALID_ARGUMENT for bad arguments / unsupported data and ENOENT for a missing source.
/// </summary>
public sealed partial class MediaExport : HleModule
{
    internal const int ERR_INVALID = SceError.INVALID_ARGUMENT, ERR_NOENT = SceError.IO_ENOENT;
    /// <summary>sizeof(VideoExportInputParam) / sizeof(VideoExportOutputParam); both start with path[1024].</summary>
    internal const int VideoInSize = 0x440, VideoOutSize = 0x408, PathMax = 1024;

    /// <summary>Test hooks: VFS, title id and clock used instead of the emulator's.</summary>
    internal Vfs? VfsOverride { get; set; }
    internal string? TitleIdOverride { get; set; }
    internal Func<DateTime>? NowOverride { get; set; }
    Vfs Vfs => VfsOverride ?? Emu.Vfs;
    string TitleId => TitleIdOverride ?? Emu.TitleId;
    DateTime Now => NowOverride?.Invoke() ?? DateTime.Now;

    /// <summary>Image extension from the magic bytes (JPEG, PNG), or null when unsupported.</summary>
    internal static string? ImageExtension(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return ".jpg";
        if (head.Length >= 8 && head[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return ".png";
        return null;
    }

    /// <summary>Host path of a game file (FIOS overlays first, like the game's own I/O).</summary>
    string? ResolveSource(string path)
    {
        string resolved = Emu is not null ? Emu.Hle.Modules.OfType<Fios2User>().FirstOrDefault()?.Resolve(path) ?? path : path;
        var host = Vfs.Resolve(resolved);
        return host != null && File.Exists(host) ? host : null;
    }

    /// <summary>Picks "&lt;device&gt;:/&lt;TITLEID&gt;/&lt;name&gt;" (name, name_1, name_2 ...) not yet used and returns
    /// (Vita path, host path).</summary>
    internal (string Vita, string Host) Destination(string device, string fileName)
    {
        string folder = string.IsNullOrEmpty(TitleId) ? "VITASHARP" : TitleId;
        string dirVita = $"{device}:/{folder}";
        string dirHost = Vfs.Resolve(dirVita, forWrite: true) ?? throw new IOException($"{device}: is not mounted");
        Directory.CreateDirectory(dirHost);
        string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
        for (int i = 0; ; i++)
        {
            string name = i == 0 ? stem + ext : $"{stem}_{i}{ext}";
            string host = Path.Combine(dirHost, name);
            if (!File.Exists(host)) return ($"{dirVita}/{name}", host);
        }
    }

    static void WriteOutPath(uint outPath, uint outPathSize, string vitaPath)
    {
        if (outPath != 0 && outPathSize > 0) GuestMemory.WriteCString(outPath, vitaPath, (int)outPathSize);
    }

    /// <summary>Reports completion to the optional progress callback (void (*)(void *user, int percent)).</summary>
    static void Progress(uint progress, uint user)
    {
        if (progress != 0 && GuestThread.Current is { } t) t.CallGuest(progress, user, 100);
    }

    int CopyFile(string fn, string device, string source, uint outPath, uint outPathSize, out string? vita)
    {
        vita = null;
        var host = ResolveSource(source);
        if (host == null) { Log.Warn($"{fn}: '{source}' not found"); return ERR_NOENT; }
        try
        {
            var dst = Destination(device, Path.GetFileName(host));
            File.Copy(host, dst.Host);
            DeviceUsage.Changed(dst.Host);
            vita = dst.Vita;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"{fn}: copy of '{source}' failed: {e.Message}");
            return SceError.ERROR;
        }
        Log.Info($"{fn}: '{source}' -> {vita}");
        WriteOutPath(outPath, outPathSize, vita);
        return 0;
    }

    // ------------------------------------------------------------------ ScePhotoExport

    /// <summary>PhotoExportParam (0x30): version, photoTitle, gameTitle, gameComment (UTF-32), reserved[8].</summary>
    static void LogParam(string fn, uint param)
    {
        var title = ScreenShot.ReadUtf32(GuestMemory.R32(param + 4), 64);
        if (!string.IsNullOrEmpty(title)) Log.Debug($"{fn}: photo title '{title}'");
    }

    [Hle(Cost = HleCost.ServiceCall)]
    int scePhotoExportFromData(uint data, uint size, uint param, uint workingMemory, uint cancelCb, uint user, uint outPath, uint outPathSize)
    {
        if (data == 0 || size == 0 || param == 0) return ERR_INVALID;
        var bytes = GuestMemory.Span(data, (int)size);
        if (ImageExtension(bytes) is not { } ext) return ERR_INVALID;
        LogParam(nameof(scePhotoExportFromData), param);
        string vita;
        try
        {
            var dst = Destination("photo0", Now.ToString("yyyyMMdd_HHmmss") + ext);
            File.WriteAllBytes(dst.Host, bytes.ToArray());
            DeviceUsage.Changed(dst.Host);
            vita = dst.Vita;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"scePhotoExportFromData failed: {e.Message}");
            return SceError.ERROR;
        }
        Log.Info($"scePhotoExportFromData: {size} bytes -> {vita}");
        WriteOutPath(outPath, outPathSize, vita);
        return 0;
    }

    /// <summary>Format of a source file: 0 when it is a supported image, else the error.</summary>
    int CheckImageFile(string path, out string? host)
    {
        host = ResolveSource(path);
        if (host == null) return ERR_NOENT;
        Span<byte> head = stackalloc byte[8];
        int n;
        try { using var f = File.OpenRead(host); n = f.ReadAtLeast(head, head.Length, throwOnEndOfStream: false); }
        catch (IOException) { return ERR_NOENT; }
        return ImageExtension(head[..n]) != null ? 0 : ERR_INVALID;
    }

    [Hle(Cost = HleCost.ServiceCall)]
    int scePhotoExportFromFile(uint pathPtr, uint param, uint workingMemory, uint cancelCb, uint user, uint outPath, uint outPathSize)
    {
        if (pathPtr == 0 || param == 0) return ERR_INVALID;
        string path = GuestMemory.ReadCString(pathPtr, PathMax);
        int r = CheckImageFile(path, out _);
        if (r < 0) return r;
        LogParam(nameof(scePhotoExportFromFile), param);
        return CopyFile(nameof(scePhotoExportFromFile), "photo0", path, outPath, outPathSize, out _);
    }

    /// <summary>Inferred prototype: 0 when the data is a supported image (JPEG / PNG).</summary>
    [Hle]
    int scePhotoExportIsAvailableFromData(uint data, uint size)
    {
        if (data == 0 || size == 0) return ERR_INVALID;
        return ImageExtension(GuestMemory.Span(data, (int)Math.Min(size, 8u))) != null ? 0 : ERR_INVALID;
    }

    /// <summary>Inferred prototype: 0 when the file exists and is a supported image.</summary>
    [Hle]
    int scePhotoExportIsAvailableFromFile(uint pathPtr) =>
        pathPtr == 0 ? ERR_INVALID : CheckImageFile(GuestMemory.ReadCString(pathPtr, PathMax), out _);

    // ------------------------------------------------------------------ SceVideoExport / SceMusicExport

    [Hle]
    int sceVideoExportFromFile(uint inParam, int unk, uint workingMemory, uint cancelCb, uint progress, uint user, int unk2, uint outParam)
    {
        if (inParam == 0 || outParam == 0) return ERR_INVALID;
        string path = GuestMemory.ReadCString(inParam, PathMax);
        if (path.Length == 0) return ERR_INVALID;
        GuestMemory.Fill(outParam, 0, VideoOutSize);
        int r = CopyFile(nameof(sceVideoExportFromFile), "video0", path, outParam, PathMax, out _);
        if (r == 0) Progress(progress, user);
        return r;
    }

    /// <summary>
    /// libSceMusicExport 3.74 (0x81000718): the registry's restrictions first (0x154A2C = 1: 0x80105307, 0x7D12C4 = 1:
    /// 0x80105303, 0x9623D0 = 1: 0x8010530C); a NULL path or output path or a negative output size 0x80105301; a path
    /// of 0x400 bytes or more, or on music0:, vs0: or vd0: 0x8010530E; for titles built with SDK 2.00 or later a
    /// MusicExportParam (0x80) with a byte set 0x80105301; a missing file 0x80105302; 2 GiB or more, or not .mp3 .m4a
    /// .3gp .wav, 0x80105309. Then the file is copied into music0:.
    /// </summary>
    [Hle(Cost = HleCost.ServiceCall)]
    int sceMusicExportFromFile(uint pathPtr, uint param, uint workingMemory, uint cancelCb, uint progress, uint user, uint outPath, int outPathSize)
    {
        int r = CheckMusicSource(pathPtr, param, outPath, outPathSize, out string path);
        if (r != 0)
        {
            return r;
        }

        r = CopyFile(nameof(sceMusicExportFromFile), "music0", path, outPath, (uint)outPathSize, out _);
        if (r == 0) Progress(progress, user);
        return r;
    }

    /// <summary>libSceMusicExport 3.74's errors.</summary>
    internal const int MusicErrInvalid = unchecked((int)0x80105301), MusicErrNoFile = unchecked((int)0x80105302),
        MusicErrRestricted = unchecked((int)0x80105303), MusicErrRestrictedKey1 = unchecked((int)0x80105307),
        MusicErrUnsupported = unchecked((int)0x80105309), MusicErrRestrictedKey3 = unchecked((int)0x8010530C),
        MusicErrPath = unchecked((int)0x8010530E);

    int CheckMusicSource(uint pathPtr, uint param, uint outPath, int outPathSize, out string path)
    {
        path = "";
        if (RegistryFlag(0x00154A2C))
        {
            return MusicErrRestrictedKey1;
        }

        if (RegistryFlag(0x007D12C4))
        {
            return MusicErrRestricted;
        }

        if (RegistryFlag(0x009623D0))
        {
            return MusicErrRestrictedKey3;
        }

        if (pathPtr == 0 || outPathSize < 0 || outPath == 0)
        {
            return MusicErrInvalid;
        }

        path = GuestMemory.ReadCString(pathPtr, PathMax);
        if (path.Length >= PathMax - 1 || path.StartsWith("music0:", StringComparison.Ordinal) || path.StartsWith("vs0:", StringComparison.Ordinal)
            || path.StartsWith("vd0:", StringComparison.Ordinal))
        {
            return MusicErrPath;
        }

        if (MainModuleSdkVersion() > 0x01FFFFFF && param != 0 && GuestMemory.Span(param, 0x80).ContainsAnyExcept((byte)0))
        {
            return MusicErrInvalid;
        }

        int file = SourceFile(path, MusicErrNoFile, MusicErrUnsupported);
        if (file != 0)
        {
            return file;
        }

        return LastExtension(path) is ".mp3" or ".m4a" or ".3gp" or ".wav" ? 0 : MusicErrUnsupported;
    }

    /// <summary>A registry key of the system's restrictions set to 1 (none without the registry module).</summary>
    bool RegistryFlag(uint key)
    {
        return Emu?.Hle.Modules.OfType<RegMgr>().FirstOrDefault()?.Value(key, out _) is int flag && flag == 1;
    }

    /// <summary>SDK version the main module was built with (0 without one).</summary>
    uint MainModuleSdkVersion()
    {
        uint processParam = Emu?.Linker.ProcessParam ?? 0;
        if (processParam == 0 || GuestMemory.R32(processParam + 4) != 0x32505350 || GuestMemory.R32(processParam + 8) == 0)
        {
            return 0;
        }

        return GuestMemory.R32(processParam + 0xC);
    }

    /// <summary>Most files one batch export takes, and the sizes of its input (path[0x400] first) and result
    /// entries (path[0x400], then two words the module sets to -1 before the export).</summary>
    internal const int MusicBatchMax = 10, MusicBatchInSize = 0x444, MusicBatchOutSize = 0x408;

    /// <summary>
    /// NID_D1011570(entries, count, workingMemory, cancelCb, progressCb, user, mode, results): the system's batch
    /// export (the Music app). libSceMusicExport 3.74 checks entries != NULL, count 1..10 and mode 0..2 (0x80105301),
    /// clears each result (path zeroed, the two words -1), sends the count * 0x444-byte entries to the media server
    /// and polls it, then copies the results back. Here each entry's file is copied into music0: as
    /// sceMusicExportFromFile does, its result entry gets the new path and the first word the file's result.
    /// </summary>
    [Hle("NID_D1011570", Nid = 0xD1011570, Library = "SceMusicExport", Cost = HleCost.ServiceCall)]
    int MusicExportBatch(uint entries, uint count, uint workingMemory, uint cancelCb, uint progress, uint user, int mode, uint results)
    {
        if (entries == 0 || count == 0 || count > MusicBatchMax || mode is < 0 or > 2)
        {
            return MusicErrInvalid;
        }

        if (results != 0)
        {
            for (uint i = 0; i < count; i++)
            {
                uint result = results + i * MusicBatchOutSize;
                GuestMemory.Fill(result, 0, PathMax);
                GuestMemory.W32(result + PathMax, 0xFFFFFFFF);
                GuestMemory.W32(result + PathMax + 4, 0xFFFFFFFF);
            }
        }

        int first = 0;
        for (uint i = 0; i < count; i++)
        {
            string path = GuestMemory.ReadCString(entries + i * MusicBatchInSize, PathMax);
            uint result = results == 0 ? 0 : results + i * MusicBatchOutSize;
            int r = path.Length == 0 ? MusicErrInvalid : CopyFile(nameof(MusicExportBatch), "music0", path, result, result == 0 ? 0 : (uint)PathMax, out _);
            if (result != 0)
            {
                GuestMemory.W32(result + PathMax, unchecked((uint)r));
            }

            if (r != 0 && first == 0)
            {
                first = r;
            }
        }

        Progress(progress, user);
        return first;
    }
}
