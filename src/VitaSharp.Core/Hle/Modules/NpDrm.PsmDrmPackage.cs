using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

// The rest of SceNpDrm / ScePsmDrm / SceNpDrmPackage (bootimage SceNpDrm, FW 3.74). The license names are the
// module's AES names (SystemServicesVsh.NpDrmKernelRest); the activation data, the rif decryption keys and the
// package crypto live in the secure module, which the emulated unit does not run: those calls refuse (0x80020004)
// after their pointer checks, as defaults.
public sealed partial class SystemServicesVsh
{
    const int NPDRM_ERR_INVALID = unchecked((int)0x80870001);

    /// <summary>A user license name call as SceNpDrm 3.74's syscall makes it: a NULL name goes to the kernel export as
    /// NULL; otherwise the export writes into a zeroed 0x30-byte buffer that is copied out whatever it answers. The
    /// export is called through its entry (a kernel plugin that hooked it sees the call).</summary>
    int ThroughRifNameExport(uint name, uint nid, Func<int> direct, uint second, uint third, uint fourth)
    {
        if (name != 0)
        {
            GuestMemory.Fill(name, 0, 0x30);
        }

        int result = (int)Emu.FirmwareKernel.Call(NpDrmForDriverNid, nid, () => (uint)direct(), name, second, third, fourth);
        if (RifNameCallName(nid) is { } call)
        {
            // F8: the shell opens a theme's licence (and the others) by this name; the account only as a relation
            string given = name != 0 ? GuestMemory.ReadCString(name, 0x30) : "";
            string account = nid == 0x17573133 ? (third != 0 ? "the account's" : "by content") : ((ulong)fourth << 32 | third) == 0 ? "the current one" : "a given account";
            Log.Info($"[npdrm] {call} ({account}) -> 0x{result:X8}, name \"{given}\"");
        }

        return result;
    }

    /// <summary>The licence name call an export NID is, for the log.</summary>
    static string? RifNameCallName(uint nid) => nid switch
    {
        0xDF62F3B8 => "rif name of the account",
        0x5D73448C => "fixed rif name",
        0x17573133 => "rif name for install",
        _ => null,
    };

    /// <summary>(char name[0x30], SceUInt64 aid): the license file name of the account, by ksceNpDrmGetRifName (account
    /// 0: the current one, 0x8087000C without one).</summary>
    [Hle("_sceNpDrmGetRifName")]
    int NpDrmGetRifName(uint name, uint unused, uint accountLow, uint accountHigh) =>
        ThroughRifNameExport(name, 0xDF62F3B8, () => ksceNpDrmGetRifNameThroughEntry(name, unused, accountLow, accountHigh), unused,
            accountLow, accountHigh);

    /// <summary>(char name[0x30], SceUInt64 aid): the fixed license name (free and game card licenses) of the account,
    /// by ksceNpDrmGetFixedRifName.</summary>
    [Hle("_sceNpDrmGetFixedRifName")]
    int NpDrmGetFixedRifName(uint name, uint unused, uint accountLow, uint accountHigh) =>
        ThroughRifNameExport(name, 0x5D73448C, () => ksceNpDrmGetFixedRifNameThroughEntry(name, unused, accountLow, accountHigh),
            unused, accountLow, accountHigh);

    /// <summary>(char name[0x30], const SceNpDrmLicense *license, int useAccount): the name a license is installed
    /// under, by ksceNpDrmGetRifNameForInstall.</summary>
    [Hle("_sceNpDrmGetRifNameForInstall")]
    int NpDrmGetRifNameForInstall(uint name, uint license, uint useAccount) =>
        ThroughRifNameExport(name, 0x17573133, () => ksceNpDrmGetRifNameForInstallThroughEntry(name, license, useAccount), license,
            useAccount, 0);

