using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Io;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Package;
using VitaSharp.Core.Util;

namespace VitaSharp.Core;

/// <summary>
/// The system's boot and an application's launch in the console's order (FW 3.74 SceAppMgr, read in the modules, study
/// only; docs/notes/plugins.md). The kernel comes up first, with the plugin loader's <c>*KERNEL</c> modules, before any
/// application and whatever it is. The application manager then launches a title: it finds the title's licence, reads
/// it (0x200 bytes) with the kernel's own I/O (ksceIoOpen, ksceIoRead, ksceIoClose of SceIofilemgrForDriver), has
/// SceNpDrm check it and give the title key (ksceNpDrmGetRifInfo, ksceNpDrmGetRifVitaKey, whose signature check and key
/// decryption are the secure processor's), and mounts app0 through ScePfsMgr with that key. A failure in any of those
/// steps fails the launch; the process is never made.
/// </summary>
public sealed partial class Emulator
{
    /// <summary>What a kernel plugin's load record says of when it loaded (the recordings' plugin lines).</summary>
    internal const string KernelPluginMoment = "system boot";

    /// <summary>SceIofilemgrForDriver's library NID and the kernel I/O functions appmgr reads a licence with (fixed by the
    /// firmware's export table).</summary>
    private const uint IofilemgrForDriverLibNid = 0x40FD29C7, KernelIoOpenNid = 0x75192972, KernelIoReadNid = 0xE17EFC03,
        KernelIoCloseNid = 0xF99DD8A3;

    /// <summary>The open flags of appmgr 3.74's licence read (SCE_O_RDONLY with 0x10000).</summary>
    private const int LicenceOpenFlags = 0x10001;

    /// <summary>appmgr's error for a licence it could not read (any error but a missing file, or a short read).</summary>
    private const int LicenceReadError = unchecked((int)0x80800010);

    /// <summary>The steps of app0's mount at a launch, as the log names them.</summary>
    private static readonly string[] s_app0MountSteps =
    [
        "licence (appmgr: the title's licence file)",
        "licence read (the kernel's ksceIoOpen/ksceIoRead/ksceIoClose)",
        "title key (SceNpDrm's checks and the secure processor)",
        "PFS mount (ScePfsMgr with the title key)",
    ];

    /// <summary>SceProcessmgrForKernel's library NID from FW 3.63 on and its ksceKernelCreateProcess (fixed by the
    /// firmware's export table; 3.60 had 0x7A69DE86 and 0x71CF71FD, which 3.74 does not export).</summary>
    private const uint ProcessmgrForKernelLibNid = 0xEB1F8EF7, KernelCreateProcessNid = 0x68068618;

    /// <summary>The process types appmgr 3.74 creates an application (0x1000000) and a system application
    /// (0x2000000) with.</summary>
    private const uint ApplicationProcessType = 0x1000000, SystemProcessType = 0x2000000;

    /// <summary>The size of ksceKernelCreateProcess's option block (its first word).</summary>
    private const uint CreateProcessOptionSize = 0x40;

    /// <summary>This process is the one the HLE's ksceKernelCreateProcess made: that call already went through the
    /// function's entry, so its launch does not make it again (<see cref="CreateProcessThroughProcessmgr"/>).</summary>
    private bool _createdByProcessmgr;

