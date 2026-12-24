using System.Collections.Concurrent;

namespace VitaSharp.Core.Io;

/// <summary>
/// Maps Vita device paths ("app0:eboot.bin", "ux0:/data/x", "savedata0:") to host paths.
/// Lookups are case-insensitive like the Vita's exFAT/PFS filesystems.
/// </summary>
public sealed class Vfs
{
    private readonly Dictionary<string, string> _mounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _app0Overlays = new();
    private readonly HashSet<string> _readOnlyMounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _pfsViews = new(StringComparer.OrdinalIgnoreCase);

    private readonly SaveDataFolders? _saveData;

    /// <summary>The console model's own system files, read over vs0 (<see cref="Firmware.ModelSystemFiles"/>); null for
    /// the handheld, whose files vs0 holds.</summary>
    private readonly string? _systemLayer;

    public string FsRoot { get; }

    /// <param name="fsRoot">The folder with the devices.</param>
    /// <param name="saveData">Where the titles' save data is, when not on the memory card's folder.</param>
    /// <param name="model">The console model, whose own system files vs0 shows.</param>
    public Vfs(string fsRoot, SaveDataFolders? saveData = null, Hle.ConsoleModel model = Hle.ConsoleModel.Handheld)
    {
        FsRoot = fsRoot;
        _saveData = saveData;
        _systemLayer = Firmware.ModelSystemFiles.LayerOf(fsRoot, model);
        // vd0 is the system data partition (FW 3.74: the registry, and vd0:network/ifstat.bin, the interface statistics
        // the shell's SceNetCtl keeps)
        foreach (string dev in (string[])[.. StorageDevices, "tm0", "vs0", "os0", "sa0", "vd0", "pd0", "ud0", "host0", "sd0"])
        {
            Mount(dev, Path.Combine(fsRoot, dev));
        }
        // the media devices are folders of the memory card, as on the Vita (and Vita3K): photo0 = ux0:picture,
        // music0 = ux0:music, video0 = ux0:video. The Camera saves in photo0: and the system's AvMediaService (another
        // process) opens the same path to register the picture, so every process must see the same folder.
        foreach ((string dev, FirmwareFolder folder) in MediaDevices)
        {
            string host = folder.Host(fsRoot);
            MigrateLegacyMediaFolder(Path.Combine(fsRoot, dev), host);
            Mount(dev, host);
        }
        // licences in the folder earlier versions used move to the firmware's (once; nothing to do after that)
        Package.LicenseMigration.Run(fsRoot);
        // a Unity PSM title's own runtime where earlier versions left it (RO/runtime) goes where the console keeps it
        Package.PsmLayoutMigration.Run(fsRoot, Util.Log.Info);
        // PSM licenses stored by earlier versions under the fixed name get the firmware's name (once)
        Package.PsmLicenseNameMigration.Run(fsRoot, Util.Log.Info);
        // the game card: gro0 (the card's read-only application) and grw0 (its writable area) exist only while a card
        // is in the slot. With them always mounted the shell's game card promoter saw a card (sceIoGetstat("gro0:")
        // succeeded), found no gro0:app and reported "Could not install. (C0-11274-5)" (0x80AF5022) at every boot.
        // A card dump placed in <fs>/gro0/app is a card in the slot.
        if (Directory.Exists(FirmwareLayout.GameCardApplications.Host(fsRoot)))
        {
            Mount("gro0", Path.Combine(fsRoot, "gro0"));
            Mount("grw0", Path.Combine(fsRoot, "grw0"));
        }

        foreach (string device in _mounts.Keys)
        {
            _systemDevices.Add(device);
        }
    }