    /// <summary>(char name[0x30], SceUInt64 aid): the PSM license file name of the account: the module's own name
    /// function (no export), the same AES name as the PS Vita ones with flag 0 and no current-account substitution;
    /// NULL 0x80870001.</summary>
    [Hle("scePsmDrmGetRifName")]
    int PsmDrmGetRifName(uint name, uint unused, uint accountLow, uint accountHigh)
    {
        if (name == 0)
        {
            return NPDRM_ERR_INVALID;
        }

        GuestMemory.Fill(name, 0, 0x30);
        ulong accountId = (ulong)accountHigh << 32 | accountLow;
        int result = WriteRifName(name, 0, accountId);
        string fileName = GuestMemory.ReadCString(name, 0x30);
        string state = PsmLicenseFileState(fileName, accountId, out bool missing);
        if (missing)
        {
            Emu.PsmLicenseProblem = state;
            Log.Warn($"scePsmDrmGetRifName from {PsmDrmCaller()}: 0x{result:X8}; account 0x{accountId:X16}, name \"{fileName}\"; {state}");
        }
        else
        {
            Emu.PsmLicenseProblem = null;
            Log.Info($"scePsmDrmGetRifName from {PsmDrmCaller()}: 0x{result:X8}; account 0x{accountId:X16}, name \"{fileName}\"; {state}");
        }

        return result;
    }

    /// <summary>For the PSM DRM log (and the F8 capture): which license file the runtime opens next (its title's
    /// RO/License/&lt;name&gt;; psmkdc then reads 0x400 bytes, and a missing file is its 0x808F040D, the
    /// settings_dlg:recover_psm_license prompt) and whether it is there, with the files that are and the account each
    /// one's name is for (<see cref="LicenseNameAccount"/>), against the console's (the registry's
    /// /CONFIG/NP/account_id).</summary>
    string PsmLicenseFileState(string fileName, ulong askedAccount, out bool missing)
    {
        missing = false;
        string? titleId = Emu.Hle.Modules.OfType<AppMgr>().FirstOrDefault()?.PsmTitleId ?? Emu.PsmLaunchTitleId;
        if (titleId == null)
        {
            return "no PSM title launched";
        }

        string guest = Io.FirmwareLayout.PsmTitles.Guest(titleId, Io.FirmwareLayout.PsmReadOnly, Io.FirmwareLayout.PsmLicense, fileName);
        string folder = Io.FirmwareLayout.PsmTitles.Host(Emu.Options.FsRoot, titleId, Io.FirmwareLayout.PsmReadOnly, Io.FirmwareLayout.PsmLicense);
        bool found = fileName.Length > 0 && File.Exists(Path.Combine(folder, fileName));
        if (found)
        {
            return $"the runtime opens {guest}: present";
        }

        missing = true;
        string[] present = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(Path.GetFileName).OfType<string>().ToArray() : [];
        return DescribeMissingLicense(titleId, guest, present, RifNameKey(), askedAccount, RegistryAccountId(Emu.Options.FsRoot));
    }

    /// <summary>The PSM license line of the log, the hang cause and F8 when the license the runtime opens is missing:
    /// the title, the file, every file of RO/License with the account its name is for, the console's account (as a
    /// relation, never its number: an account is personal data), and what the runtime does next.</summary>
    internal static string DescribeMissingLicense(string titleId, string guestPath, IReadOnlyList<string> present, byte[]? key,
                                                  ulong askedAccount, ulong consoleAccount)
    {
        var files = new List<string>(present.Count);
        foreach (string file in present)
        {
            files.Add($"{file} ({LicenseNameAccount(file, key, askedAccount, consoleAccount)})");
        }

        string listing = files.Count > 0 ? string.Join(", ", files) : "none";
        string console = consoleAccount == askedAccount
            ? "the console's account (registry /CONFIG/NP/account_id) is the one asked"
            : consoleAccount == 0
                ? "the console has no account (registry /CONFIG/NP/account_id is 0)"
                : "the console's account (registry /CONFIG/NP/account_id) is not the one asked (a license plugin can answer the activation with its own account)";
        return $"PSM license: title {titleId}: the runtime opens {guestPath}, named for account 0x{askedAccount:X16}: MISSING "
            + $"(license not accepted: 0x808F040D); RO/License has: {listing}; {console}; the runtime then asks the system for "
            + "settings_dlg:recover_psm_license (on a Vita the shell shows the license recovery screen in front of the title)";
    }

