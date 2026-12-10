using System.Buffers.Binary;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle.Modules;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// F8's PSM license line (the Merum case, a store PSM title on a unit without an activated account): the capture says
/// whether the unit has an account (registry /CONFIG/NP/account_id), which license name the console looks for in the
/// title's RO/License (libpsm opens RO/License/&lt;scePsmDrmGetRifName(that account)&gt;, flag 0, so account 0 on a unit
/// without one), whether it is there, and whose account each file present is named for. Never the account number: it
/// is personal data.
/// </summary>
public sealed class PsmLicenseCaptureLineTests : IDisposable
{
    private const string TitleId = "NPPA00120";
    private const ulong UnitAccount = 0x21191D6D5DE7C6DBUL;

    private static readonly byte[] s_key = [0x10, 0x21, 0x32, 0x43, 0x54, 0x65, 0x76, 0x87, 0x98, 0xA9, 0xBA, 0xCB, 0xDC, 0xED, 0xFE, 0x0F];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-psmf8-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    private static string NameFor(ulong account) => SystemServicesVsh.RifFileName(s_key, 0, account)!;

    private string LicenseFolder()
    {
        string folder = Path.Combine(_root, "ux0", "psm", TitleId, "RO", "License");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private void SetAccount(ulong accountId)
    {
        var registry = Registry.For(_root);
        registry.Define("/CONFIG/NP/account_id", Registry.KeyType.Bin, 8);
        byte[] value = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(value, accountId);
        Assert.True(registry.Set("/CONFIG/NP", "account_id", value));
    }

    [Fact]
    public void WithoutAnAccountTheLineSaysNoneAndTheAccount0NameIsLookedFor()
    {
        string folder = LicenseFolder();
        File.WriteAllBytes(Path.Combine(folder, NameFor(0)), new byte[0x400]);
        File.WriteAllBytes(Path.Combine(folder, "FAKE.rif"), new byte[0x400]);

        string? line = SystemServicesVsh.PsmLicenseCaptureLine(TitleId, _root, s_key);

        Assert.NotNull(line);
        Assert.StartsWith("psm license: unit account none;", line);
        Assert.Contains($"the console opens ux0:psm/{TitleId}/RO/License/{NameFor(0)} (named for account 0): present", line);
        Assert.Contains($"{NameFor(0)} (for the account asked)", line);
        Assert.Contains("FAKE.rif (not an account license name)", line);
    }

    [Fact]
    public void WithAnActivatedAccountTheLineSaysSetAndTheLicenseFor0IsNotTheOneLookedFor()
    {
        SetAccount(UnitAccount);
        File.WriteAllBytes(Path.Combine(LicenseFolder(), NameFor(0)), new byte[0x400]);

        string? line = SystemServicesVsh.PsmLicenseCaptureLine(TitleId, _root, s_key);

        Assert.NotNull(line);
        Assert.StartsWith("psm license: unit account set;", line);
        Assert.Contains($"the console opens ux0:psm/{TitleId}/RO/License/{NameFor(UnitAccount)} (named for the unit's account): missing", line);
        Assert.Contains($"{NameFor(0)} (for account 0)", line);
        Assert.DoesNotContain(UnitAccount.ToString("X16"), line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WithoutTheFirmwareKeyTheNameIsUnknownAndAnEmptyFolderSaysNone()
    {
        SetAccount(UnitAccount);

        string? line = SystemServicesVsh.PsmLicenseCaptureLine(TitleId, _root, null);

        Assert.NotNull(line);
        Assert.StartsWith("psm license: unit account set;", line);
        Assert.Contains("name unknown: no firmware SceNpDrm", line);
        Assert.EndsWith("RO/License has: none", line);
    }

    [Fact]
    public void NoPsmTitleNoLine()
    {
        Assert.Null(SystemServicesVsh.PsmLicenseCaptureLine(null, _root, s_key));
    }
}