    /// <summary>
    /// The process's creation as appmgr 3.74 makes it at a launch (decompiled SceAppMgr, study only; also for a
    /// LoadExec, which replaces the process with a new one): ksceKernelCreateProcess(title ID, type, the executable's
    /// path, a 0x40-byte option) of SceProcessmgrForKernel, by the function's address, before app0 is mounted for the
    /// process. VitaSharp makes the process on the host, so the call is made through the entry only when kernel code
    /// hooked it (a kernel plugin loaded at the boot): the hook runs on a kernel thread with the launch's arguments, and
    /// the original it may continue to answers with this process (<see cref="ProcessmgrKernel.CreateLaunchedProcess"/>).
    /// An error the call returns fails the launch with it (<see cref="ProcessLoadException"/>), as appmgr's launch fails.
    /// Without a hook nothing runs.
    /// </summary>
    private void CreateProcessThroughProcessmgr(string self)
    {
        bool createdByProcessmgr = _createdByProcessmgr;
        _createdByProcessmgr = false;
        if (createdByProcessmgr || IsKernelProcess || Vita.KernelProcess is not { } kernel)
        {
            return;
        }

        FirmwareKernelModules firmware = kernel.FirmwareKernel;
        if (!firmware.IsPatched(ProcessmgrForKernelLibNid, KernelCreateProcessNid))
        {
            return;
        }

        ProcessmgrKernel processmgr = kernel.Hle.Modules.OfType<ProcessmgrKernel>().First();
        string executable = FirmwareLayout.HostToGuest(Options.FsRoot, Path.Combine(AppPath, self)) ?? "app0:" + self.Replace('\\', '/');
        string vs0 = Path.GetFullPath(Path.Combine(Options.FsRoot, "vs0")) + Path.DirectorySeparatorChar;
        uint type = AppPath.StartsWith(vs0, StringComparison.OrdinalIgnoreCase) ? SystemProcessType : ApplicationProcessType;
        const uint TitleIdSize = 0x20, PathSize = 0x400;
        uint block;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            block = Memory.Alloc(TitleIdSize + PathSize + CreateProcessOptionSize, "appmgr:create process", MemoryRegion.Kernel, 16);
        }