    /// <summary>F8's PSM license line for <paramref name="titleId"/> (null: no PSM title, no line): whether the unit has
    /// an account (registry /CONFIG/NP/account_id, never its number: an account is personal data), the license name the
    /// console looks for in the title's RO/License (libpsm opens RO/License/&lt;scePsmDrmGetRifName(that account)&gt;
    /// with flag 0, so a unit without an account looks for account 0's name), whether it is there, and whose account
    /// each file present is named for (<see cref="LicenseNameAccount"/>). Without the firmware's SceNpDrm the name is
    /// not known and the line says so.</summary>
    internal static string? PsmLicenseCaptureLine(string? titleId, string fsRoot, byte[]? key)
    {
        if (titleId == null)
        {
            return null;
        }

        ulong unitAccount = RegistryAccountId(fsRoot);
        string folder = Io.FirmwareLayout.PsmTitles.Host(fsRoot, titleId, Io.FirmwareLayout.PsmReadOnly, Io.FirmwareLayout.PsmLicense);
        string[] present = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray() : [];
        string named = unitAccount == 0 ? "account 0" : "the unit's account";
        string lookedFor;
        if (RifFileName(key, 0, unitAccount) is { } name)
        {
            string guest = Io.FirmwareLayout.PsmTitles.Guest(titleId, Io.FirmwareLayout.PsmReadOnly, Io.FirmwareLayout.PsmLicense, name);
            bool found = present.Contains(name, StringComparer.OrdinalIgnoreCase);
            lookedFor = $"the console opens {guest} (named for {named}): {(found ? "present" : "missing")}";
        }
        else
        {
            lookedFor = $"the console opens the name for {named} (name unknown: no firmware SceNpDrm)";
        }

        var files = new List<string>(present.Length);
        foreach (string file in present)
        {
            files.Add($"{file} ({LicenseNameAccount(file, key, unitAccount, unitAccount)})");
        }

        string listing = files.Count > 0 ? string.Join(", ", files) : "none";
        return $"psm license: unit account {(unitAccount == 0 ? "none" : "set")}; title {titleId}: {lookedFor}; RO/License has: {listing}";
    }

    /// <summary>Whose account a license file's name is: SceNpDrm's names are the AES of (flag, 0, account) with the
    /// module's key, so the name gives back its account. Says "for the account asked", "for the console's account",
    /// "for account 0", "for another account" (the number is not shown: it can be the user's), or that the name is no
    /// account license name (a plugin's own file, for example).</summary>
    internal static string LicenseNameAccount(string fileName, byte[]? key, ulong askedAccount, ulong consoleAccount)
    {
        const string Extension = ".rif";
        if (key == null)
        {
            return "account unknown: no firmware key";
        }

        if (fileName.Length != 32 + Extension.Length || !fileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            return "not an account license name";
        }

        Span<byte> name = stackalloc byte[0x10];
        if (Convert.FromHexString(fileName.AsSpan(0, 32), name, out _, out _) != System.Buffers.OperationStatus.Done)
        {
            return "not an account license name";
        }

        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = key;
        Span<byte> block = stackalloc byte[0x10];
        aes.DecryptEcb(name, block, System.Security.Cryptography.PaddingMode.None);
        uint flag = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(block);
        uint zero = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(block[4..]);
        ulong account = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(block[8..]);
        if (flag > 1 || zero != 0)
        {
            return "not an account license name";
        }

        string kind = flag == 1 ? "fixed name " : "";
        if (account == askedAccount)
        {
            return $"{kind}for the account asked";
        }

        if (account == consoleAccount)
        {
            return $"{kind}for the console's account";
        }

        return account == 0 ? $"{kind}for account 0" : $"{kind}for another account";
    }

    /// <summary>(char name[0x30], const ScePsmDrmLicense *license): the name a PSM license is installed under. The
    /// syscall copies the license (0x400 bytes) in and the zeroed name out; the module checks the license
    /// (<see cref="PsmLicenseInstallCheck"/>: signature, header, then the activation, whose secure part answers
    /// 0x80020004) and names it by its account with flag 0. NULL license 0x808F0101; a NULL name 0x80870001 once the
    /// license passes.</summary>
    [Hle("scePsmDrmGetRifNameForInstall")]
    int PsmDrmGetRifNameForInstall(uint name, uint license)
    {
        if (name != 0)
        {
            GuestMemory.Fill(name, 0, 0x30);
        }

        if (license == 0)
        {
            return PSMDRM_ERR_INVALID;
        }

        ReadOnlySpan<byte> rif = GuestMemory.ReadSpan(license, Package.PsmLicense.Size);
        int check = PsmLicenseInstallCheck(rif, PsmLicenseModulusFor(Emu.Options.FsRoot), PsmActivationExists(),
            out ulong accountId);
        if (check != 0)
        {
            return check;
        }

        return WriteRifName(name, 0, accountId);
    }