    /// <summary>The devices every process of the unit sees (the memory card, the system partitions, the media
    /// folders, the game card): mounted when the file system is made. The others (app0, savedata0, addcont0, a PFS
    /// mount...) are the mounts of the process's own title.</summary>
    private readonly HashSet<string> _systemDevices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A device mounted for the process's title (app0, savedata0, addcont0, a PFS or game data mount), not one
    /// of the unit's own devices.</summary>
    public bool IsTitleDevice(string device)
    {
        string name = device.TrimEnd(':');
        return name.Length > 0 && !_systemDevices.Contains(name) && (_mounts.ContainsKey(name) || name.Equals("app0", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The devices mounted as save data (<see cref="MountSaveData"/>: savedata0 and the other save data
    /// mounts of the title).</summary>
    private readonly HashSet<string> _saveDataDevices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A device mounted as the title's save data (<see cref="MountSaveData"/>): the player's data, not the game's.</summary>
    public bool IsSaveDataDevice(string device) => _saveDataDevices.Contains(device.TrimEnd(':'));

    /// <summary>Re-run of a capture: for each device, a folder searched before the device's own (the files the
    /// recording read, <see cref="Capture.CapturedFiles"/>).</summary>
    private readonly Dictionary<string, string> _replayLayers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Puts <paramref name="hostPath"/> over <paramref name="device"/> for reads: a file there is the one the
    /// guest sees. A file of the layer the guest opens for writing is first copied to the device's own folder, and the
    /// device's copy is the one from then on.</summary>
    public void AddReplayLayer(string device, string hostPath) => _replayLayers[device.TrimEnd(':')] = hostPath;

    /// <summary>The storage devices the user's files go to, each a folder of the data folder mounted for every process:
    /// the memory card (ux0), the internal user storage (ur0), a USB drive or SD card (uma0) and the internal memory card
    /// of the models that have one (imc0). The system software counts what their files take
    /// (<see cref="Hle.DeviceUsage"/>).</summary>
    public static readonly string[] StorageDevices = ["ux0", "ur0", "uma0", "imc0"];

    /// <summary>The media devices and their ux0 folders.</summary>
    public static readonly (string Device, FirmwareFolder Folder)[] MediaDevices = [("photo0", FirmwareLayout.Picture), ("music0", FirmwareLayout.Music), ("video0", FirmwareLayout.Video)];

    private static readonly object s_migrateLock = new();

    /// <summary>
    /// Earlier versions kept the media devices in &lt;fs&gt;/photo0, music0 and video0: their contents move into the
    /// ux0 folder (entries already there are kept and the old ones stay where they were), and the old folder goes once
    /// it is empty.
    /// </summary>
    private static void MigrateLegacyMediaFolder(string legacy, string target)
    {
        lock (s_migrateLock)
        {
            try
            {
                if (!Directory.Exists(legacy) || new DirectoryInfo(legacy).LinkTarget != null)
                {
                    return;
                }

                Directory.CreateDirectory(target);
                foreach (string e in Directory.EnumerateFileSystemEntries(legacy))
                {
                    string dst = Path.Combine(target, Path.GetFileName(e));
                    if (Path.Exists(dst))
                    {
                        continue;
                    }

                    if (Directory.Exists(e))
                    {
                        Directory.Move(e, dst);
                    }
                    else
                    {
                        File.Move(e, dst);
                    }
                }
                if (!Directory.EnumerateFileSystemEntries(legacy).Any())
                {
                    Directory.Delete(legacy);
                }
            }
            catch (IOException) { } // in use or not movable: the old folder stays, the device uses the new one
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Mount(string device, string hostPath)
    {
        _mounts[device.TrimEnd(':')] = hostPath;
        lock (_readOnlyMounts)
        {
            _readOnlyMounts.Remove(device.TrimEnd(':'));
        }

        Directory.CreateDirectory(hostPath);
    }

    /// <summary>
    /// The device is a read-only mount, as the kernel mounts it (the read-only content of a PlayStation Mobile title,
    /// sceAppMgrAppDataMountById(106)): writes fail with EROFS and sceIoGetstat reports no write permission. Mounting
    /// the device again makes it writable.
    /// </summary>
    public void MarkReadOnly(string device)
    {
        lock (_readOnlyMounts)
        {
            _readOnlyMounts.Add(device.TrimEnd(':'));
        }
    }

    /// <summary>The device was marked read-only (<see cref="MarkReadOnly"/>).</summary>
    public bool IsReadOnlyMount(string device)
    {
        lock (_readOnlyMounts)
        {
            return _readOnlyMounts.Count != 0 && _readOnlyMounts.Contains(device.TrimEnd(':'));
        }
    }

    /// <summary>Mounts <paramref name="hostPath"/> as it is, without making the folder: app0 of a program booted from a
    /// save state on a computer that does not have it (its files are then not found, as a missing file is).</summary>
    public void MountAsIs(string device, string hostPath) => _mounts[device.TrimEnd(':')] = hostPath;

    /// <summary>
    /// Mounts a process's own save data (savedata0:). SceAppMgr creates a title's save data with its system folder
    /// sce_sys already in it (FW 3.74: "%s/sce_sys", then the keystone and sealedkey files of the PFS image, which have
    /// no counterpart on a host folder), and apputil keeps its own files there (safemem.dat, sdslot.dat).
    /// </summary>
    public void MountSaveData(string device, string hostPath)
    {
        Mount(device, hostPath);
        _saveDataDevices.Add(device.TrimEnd(':'));
        Directory.CreateDirectory(Path.Combine(hostPath, SaveDataSystemFolder));
    }

    /// <summary>Another title's save data that already exists (sceAppUtilSaveDataMount, _sceAppMgrSaveDataAddMount:
    /// savedata1), mounted as save data without making its folders.</summary>
    public void MountExistingSaveData(string device, string hostPath)
    {
        Mount(device, hostPath);
        _saveDataDevices.Add(device.TrimEnd(':'));
    }

    /// <summary>The host folder with the save data of <paramref name="titleId"/>, which may not exist.</summary>
    public string SaveDataFolder(string titleId) => _saveData?.Of(titleId) ?? FirmwareLayout.SaveData.Host(FsRoot, titleId);

    /// <summary>Mounts the save data of the process's title, <paramref name="titleId"/>, as savedata0.</summary>
    public void MountOwnSaveData(string titleId)
    {
        MountSaveData("savedata0", _saveData?.Open(titleId) ?? FirmwareLayout.SaveData.Host(FsRoot, titleId));
    }

    /// <summary>The system folder of every save data (a fixed name of the firmware's layout).</summary>
    public const string SaveDataSystemFolder = "sce_sys";

    /// <summary>Removes a device mapping (the host directory is kept). Returns false if it was not mounted.</summary>
    public bool Unmount(string device)
    {
        _pfsViews.TryRemove(device.TrimEnd(':'), out _);
        return _mounts.Remove(device.TrimEnd(':'));
    }

    public bool IsMounted(string device) => _mounts.ContainsKey(device.TrimEnd(':'));

    /// <summary>
    /// A game card in the slot (a card image, Host/GameCardSlot.cs): its gro0 (read-only, as on the card) and grw0 are
    /// the unit's devices from the given host folders, in place of a card dump in &lt;fs&gt;/gro0.
    /// </summary>
    public void InsertGameCard(string gro0Host, string grw0Host)
    {
        Mount("gro0", gro0Host);
        MarkReadOnly("gro0");
        Mount("grw0", grw0Host);
        _systemDevices.Add("gro0");
        _systemDevices.Add("grw0");
    }

    /// <summary>Additional read-only layers searched before app0 (e.g. installed patches).</summary>
    public void AddApp0Overlay(string hostPath) => _app0Overlays.Insert(0, hostPath);

    /// <summary>A read-only layer searched after every other overlay and before app0's own folder: the decrypted view
    /// of the application's PFS image (<see cref="Package.Pfs.PfsApp0View"/>), which an update still overrides.</summary>
    public void AddApp0BaseLayer(string hostPath) => _app0Overlays.Add(hostPath);

    /// <summary>The device's folder is a PFS image: its encrypted files are read from their decrypted view
    /// (<see cref="Package.Pfs.PfsApp0View"/>).</summary>
    public void AddPfsView(string device, string hostPath) => _pfsViews[device.TrimEnd(':')] = hostPath;

    public void ClearApp0Overlays() => _app0Overlays.Clear();

    /// <summary>
    /// Overlays app0 (the application in host folder <paramref name="appHostPath"/>) with its installed update, where
    /// appmgr takes it (<see cref="FirmwareLayout.PatchFolderOf"/>): every file of the update replaces the
    /// application's, its sce_sys/param.sfo too. Returns the update's param.sfo (what app0 now shows: its APP_VER,
    /// its title), or null when there is no update or it has no param.sfo.
    /// </summary>
    public Package.Sfo? OverlayApp0Patch(string appHostPath, string titleId)
    {
        string root = FirmwareLayout.CardRootOf(FsRoot, appHostPath);
        if (FirmwareLayout.HostToGuest(root, appHostPath) is not { } appGuest
            || FirmwareLayout.PatchFolderOf(appGuest, titleId) is not { } patchGuest)
        {
            return null;
        }

        string patch = FirmwareLayout.GuestToHost(root, patchGuest);
        if (!Directory.Exists(patch))
        {
            return null;
        }

        AddApp0Overlay(patch);
        string sfo = ResolveCaseInsensitive(patch, "sce_sys/param.sfo");
        return File.Exists(sfo) ? Package.Sfo.Load(sfo) : null;
    }

    /// <summary>
    /// Overlays app0, a program of the system partition in host folder <paramref name="appHostPath"/> (the shell, a
    /// system application), with the files the console model has of its own for it. Returns their param.sfo, or null when
    /// there is none.
    /// </summary>
    public Package.Sfo? OverlayApp0ModelFiles(string appHostPath)
    {
        if (_systemLayer == null || !Firmware.ModelSystemFiles.Holds(FsRoot, appHostPath)
            || FirmwareLayout.HostToGuest(FsRoot, appHostPath) is not { } guest)
        {
            return null;
        }

        string folder = ResolveCaseInsensitive(_systemLayer, Split(guest).rel);
        if (!Directory.Exists(folder))
        {
            return null;
        }

        AddApp0Overlay(folder);
        string sfo = ResolveCaseInsensitive(folder, "sce_sys/param.sfo");
        return File.Exists(sfo) ? Package.Sfo.Load(sfo) : null;
    }

    /// <summary>The path of <paramref name="rel"/> in the console model's own system files when it is to be read there: a
    /// file they have, or a folder only they have (a folder of vs0 stays vs0's, with their entries in its listing).</summary>
    private string? ResolveSystemLayer(string layer, string root, string rel)
    {
        string own = ResolveCaseInsensitive(layer, rel);
        if (File.Exists(own))
        {
            return own;
        }

        return Directory.Exists(own) && !Directory.Exists(ResolveCaseInsensitive(root, rel)) ? own : null;
    }

    private static bool IsSystemPartition(string device) => device.Equals(FirmwareLayout.SystemApplications.Device, StringComparison.OrdinalIgnoreCase);

    public static (string device, string rel) Split(string vitaPath)
    {
        int c = vitaPath.IndexOf(':');
        if (c < 0)
        {
            return ("", vitaPath.TrimStart('/'));
        }

        return (vitaPath[..c], vitaPath[(c + 1)..].Replace('\\', '/').TrimStart('/'));
    }

    /// <summary>Debug console character devices "tty0:".."tty3:" (no host directory behind them).</summary>
    public static bool IsTty(string vitaPath, out int index)
    {
        index = -1;
        (string? dev, string? rel) = Split(vitaPath);
        if (rel.Length != 0 || dev.Length != 4 || !dev.StartsWith("tty", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (dev[3] is < '0' or > '3')
        {
            return false;
        }

        index = dev[3] - '0';
        return true;
    }

    /// <summary>A path inside a device without "." and ".." segments or doubled slashes ("dir/file").</summary>
    public static string NormalizeRelative(string rel) => Normalize(rel.Replace('\\', '/'));

    /// <summary>Normalizes "." and ".." segments.</summary>
    private static string Normalize(string rel)
    {
        // almost every path is already normal: nothing to rebuild
        if (rel.Length == 0 || (rel[0] is not ('/' or '.') && rel[^1] != '/' && !rel.Contains("//", StringComparison.Ordinal)
            && !rel.Contains("/.", StringComparison.Ordinal)))
        {
            return rel;
        }

        var parts = new List<string>();
        foreach (string p in rel.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p == ".")
            {
                continue;
            }

            if (p == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }
            parts.Add(p);
        }
        return string.Join('/', parts);
    }

    /// <summary>The host path of a guest path, or null when no device serves it or it names nothing that can be inside
    /// the device's folder (<see cref="SafePath.IsInside"/>): no such file, for the guest.</summary>
    /// <remarks>A path resolved for writing (<paramref name="forWrite"/>: a write, a removal, a new folder, a rename)
    /// marks its device changed here, once for every caller: the system software's next question counts its files again
    /// (<see cref="Hle.DeviceUsage.Changed"/>, nothing to do while no device is counted).</remarks>
    public string? Resolve(string vitaPath, bool forWrite = false)
    {
        string? host = ResolvePath(vitaPath, forWrite);
        if (forWrite && host != null)
        {
            Hle.DeviceUsage.Changed(host);
        }

        return host;
    }

    private string? ResolvePath(string vitaPath, bool forWrite)
    {
        (string? dev, string? rel) = Split(vitaPath);
        rel = Normalize(rel);
        if (!SafePath.IsInside(rel))
        {
            return null;
        }

        if (_replayLayers.Count > 0 && _replayLayers.TryGetValue(dev, out string? layer) && ResolveReplayLayer(dev, layer, rel, forWrite) is { } replayed)
        {
            return replayed;
        }

        if (dev.Equals("app0", StringComparison.OrdinalIgnoreCase) && !forWrite)
        {
            foreach (string overlay in _app0Overlays)
            {
                string o = ResolveCaseInsensitive(overlay, rel);
                if (File.Exists(o) || Directory.Exists(o))
                {
                    return o;
                }
            }
        }
        if (!_mounts.TryGetValue(dev, out string? root))
        {
            return null;
        }

        if (!forWrite && _pfsViews.TryGetValue(dev, out string? view) && ResolveCaseInsensitive(view, rel) is { } decrypted && File.Exists(decrypted))
        {
            return decrypted;
        }

        if (_systemLayer != null && !forWrite && IsSystemPartition(dev) && ResolveSystemLayer(_systemLayer, root, rel) is { } modelFile)
        {
            return modelFile;
        }

        return _saveData?.Resolve(dev, rel) ?? ResolveCaseInsensitive(root, rel);
    }

    /// <summary>Whether a host path that came from a save state (maybe another person's) is in a folder the program's
    /// devices serve: the data folder, or the application's own folder when it was opened from elsewhere.</summary>
    public bool Serves(string hostPath)
    {
        if (hostPath.Length == 0 || hostPath.Contains('\0'))
        {
            return false;
        }

        string full = Path.GetFullPath(hostPath);
        return IsUnder(FsRoot, full) || _mounts.Values.Any(root => IsUnder(root, full)) || _app0Overlays.Exists(root => IsUnder(root, full))
            || _pfsViews.Values.Any(root => IsUnder(root, full)) || _replayLayers.Values.Any(root => IsUnder(root, full));
    }

    private static bool IsUnder(string root, string fullPath)
    {
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(folder, s_caseSensitiveHost ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The layer's entry for a read; for a write, the layer's file goes to the device's own folder first (copy
    /// on write) and null is returned so the device's path is used.</summary>
    private string? ResolveReplayLayer(string device, string layer, string rel, bool forWrite)
    {
        string inLayer = ResolveCaseInsensitive(layer, rel);
        bool file = File.Exists(inLayer);
        if (!forWrite)
        {
            return file || Directory.Exists(inLayer) ? inLayer : null;
        }

        if (file && _mounts.TryGetValue(device, out string? root))
        {
            string own = ResolveCaseInsensitive(root, rel);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(own)!);
                File.Copy(inLayer, own, overwrite: true);
                File.Delete(inLayer);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Util.Log.Warn($"re-run: {device}:{rel} not copied out of the capture's files: {e.Message}");
            }
        }

        return null;
    }

    /// <summary>
    /// The entries of the directory <paramref name="vitaPath"/> (host paths), or null when it is no directory. app0 is
    /// the application with its update over it (appmgr's mount of ux0:patch/&lt;id&gt; over ux0:app/&lt;id&gt;; Vita3K merges
    /// the update into the application the same way): an update carries only the files it changes, so a directory
    /// lists every layer's entries, each name once, the upper layer's file standing for it.
    /// </summary>
    public string[]? DirectoryEntries(string vitaPath)
    {
        (string? dev, string? rel) = Split(vitaPath);
        rel = Normalize(rel);
        if (!SafePath.IsInside(rel))
        {
            return null;
        }

        if (_saveData?.Entries(dev, rel) is { } saves)
        {
            return saves;
        }

        bool app0 = dev.Equals("app0", StringComparison.OrdinalIgnoreCase);
        List<string> overlays = app0 ? _app0Overlays : _pfsViews.TryGetValue(dev, out string? view) ? [view] : [];
        if (_systemLayer != null && IsSystemPartition(dev))
        {
            overlays = [_systemLayer, .. overlays];
        }

        if (overlays.Count == 0)
        {
            return Resolve(vitaPath) is { } host && Directory.Exists(host) ? Directory.GetFileSystemEntries(host) : null;
        }

        var entries = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool found = false;
        foreach (string overlay in overlays)
        {
            found |= AddDirectoryLayer(ResolveCaseInsensitive(overlay, rel), entries, names);
        }

        if (_mounts.TryGetValue(dev, out string? root))
        {
            found |= AddDirectoryLayer(ResolveCaseInsensitive(root, rel), entries, names);
        }

        return found ? entries.ToArray() : null;
    }

    /// <summary>Adds the entries of <paramref name="directory"/> whose names no upper layer had; false when it is no
    /// directory.</summary>
    private static bool AddDirectoryLayer(string directory, List<string> entries, HashSet<string> names)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        foreach (string entry in Directory.GetFileSystemEntries(directory))
        {
            if (names.Add(Path.GetFileName(entry)))
            {
                entries.Add(entry);
            }
        }

        return true;
    }

    /// <summary>The host path of <paramref name="rel"/>, text of the guest (a game's LiveArea, a theme), under
    /// <paramref name="root"/>; null when it would leave that folder.</summary>
    public static string? ResolveUnder(string root, string rel)
    {
        string normalized = NormalizeRelative(rel);
        return SafePath.IsInside(normalized) ? ResolveCaseInsensitive(root, normalized) : null;
    }

    /// <summary>
    /// Resolves <paramref name="rel"/> ("dir/sub/file", '/'-separated) under <paramref name="root"/> the way the
    /// Vita's case-insensitive file systems would: on case-sensitive hosts (Linux, Android, case-sensitive APFS) every
    /// existing path component is matched ignoring case, an exact-case entry winning over the others. Components that
    /// do not exist yet (files about to be created) keep the guest's spelling, appended to the matched prefix.
    /// On Windows the host file system already ignores case and the path is returned as is.
    /// </summary>
    public static string ResolveCaseInsensitive(string root, string rel)
    {
        rel = rel.Replace('\\', '/');
        // Join, not Combine: the name never replaces the root
        string direct = Path.Join(root, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!s_caseSensitiveHost || rel.Length == 0 || File.Exists(direct) || Directory.Exists(direct))
        {
            return direct;
        }

        string[] parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string cur = root;
        int i = 0;
        for (; i < parts.Length; i++)
        {
            string? match = FindEntry(cur, parts[i]);
            if (match == null)
            {
                break;
            }

            cur = match;
        }
        for (; i < parts.Length; i++)
        {
            cur = Path.Join(cur, parts[i]);
        }

        return cur;
    }

    private static readonly bool s_caseSensitiveHost = !OperatingSystem.IsWindows();

    /// <summary>Directory listings by folded name, keyed by directory path; revalidated against the directory's
    /// modification time so files created, renamed or deleted by the guest (or the user) are seen.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Stamp, Dictionary<string, string> Entries)> s_listings = new();

    private static string? FindEntry(string dir, string name)
    {
        string exact = Path.Join(dir, name);
        if (File.Exists(exact) || Directory.Exists(exact))
        {
            return exact;
        }

        DateTime stamp;
        try
        {
            if (!Directory.Exists(dir))
            {
                return null;
            }

            stamp = Directory.GetLastWriteTimeUtc(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (!s_listings.TryGetValue(dir, out (DateTime Stamp, Dictionary<string, string> Entries) listing) || listing.Stamp != stamp)
        {
            var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (string e in Directory.EnumerateFileSystemEntries(dir))
                {
                    entries.TryAdd(Path.GetFileName(e), e); // several spellings of one name: keep the first
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            listing = (stamp, entries);
            if (s_listings.Count > 4096)
            {
                s_listings.Clear();
            }

            s_listings[dir] = listing;
        }
        return listing.Entries.TryGetValue(name, out string? hit) ? hit : null;
    }
}