        uint titleId = block;
        uint path = block + TitleIdSize;
        uint option = path + PathSize;
        GuestMemory.Fill(block, 0, TitleIdSize + PathSize + CreateProcessOptionSize);
        // the title the launch names for the process (a PSM title for its runtime, a PSP bubble's for the PSP emulator)
        GuestMemory.WriteCString(titleId, LaunchedTitleId ?? _psmLaunchTitleId ?? TitleId, (int)TitleIdSize - 1);
        GuestMemory.WriteCString(path, executable, (int)PathSize - 1);
        GuestMemory.W32(option, CreateProcessOptionSize);
        int result = 0;
        RunOnKernelThread(kernel, "SceAppMgrLaunch", _ =>
        {
            result = processmgr.CreateLaunchedProcess(this, () => (int)firmware.Call(ProcessmgrForKernelLibNid, KernelCreateProcessNid,
                () => (uint)Pid, titleId, type, path, option));
        }, "the launch's ksceKernelCreateProcess");
        Memory.Free(block);
        if (result < 0)
        {
            Log.Error($"{TitleId}: the launch stopped at the process's creation: ksceKernelCreateProcess returned 0x{result:X8}");
            throw new ProcessLoadException(result, new InvalidOperationException($"ksceKernelCreateProcess returned 0x{result:X8}"));
        }
    }

    /// <summary>
    /// The system's boot with the emulator option "Enable Kernel Plugins" on: the plugin configuration's <c>*KERNEL</c>
    /// modules load into the kernel and start, once per system, before any application is launched, as the Vita's
    /// plugin loader starts them while the system boots; the launch of a title that then fails (its app0 does not
    /// mount, its runtime is not installed) finds them loaded. Off, the pure firmware: nothing. Returns what happened
    /// to each module (empty when they were already loaded).
    /// </summary>
    internal List<string> BootKernelPlugins()
    {
        if (!KernelPluginsEnabled || Vita.KernelPluginsLoaded)
        {
            return [];
        }

        MigratePluginConfiguration();
        List<string> results = LoadKernelPlugins();
        if (results.Count > 0)
        {
            int started = results.Count(r => r.Contains(": loaded and started", StringComparison.Ordinal));
            Log.Info($"kernel plugins: {started} of {results.Count} loaded and started at system boot, before any application is launched");
        }

        return results;
    }

    /// <summary>
    /// An application folder that is still a PFS image gets app0 as appmgr mounts it at the launch: the licence where the
    /// firmware keeps it, read through the kernel's I/O, its title key by SceNpDrm's checks and the secure processor
    /// (<see cref="LicenseTitleKey"/>), then the PFS layer opened with that key (<see cref="Package.Pfs.PfsApp0View"/>),
    /// the key the executable's SELF is decrypted with too. Without a licence the launch fails as appmgr's does
    /// (<see cref="TitleLicenseMissingException"/>); without a key, or with one that does not open the image, as
    /// <see cref="TitleKeyException"/>. The log names the step that failed. The decrypted view is kept with the
    /// emulator's caches, next to the file system.
    /// </summary>
    private void OpenApp0Image()
    {
        if (!Package.Pfs.PfsApp0View.IsImage(AppPath))
        {
            return;
        }

        if (TitleLicense.FindFile(Options.FsRoot, AppPath, TitleId, _appContentId) is not { } licenseFile)
        {
            LogApp0MountFailure(0, TitleLicense.NoLicenseError, $"{AppPath} is a PFS image and has no licence");
            throw new TitleLicenseMissingException(TitleId, new FileNotFoundException($"{AppPath} is a PFS image and has no licence"));
        }

        int read = ReadLicence(licenseFile, out byte[] license);
        if (read == SceError.IO_ENOENT)
        {
            LogApp0MountFailure(1, TitleLicense.NoLicenseError, $"the licence {LogPath(licenseFile)} could not be opened");
            throw new TitleLicenseMissingException(TitleId, new FileNotFoundException(licenseFile));
        }

        if (read < 0)
        {
            LogApp0MountFailure(1, LicenceReadError, $"the licence {LogPath(licenseFile)} could not be read (0x{read:X8})");
            throw new TitleKeyException(TitleId, LicenceReadError);
        }

        string? activationFile = Vfs.Resolve("tm0:npdrm/act.dat");
        byte[] activation = activationFile != null && File.Exists(activationFile) ? File.ReadAllBytes(activationFile) : [];
        int error = TitleKeyThroughNpDrm(license, activation, out byte[]? key);
        if (error != 0 || key == null)
        {
            LogApp0MountFailure(2, error, $"app0 is a PFS image; the title key of its licence {LogPath(licenseFile)} ({LicenceSummary(license)}) is not available; "
                + App0KeyRemedy(LogPath(AppPath), LogPath(licenseFile), FirmwareLayout.PsmTitleOfOwnRuntime(Options.FsRoot, AppPath)));
            throw new TitleKeyException(TitleId, error);
        }

        string view = PfsViewFolder(AppPath, TitleId);
        Package.Pfs.PfsKeyMismatchException? mismatch = null;
        int mounted = MountApp0ThroughPfsMgr(key, () =>
        {
            try
            {
                Vfs.AddApp0BaseLayer(Package.Pfs.PfsApp0View.Open(AppPath, key, view, Log.Info));
                return 0;
            }
            catch (Package.Pfs.PfsKeyMismatchException e)
            {
                mismatch = e;
                return LicenseTitleKey.BadLicense;
            }
        });
        if (mismatch != null)
        {
            LogApp0MountFailure(3, LicenseTitleKey.BadLicense, mismatch.Message);
            throw new TitleKeyException(TitleId, LicenseTitleKey.BadLicense, mismatch);
        }

        if (mounted < 0)
        {
            LogApp0MountFailure(3, mounted, $"kscePfsMount returned 0x{mounted:X8}");
            throw new ProcessLoadException(mounted, new InvalidOperationException($"kscePfsMount returned 0x{mounted:X8}"));
        }

        Klicensee = key;
    }

    /// <summary>Where the decrypted view of the PFS image in <paramref name="appPath"/> is kept: with the emulator's
    /// caches, next to the file system.</summary>
    private string PfsViewFolder(string appPath, string name)
    {
        string fsRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.FsRoot));
        string dataRoot = Path.GetDirectoryName(fsRoot) ?? fsRoot;
        byte[] folderHash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(appPath.ToUpperInvariant()));
        return Path.Combine(dataRoot, "cache", "pfs", $"{name}-{Convert.ToHexString(folderHash, 0, 8)}");
    }

    /// <summary>
    /// The decrypted view of another application's PFS image (sceAppMgrGameDataMount of <paramref name="guestPath"/>),
    /// opened with its licence as app0's is (<see cref="OpenApp0Image"/>): the same licence read, key query and checks.
    /// 0 and the view's folder, or the firmware's error; the log names the step that stopped the mount.
    /// </summary>
    internal int OpenGameDataImage(string guestPath, string appPath, string? licenseFile, out string? view)
    {
        view = null;
        if (licenseFile == null)
        {
            return GameDataMountFailure(0, TitleLicense.NoLicenseError, guestPath, "it has no licence");
        }

        int read = ReadLicence(licenseFile, out byte[] license);
        if (read < 0)
        {
            int readError = read == SceError.IO_ENOENT ? TitleLicense.NoLicenseError : LicenceReadError;
            return GameDataMountFailure(1, readError, guestPath, $"the licence {LogPath(licenseFile)} could not be read (0x{read:X8})");
        }

        string? activationFile = Vfs.Resolve("tm0:npdrm/act.dat");
        byte[] activation = activationFile != null && File.Exists(activationFile) ? File.ReadAllBytes(activationFile) : [];
        int error = TitleKeyThroughNpDrm(license, activation, out byte[]? key);
        if (error != 0 || key == null)
        {
            return GameDataMountFailure(2, error != 0 ? error : LicenseTitleKey.BadLicense, guestPath,
                $"the title key of its licence {LogPath(licenseFile)} ({LicenceSummary(license)}) is not available");
        }

        try
        {
            view = Package.Pfs.PfsApp0View.Open(appPath, key, PfsViewFolder(appPath, Path.GetFileName(appPath)), Log.Info);
            return 0;
        }
        catch (Package.Pfs.PfsKeyMismatchException e)
        {
            return GameDataMountFailure(3, LicenseTitleKey.BadLicense, guestPath, e.Message);
        }
    }

    /// <summary>Logs the step that stopped a game data mount and gives its error back.</summary>
    private int GameDataMountFailure(int step, int error, string guestPath, string detail)
    {
        Log.Warn($"[gamedata] {TitleId}: {guestPath} is a PFS image and was not mounted, step {step + 1} of {s_app0MountSteps.Length} ({s_app0MountSteps[step]}): {detail} (0x{error:X8})");
        return error;
    }

    /// <summary>ScePfsMgrForKernel's library NID and its kscePfsMount (fixed by the firmware's export table).</summary>
    private const uint PfsMgrForKernelLibNid = 0xA067B56F, PfsMountNid = 0xA772209C;

    /// <summary>The mode appmgr 3.74 mounts an application's image with when it has the title's key (its last
    /// argument; 4 and 6 are other kinds of content).</summary>
    private const uint PfsMountModeWithKey = 5;

    /// <summary>The sizes of appmgr's kscePfsMount arguments: the path buffer (0x124), the mount point (0x10) and the
    /// title key (0x10).</summary>
    private const uint PfsMountPathSize = 0x124, PfsMountPointSize = 0x10, PfsMountKeySize = 0x10;

    /// <summary>
    /// app0's PFS mount as appmgr 3.74 makes it at a launch (decompiled SceAppMgr, study only): kscePfsMount(the
    /// application's path, a mount point named "ts" and twelve hex digits of the secure processor's random number and
    /// "d", the process's program authority ID as two words, the 16-byte title key, mode 5) of ScePfsMgrForKernel, by
    /// the function's address, on appmgr's thread; a failure stops the launch. VitaSharp opens the image itself
    /// (<paramref name="mount"/>), so the call is made through the entry only when kernel code hooked it: the hook runs on
    /// a kernel thread with those arguments, and the original it continues to answers with <paramref name="mount"/>
    /// (<see cref="IoFileMgr.MountLaunchedApp0"/>). The title key is the one the launch already has; nothing of the
    /// licence's checks changes. The authority ID is what the process has then (<see cref="ExecutableAuthorityId"/>, read
    /// when the process is created). Without a hook the mount runs directly.
    /// Returns 0 or the error.
    /// </summary>
    private int MountApp0ThroughPfsMgr(byte[] key, Func<int> mount)
    {
        if (IsKernelProcess || Vita.KernelProcess is not { } kernel || !kernel.FirmwareKernel.IsPatched(PfsMgrForKernelLibNid, PfsMountNid))
        {
            return mount();
        }

        FirmwareKernelModules firmware = kernel.FirmwareKernel;
        IoFileMgr io = kernel.Hle.Modules.OfType<IoFileMgr>().First();
        string source = FirmwareLayout.HostToGuest(Options.FsRoot, AppPath) ?? AppPath;
        Span<byte> random = stackalloc byte[6];
        System.Security.Cryptography.RandomNumberGenerator.Fill(random);
        string mountPoint = "ts" + Convert.ToHexString(random).ToLowerInvariant() + "d";
        uint block;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            block = Memory.Alloc(PfsMountPathSize + PfsMountPointSize + PfsMountKeySize, "appmgr:pfs mount", MemoryRegion.Kernel, 16);
        }

        uint path = block;
        uint point = block + PfsMountPathSize;
        uint keyAddress = point + PfsMountPointSize;
        GuestMemory.Fill(block, 0, PfsMountPathSize + PfsMountPointSize + PfsMountKeySize);
        GuestMemory.WriteCString(path, source, (int)PfsMountPathSize - 1);
        GuestMemory.WriteCString(point, mountPoint, (int)PfsMountPointSize - 1);
        key.AsSpan(0, Math.Min(key.Length, (int)PfsMountKeySize)).CopyTo(GuestMemory.Span(keyAddress, (int)PfsMountKeySize));
        ulong authority = ProgramAuthorityId;
        int result = 0;
        RunOnKernelThread(kernel, "SceAppMgrLaunch", _ =>
        {
            result = io.MountLaunchedApp0(mount, () => (int)firmware.Call(PfsMgrForKernelLibNid, PfsMountNid, () => (uint)mount(),
                path, point, (uint)authority, (uint)(authority >> 32), keyAddress, PfsMountModeWithKey));
        }, "the launch's kscePfsMount");
        Memory.Free(block);
        return result;
    }

    /// <summary>SceNpDrmForDriver's ksceNpDrmGetRifInfo and ksceNpDrmGetRifVitaKey (fixed by the firmware's export table).</summary>
    private const uint NpDrmGetRifInfoNid = 0xDB406EAE, NpDrmGetRifVitaKeyNid = 0x723322B5;

    /// <summary>The licence information appmgr 3.74 fills at a launch: the content ID (+0, 0x30 bytes), the version
    /// (+0x30), the kind (+0x34), the flags (+0x38), the SKU flag (+0x3C), the account ID (+0x40), flags2 (+0x48), the
    /// start and expiration times (+0x50, +0x58) and the title key (+0x60, 0x10 bytes).</summary>
    private const uint LaunchRifInfoSize = 0x70;

    /// <summary>
    /// The launch's title key query as appmgr 3.74 makes it (decompiled SceAppMgr, study only): the licence read into
    /// kernel memory, ksceNpDrmGetRifInfo(licence, 0x200, check the signature, the information's outputs), then, when
    /// it passed, ksceNpDrmGetRifVitaKey(licence, the key, the flags, the SKU flag, the start and expiration times),
    /// both of SceNpDrmForDriver through their entries. When kernel code hooked either one (a kernel plugin loaded at
    /// the boot that works on licences), the two calls run on a kernel thread so the hooks see them as on the Vita and
    /// what they answer is the launch's answer; the functions not hooked are SceNpDrm's own (the HLE's GetRifInfo without
    /// the signature, which is the secure processor's, and for the key <see cref="LicenseTitleKey"/>, the same checks
    /// the console's module makes, so the answer without hooks does not change). Without a hook the key
    /// comes from <see cref="LicenseTitleKey"/> directly, with nothing run. Returns 0 and the key, or the error.
    /// </summary>
    private int TitleKeyThroughNpDrm(byte[] license, byte[] activation, out byte[]? key)
    {
        key = null;
        if (IsKernelProcess || Vita.KernelProcess is not { } kernel)
        {
            return LicenseTitleKey.Get(license, activation, SecureProcessorRifKey, Host.GameCardImage?.Card, out key);
        }

        FirmwareKernelModules firmware = kernel.FirmwareKernel;
        uint library = SystemServicesVsh.NpDrmForDriverNid;
        if (!firmware.IsPatched(library, NpDrmGetRifInfoNid) && !firmware.IsPatched(library, NpDrmGetRifVitaKeyNid))
        {
            return LicenseTitleKey.Get(license, activation, SecureProcessorRifKey, Host.GameCardImage?.Card, out key);
        }

        SystemServicesVsh npdrm = kernel.Hle.Modules.OfType<SystemServicesVsh>().First();
        uint block;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            block = Memory.Alloc((uint)LicenseTitleKey.LicenseSize + LaunchRifInfoSize, "appmgr:licence key", MemoryRegion.Kernel, 16);
        }

        uint licence = block;
        uint info = block + (uint)LicenseTitleKey.LicenseSize;
        uint keyAddress = info + 0x60;
        GuestMemory.Fill(block, 0, LicenseTitleKey.LicenseSize + (int)LaunchRifInfoSize);
        license.AsSpan(0, LicenseTitleKey.LicenseSize).CopyTo(GuestMemory.Span(licence, LicenseTitleKey.LicenseSize));
        int result = LicenseTitleKey.BadLicense;
        // VSHLE010: the lambda is the original behind the GetRifInfo entry, which firmware.Call already routes through
        // when a hook took it; it differs from the entry's arguments only in the signature check (see above)