    /// <summary>The account's activation data (act.dat): none on the emulated unit; removing it succeeds.</summary>
    [Hle("_sceNpDrmRemoveActData", Default = true)]
    int NpDrmRemoveActData(uint a) => 0;

    /// <summary>(SceUInt64 *accountId): the PSM activation data's removal, through kscePsmDrmRemoveActData.</summary>
    [Hle("scePsmDrmRemoveActData")]
    int PsmDrmRemoveActData(uint accountId) =>
        ThroughPsmDrmExport(0x4CD5375C, () => kscePsmDrmRemoveActDataThroughEntry(accountId), accountId);

    /// <summary>
    /// (int *word0, int *word1, SceUInt64 *accountId, ScePsmDrmTimes *times): the PSM activation's fields, as SceNpDrm
    /// 3.74's syscall gets them. The fourth argument is a user pointer to the two time pointers
    /// (SceUInt64 *startTime, SceUInt64 *expirationTime; the library's five-argument call packs its last two there,
    /// as psmkdc 3.74 does): the syscall copies those 16 bytes in first (NULL or memory the caller cannot read: the
    /// copy's error, nothing else done). Every output may be NULL; each non-NULL one gets a zeroed kernel copy
    /// (4, 4, 8, 8, 8 bytes) that kscePsmDrmGetActInfo fills (its five arguments, the fifth on the stack) and that is
    /// copied out whatever it answers. The export is called through its entry, so a kernel plugin hook on it fills the
    /// outputs as on the console.
    /// </summary>
    [Hle("scePsmDrmGetActInfo", Default = true)]
    int PsmDrmGetActInfo(uint word0, uint word1, uint accountId, uint times)
    {
        if (!ReadPsmDrmTimes(times, out uint startTime, out uint expirationTime))
        {
            return KernelSpace.UserCopyFault;
        }

        bool copiesOut = UserOutput(ref word0, 4) & UserOutput(ref word1, 4) & UserOutput(ref accountId, 8)
            & UserOutput(ref startTime, 8) & UserOutput(ref expirationTime, 8);
        int result = ThroughPsmDrmExport(0xB09003A7,
            () => kscePsmDrmGetActInfoThroughEntry(word0, word1, accountId, startTime, expirationTime),
            word0, word1, accountId, startTime, expirationTime);
        Log.Info($"scePsmDrmGetActInfo from {PsmDrmCaller()}: 0x{result:X8}; account 0x{ReadOutput(accountId):X16}, "
            + $"start 0x{ReadOutput(startTime):X16}, expiration 0x{ReadOutput(expirationTime):X16} "
            + $"(secure clock now 0x{Rtc.NowTick:X16}: an expiration before it is the PSM runtime's 0x808F0405)");
        return copiesOut ? result : KernelSpace.UserCopyFault;
    }

    /// <summary>The size of the time pointers block of the PSM DRM syscalls (ScePsmDrmTimes: startTime,
    /// expirationTime and two unused words).</summary>
    const uint PsmDrmTimesSize = 0x10;

    /// <summary>The syscall's copy of the time pointers block: false when the caller cannot read it (NULL
    /// included).</summary>
    static bool ReadPsmDrmTimes(uint times, out uint startTime, out uint expirationTime)
    {
        startTime = 0;
        expirationTime = 0;
        if (times == 0 || !KernelSpace.IsUserRange(times, PsmDrmTimesSize))
        {
            return false;
        }

        startTime = GuestMemory.R32(times);
        expirationTime = GuestMemory.R32(times + 4);
        return true;
    }

    /// <summary>An output of a PSM DRM syscall: its kernel copy is zeroed; a non-NULL user pointer the caller cannot
    /// write fails the copy-out (false; the kernel function then gets no buffer for it).</summary>
    static bool UserOutput(ref uint output, uint size)
    {
        if (output == 0)
        {
            return true;
        }

        if (!KernelSpace.IsUserRange(output, size))
        {
            output = 0;
            return false;
        }

        GuestMemory.Fill(output, 0, size);
        return true;
    }

    static ulong ReadOutput(uint output) => output != 0 ? GuestMemory.Read<ulong>(output) : 0;

    /// <summary>The caller of a PSM DRM syscall, as module+offset of its return address (for the call's log line).</summary>
    string PsmDrmCaller() => CallerDescription();

    [Hle("_sceNpDrmCheckActData", Default = true)]
    [Hle("_sceNpDrmCheckDrmReset", Default = true)]
    [Hle("_sceNpDrmPresetRifProvisionalFlag", Default = true)]
    [Hle("_sceNpDrmPackageCheck", Default = true)]
    [Hle("_sceNpDrmPackageDecrypt", Default = true)]
    [Hle("_sceNpDrmPackageTransform", Default = true)]
    int NpDrmSecure(uint a) => a == 0 ? NPDRM_ERR_INVALID : KERNEL_ERR_UNSUP;

    /// <summary>
    /// (const ScePsmDrmLicense *license, ScePsmDrmKeySet *keydata, int *versionFlag, SceRtcTick *startTime,
    /// SceRtcTick *expirationTime): the key set of a PSM license (0x200 bytes: HMAC key, AES content key, signature),
    /// which the PSM runtime opens its PSSE files with (<see cref="Package.PsseFile"/>). The syscall (SceNpDrm 3.74)
    /// serves only the PSM runtime (ksceSblACMgrIsPSMRuntime of the caller, else 0x80010058) and passes its five
    /// arguments to kscePsmDrmGetRifKey as they are, through its export entry: a kernel plugin that hooks the export
    /// (a license plugin) answers instead, as on the console.
    /// </summary>
    [Hle("scePsmDrmGetRifKey")]
    int PsmDrmGetRifKey(uint license, uint keydata, uint versionFlag, uint startTime, uint expirationTime)
    {
        if (ksceSblACMgrIsPSMRuntimeThroughEntry(0) == 0)
        {
            return PSMDRM_ERR_NOT_PSM_RUNTIME;
        }

        return ThroughPsmDrmExport(0x8C8CFD01,
            () => kscePsmDrmGetRifKeyThroughEntry(license, keydata, versionFlag, startTime, expirationTime),
            license, keydata, versionFlag, startTime, expirationTime);
    }

    /// <summary>The content key (16 bytes) of <paramref name="license"/> as the PSM runtime gets it: the license and a
    /// key set buffer in the process's memory, given to scePsmDrmGetRifKey (<see cref="PsmDrmGetRifKey"/>: the PSM
    /// runtime check, the kernel export with its hooks, the activation); null unless it answers 0.</summary>
    internal byte[]? PsmContentKey(ReadOnlySpan<byte> license)
    {
        GuestMemory memory = Emu.Memory;
        uint buffer = memory.Alloc(Package.PsmLicense.Size + Package.PsmLicense.KeySetSize, "PSM license key query", MemoryRegion.User, 16);
        if (buffer == 0)
        {
            return null;
        }

        try
        {
            uint keys = buffer + Package.PsmLicense.Size;
            license[..Package.PsmLicense.Size].CopyTo(GuestMemory.Span(buffer, Package.PsmLicense.Size));
            GuestMemory.Fill(keys, 0, Package.PsmLicense.KeySetSize);
            if (PsmDrmGetRifKeyThroughEntry(buffer, keys, 0, 0, 0) != 0)
            {
                return null;
            }

            const uint ContentKeyInKeySet = Package.PsmLicense.ContentKeyOffset - Package.PsmLicense.KeySetOffset;
            return GuestMemory.ReadSpan(keys + ContentKeyInKeySet, 16).ToArray();
        }
        finally
        {
            memory.Free(buffer);
        }
    }