#pragma warning disable VSHLE010
        RunOnKernelThread(kernel, "SceAppMgrLaunch", _ =>
        {
            int checkedInfo = (int)firmware.Call(library, NpDrmGetRifInfoNid,
                // not hooked: the licence's fields and checks; its signature, the secure processor's, is not checked
                // here, so a launch whose key is not hooked fails at the key, as without any hook
                () => (uint)npdrm.ksceNpDrmGetRifInfo(licence, (uint)LicenseTitleKey.LicenseSize, 0, info, info + 0x40, info + 0x30, info + 0x34,
                    info + 0x38, info + 0x3C, info + 0x50, info + 0x58, info + 0x48),
                licence, (uint)LicenseTitleKey.LicenseSize, 1, info, info + 0x40, info + 0x30, info + 0x34, info + 0x38, info + 0x3C,
                info + 0x50, info + 0x58, info + 0x48);
            if (checkedInfo < 0)
            {
                result = checkedInfo;
                return;
            }

            result = (int)firmware.Call(library, NpDrmGetRifVitaKeyNid, () => (uint)DirectRifVitaKey(license, activation, keyAddress),
                licence, keyAddress, info + 0x38, info + 0x3C, info + 0x50, info + 0x58);
        }, "the launch's licence key query");
#pragma warning restore VSHLE010
        if (result >= 0)
        {
            key = GuestMemory.ReadSpan(keyAddress, 0x10).ToArray();
        }

        Memory.Free(block);
        return result >= 0 ? 0 : result;
    }

    /// <summary>SceNpDrm's ksceNpDrmGetRifVitaKey for the launch when kernel code did not hook it: the key buffer
    /// zeroed, then <see cref="LicenseTitleKey"/>'s checks and key. Returns 0 or the error.</summary>
    private int DirectRifVitaKey(byte[] license, byte[] activation, uint keyAddress)
    {
        GuestMemory.Fill(keyAddress, 0, 0x10);
        int error = LicenseTitleKey.Get(license, activation, SecureProcessorRifKey, Host.GameCardImage?.Card, out byte[]? key);
        if (error == 0 && key != null)
        {
            key.AsSpan(0, 0x10).CopyTo(GuestMemory.Span(keyAddress, 0x10));
        }

        return error;
    }

    /// <summary>What the log says of a licence whose key is not available: its flags and kind (low byte of the flags at
    /// +6: 0 an account licence, 2 the activated account's, 0xD a free one) and whether it names an account (+8; the
    /// account ID itself is not logged).</summary>
    private static string LicenceSummary(byte[] license)
    {
        if (license.Length < LicenseTitleKey.LicenseSize)
        {
            return $"{license.Length} bytes, shorter than a licence";
        }

        ushort flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(license.AsSpan(6));
        bool hasAccount = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(license.AsSpan(8)) != 0;
        string kind = (byte)flags switch
        {
            0 => "account licence",
            2 => "activated account's licence",
            0xD => "free licence",
            _ => "unknown kind",
        };
        return $"flags 0x{flags:X4}, {kind}, {(hasAccount ? "with" : "without")} an account; its key is the secure processor's";
    }

    /// <summary>The log line of a launch whose app0 mount failed: which step of the launch, and its error.</summary>
    private void LogApp0MountFailure(int step, int error, string detail)
    {
        Log.Error($"{TitleId}: the launch stopped at app0's mount, step {step + 1} of {s_app0MountSteps.Length} ({s_app0MountSteps[step]}): {detail} (0x{error:X8})");
    }

    /// <summary>A licence's path for the log: its Vita path (no host path of the user's computer).</summary>
    /// <summary>
    /// What opens an application whose PFS image's key the emulated unit cannot get (no secure processor): the same
    /// folder with its files decrypted in place of the image (no sce_pfs folder; the eboot.bin and modules as plain
    /// SELFs), or a licence whose key a kernel plugin gives. For a PSM title's own runtime
    /// (<paramref name="ownRuntimeOf"/>: ux0:psm/&lt;id&gt;/runtime, a Unity PSM title's), the line also says that the
    /// Vita runs that runtime for the title and not the PSM Runtime Package (FW 3.74 shell: the title is category
    /// "mba" when &lt;title&gt;/runtime/sce_sys/param.sfo exists, and its bubble starts &lt;title&gt;/runtime/eboot.bin).
    /// </summary>
    internal static string App0KeyRemedy(string appGuestPath, string licenceGuestPath, string? ownRuntimeOf)
    {
        string runtime = ownRuntimeOf != null
            ? $"{appGuestPath} is the own runtime of the PSM title {ownRuntimeOf} (a Unity title: the Vita starts this runtime for it, "
              + "not the installed PSM Runtime Package); "
            : "";
        return runtime + $"to run it here, put the decrypted files of {appGuestPath} there (its eboot.bin, sce_module and sce_sys "
            + $"without sce_pfs, as a decrypting dump of the Vita gives them), or a licence at {licenceGuestPath} whose key a plugin "
            + "loaded in the kernel gives (listed in the plugin configuration and \"Enable Kernel Plugins\" on)";
    }

    private string LogPath(string hostFile) => FirmwareLayout.HostToGuest(Options.FsRoot, hostFile) ?? Path.GetFileName(hostFile);

    /// <summary>
    /// The licence read of the launch: 0x200 bytes of <paramref name="licenceFile"/>, as appmgr reads them with the
    /// kernel's ksceIoOpen, ksceIoRead and ksceIoClose. When kernel code hooked any of those functions (a kernel plugin
    /// loaded at the boot), the read is made through their entries on a kernel thread, so the hooks run for the launch
    /// as they do on the Vita; otherwise the file is read directly, with nothing run. Returns the bytes read, or the
    /// open's error (0x80010002 for a missing file) or <see cref="LicenceReadError"/>.
    /// </summary>
    private int ReadLicence(string licenceFile, out byte[] licence)
    {
        licence = [];
        if (IsKernelProcess || Vita.KernelProcess is not { } kernel || FirmwareLayout.HostToGuest(Options.FsRoot, licenceFile) is not { } guestPath)
        {
            return ReadLicenceDirectly(licenceFile, out licence);
        }

        FirmwareKernelModules firmware = kernel.FirmwareKernel;
        if (!firmware.IsPatched(IofilemgrForDriverLibNid, KernelIoOpenNid) && !firmware.IsPatched(IofilemgrForDriverLibNid, KernelIoReadNid)
            && !firmware.IsPatched(IofilemgrForDriverLibNid, KernelIoCloseNid))
        {
            return ReadLicenceDirectly(licenceFile, out licence);
        }

        IoFileMgr io = kernel.Hle.Modules.OfType<IoFileMgr>().First();
        const int PathSize = 0x400;
        uint block;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            block = Memory.Alloc(PathSize + LicenseTitleKey.LicenseSize, "appmgr:licence", MemoryRegion.Kernel, 16);
        }

        uint path = block;
        uint buffer = block + PathSize;
        GuestMemory.Fill(block, 0, PathSize + LicenseTitleKey.LicenseSize);
        GuestMemory.WriteCString(path, guestPath, PathSize);
        int result = LicenceReadError;
        // VSHLE010: the lambdas below are the originals behind the kernel entries ksceIoOpen/Read/Close, which
        // firmware.Call already routes through when a hook took them; the user exports sceIoRead/sceIoClose are other
        // functions on the Vita, so a hook on them must not see the kernel's licence read
#pragma warning disable VSHLE010
        RunOnKernelThread(kernel, "SceAppMgrLaunch", _ =>
        {
            int fd = (int)firmware.Call(IofilemgrForDriverLibNid, KernelIoOpenNid,
                () => (uint)io.sceIoOpen(guestPath, LicenceOpenFlags, 0), path, LicenceOpenFlags, 0);
            if (fd < 0)
            {
                result = fd;
                return;
            }

            int count = (int)firmware.Call(IofilemgrForDriverLibNid, KernelIoReadNid,
                () => (uint)io.sceIoRead(fd, buffer, LicenseTitleKey.LicenseSize), (uint)fd, buffer, LicenseTitleKey.LicenseSize);
            firmware.Call(IofilemgrForDriverLibNid, KernelIoCloseNid, () => (uint)io.sceIoClose(fd), (uint)fd);
            result = count == LicenseTitleKey.LicenseSize ? count : LicenceReadError;
        }, "the launch's licence read");
#pragma warning restore VSHLE010

        if (result == LicenseTitleKey.LicenseSize)
        {
            licence = GuestMemory.ReadSpan(buffer, LicenseTitleKey.LicenseSize).ToArray();
        }

        Memory.Free(block);
        return result;
    }

    private static int ReadLicenceDirectly(string licenceFile, out byte[] licence)
    {
        if (!File.Exists(licenceFile))
        {
            licence = [];
            return SceError.IO_ENOENT;
        }

        licence = File.ReadAllBytes(licenceFile);
        return licence.Length;
    }
}