    /// <summary>
    /// (const ScePsmDrmLicense *license, char contentId[0x30], SceUInt64 *accountId, ScePsmDrmTimes *times), as SceNpDrm
    /// 3.74's syscall gets it: the fourth argument points to the two time pointers (SceRtcTick *startTime,
    /// SceRtcTick *expirationTime), copied in first (16 bytes; unreadable: the copy's error); a non-NULL license is
    /// copied in (0x400 bytes; unreadable: the copy's error). Every output gets a zeroed kernel copy that
    /// kscePsmDrmGetRifInfo fills (its five arguments, through its export entry) and that is copied out whatever it
    /// answers; the checks and the fields are the kernel function's.
    /// </summary>
    [Hle("scePsmDrmGetRifInfo")]
    int PsmDrmGetRifInfo(uint license, uint contentId, uint accountId, uint times)
    {
        if (!ReadPsmDrmTimes(times, out uint startTime, out uint expirationTime))
        {
            return KernelSpace.UserCopyFault;
        }

        if (license != 0 && !KernelSpace.IsUserRange(license, Package.PsmLicense.Size))
        {
            return KernelSpace.UserCopyFault;
        }

        bool copiesOut = UserOutput(ref contentId, 0x30) & UserOutput(ref accountId, 8) & UserOutput(ref startTime, 8)
            & UserOutput(ref expirationTime, 8);
        int result = ThroughPsmDrmExport(0x984F9017,
            () => kscePsmDrmGetRifInfoThroughEntry(license, contentId, accountId, startTime, expirationTime),
            license, contentId, accountId, startTime, expirationTime);
        Log.Info($"scePsmDrmGetRifInfo from {PsmDrmCaller()}: 0x{result:X8}; account 0x{ReadOutput(accountId):X16}, "
            + $"start 0x{ReadOutput(startTime):X16}, expiration 0x{ReadOutput(expirationTime):X16} "
            + $"(secure clock now 0x{Rtc.NowTick:X16})");
        return copiesOut ? result : KernelSpace.UserCopyFault;
    }

    /// <summary>
    /// (const void *rif, SceSize size, int checkSign, void *outs[10]): the fields of a license file. The library call has
    /// twelve arguments (rif, size, checkSign, char contentId[0x30], SceUInt64 *accountId, int *version,
    /// int *licenseFlags, int *flags, int *skuFlag, SceUInt64 *startTime, SceUInt64 *expirationTime, SceUInt64 *flags2);
    /// the syscall gets the first three and a pointer to the rest (the kernel copies 0x28 bytes from it). A rif is a PSP
    /// rif (0x98 bytes) or a PS Vita one (0x200), big-endian header: version, version flag, type, flags, account id,
    /// then the content id at 0x10. The shell asks it before it starts a PSP or PSone title
    /// (ux0:pspemu/PSP/LICENSE/&lt;content id&gt;.rif) and refuses the title unless it succeeds with account 0 (or the
    /// unit's) and a validity period that includes now. The signature is the secure module's (Sony's keys): the
    /// emulated unit does not check it, as it accepts the licenses of PS Vita titles; the emulated licenses
    /// carry no period: valid from 0, never expiring (0x7FFFFFFFFFFFFFFF, the firmware's "no expiration").
    /// </summary>
    [Hle("_sceNpDrmGetRifInfo")]
    int NpDrmGetRifInfo(uint rif, uint size, uint checkSign, uint outs)
    {
        if (rif == 0 || size < 0x40 || size > 0x400)
        {
            return NPDRM_ERR_INVALID;
        }

        if (outs == 0)
        {
            return KERNEL_ERR_ILLEGAL_ADDR;
        }

        var r = GuestMemory.ReadSpan(rif, 0x40);
        uint Out(int i) => GuestMemory.R32(outs + (uint)i * 4);
        if (Out(0) is var contentId and not 0)
        {
            GuestMemory.Fill(contentId, 0, 0x30);
            r.Slice(0x10, 0x30).CopyTo(GuestMemory.Span(contentId, 0x30));
        }
        if (Out(1) is var accountId and not 0)
        {
            GuestMemory.Write(accountId, System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(r[8..]));
        }

        if (Out(2) is var version and not 0)
        {
            GuestMemory.W32(version, System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(r));
        }

        if (Out(3) is var licenseFlags and not 0)
        {
            GuestMemory.W32(licenseFlags, System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(r[6..]));
        }

        if (Out(4) is var flags and not 0)
        {
            GuestMemory.W32(flags, System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(r[4..]));
        }

        if (Out(5) is var sku and not 0)
        {
            GuestMemory.W32(sku, 0);
        }

        if (Out(6) is var start and not 0)
        {
            GuestMemory.Write(start, 0UL);
        }

        if (Out(7) is var expiration and not 0)
        {
            GuestMemory.Write(expiration, 0x7FFFFFFFFFFFFFFFUL);
        }

        if (Out(8) is var flags2 and not 0)
        {
            GuestMemory.Write(flags2, 0UL);
        }

        return 0;
    }
}
