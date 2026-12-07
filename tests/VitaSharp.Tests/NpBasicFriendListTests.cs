using System.Reflection;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// np_basic.suprx 3.74's friend and block lists (sceNpBasicGetFriendListEntryCount/Entries,
/// sceNpBasicGetBlockListEntryCount/Entries; read in its code, study only): one "initialised" byte that
/// sceNpBasicInit and the system's init (NID_999CC1E9) set and sceNpBasicTerm clears; without it every call is
/// 0x80551D04, a second init 0x80551D05; a NULL count, entries, retrieved, a zero num or a start past 99 is
/// 0x80551D02. With the library initialised the lists answer as before: empty. The functions are found by name in
/// whichever module exports them, so the proof without the change still builds.
/// </summary>
[Collection("guest")]
public sealed class NpBasicFriendListTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int InvalidArgument = unchecked((int)0x80551D02);
    private const int NotInitialized = unchecked((int)0x80551D04);
    private const int AlreadyInitialized = unchecked((int)0x80551D05);
    private const uint SceNpIdSize = 0x24;

    private readonly HleHarness _harness = new(fixture, "npbasic-friends");
    private readonly PsnAccount _savedAccount = PsnAccount.Current;

    public void Dispose()
    {
        PsnAccount.Current = _savedAccount;
        _harness.Dispose();
    }

    private HleModule ModuleWith(string function)
    {
        const BindingFlags All = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        return _harness.Emu.Hle.Modules.Single(module => module.GetType().GetMethod(function, All) != null);
    }

    private int Basic(string function, params object?[] args) => Call(ModuleWith(function), function, args);

    private int Count(string list, uint count) => Basic($"sceNpBasicGet{list}ListEntryCount", new Ptr<uint>(count));

    private int Entries(string list, uint start, uint entries, uint num, uint retrieved) =>
        Basic($"sceNpBasicGet{list}ListEntries", start, entries, num, new Ptr<uint>(retrieved));

    [Theory]
    [InlineData("Friend")]
    [InlineData("Block")]
    public void WithoutInitTheFriendListIsNotInitialized(string list)
    {
        uint count = _harness.Word(0xFFFFFFFF);
        uint entries = _harness.Alloc(SceNpIdSize * 4);
        uint retrieved = _harness.Word(0xFFFFFFFF);
        Assert.Equal(NotInitialized, Count(list, count));
        Assert.Equal(NotInitialized, Entries(list, 0, entries, 4, retrieved));
        // checked before the arguments, as the module does
        Assert.Equal(NotInitialized, Count(list, 0));
        Assert.Equal(NotInitialized, Entries(list, 100, 0, 0, 0));
        Assert.Equal(0xFFFFFFFFu, GuestMemory.R32(count));
        Assert.Equal(0xFFFFFFFFu, GuestMemory.R32(retrieved));
    }

    [Fact]
    public void ASecondInitIsAlreadyInitialized()
    {
        Assert.Equal(0, Basic("sceNpBasicInit", 0u));
        Assert.Equal(AlreadyInitialized, Basic("sceNpBasicInit", 0u));
    }

    [Fact]
    public void TermWithoutInitIsNotInitializedAndTermEndsTheLists()
    {
        uint count = _harness.Word(0);
        Assert.Equal(NotInitialized, Basic("sceNpBasicTerm"));
        Assert.Equal(0, Basic("sceNpBasicInit", 0u));
        Assert.Equal(0, Count("Friend", count));
        Assert.Equal(0, Basic("sceNpBasicTerm"));
        Assert.Equal(NotInitialized, Basic("sceNpBasicTerm"));
        Assert.Equal(NotInitialized, Count("Friend", count));
        Assert.Equal(0, Basic("sceNpBasicInit", 0u));
        Assert.Equal(0, Count("Friend", count));
    }

    [Theory]
    [InlineData("Friend")]
    [InlineData("Block")]
    public void NullOrEmptyArgumentsAreInvalid(string list)
    {
        uint entries = _harness.Alloc(SceNpIdSize * 4);
        uint retrieved = _harness.Word(0);
        Assert.Equal(0, Basic("sceNpBasicInit", 0u));
        Assert.Equal(InvalidArgument, Count(list, 0));
        Assert.Equal(InvalidArgument, Entries(list, 0, 0, 4, retrieved));
        Assert.Equal(InvalidArgument, Entries(list, 0, entries, 0, retrieved));
        Assert.Equal(InvalidArgument, Entries(list, 0, entries, 4, 0));
    }

    [Theory]
    [InlineData("Friend")]
    [InlineData("Block")]
    public void EntriesPastTheLastStartAreInvalid(string list)
    {
        uint entries = _harness.Alloc(SceNpIdSize * 4);
        uint retrieved = _harness.Word(0xFFFFFFFF);
        Assert.Equal(0, Basic("sceNpBasicInit", 0u));
        Assert.Equal(InvalidArgument, Entries(list, 100, entries, 4, retrieved));
        Assert.Equal(InvalidArgument, Entries(list, 0xFFFFFFFF, entries, 4, retrieved));
        Assert.Equal(0xFFFFFFFFu, GuestMemory.R32(retrieved));
        // 99 is the last start the module accepts
        Assert.Equal(0, Entries(list, 99, entries, 4, retrieved));
        Assert.Equal(0u, GuestMemory.R32(retrieved));
    }

    [Theory]
    [InlineData("Friend")]
    [InlineData("Block")]
    public void AfterInitTheListsAreEmptyAsBefore(string list)
    {
        uint count = _harness.Word(0xFFFFFFFF);
        uint entries = _harness.Alloc(SceNpIdSize * 4);
        uint retrieved = _harness.Word(0xFFFFFFFF);
        Assert.Equal(0, Basic("sceNpBasicInit", 0u));
        Assert.Equal(0, Count(list, count));
        Assert.Equal(0u, GuestMemory.R32(count));
        Assert.Equal(0, Entries(list, 0, entries, 4, retrieved));
        Assert.Equal(0u, GuestMemory.R32(retrieved));
    }

    [Fact]
    public void TheSystemInitAndTheGameInitAreTheSameState()
    {
        PsnAccount.Current = PsnAccount.Create(true, "Alice", localServices: false);
        uint count = _harness.Word(0);
        Assert.Equal(0, Basic("NpBasicSystemInit", 0u));
        Assert.Equal(AlreadyInitialized, Basic("sceNpBasicInit", 0u));
        Assert.Equal(0, Count("Friend", count));
        Assert.Equal(0, Basic("sceNpBasicTerm"));
        Assert.Equal(NotInitialized, Basic("NpBasicSystemRequest9002B"));
        Assert.Equal(0, Basic("sceNpBasicInit", 0u));
        Assert.Equal(PsnAccount.Current.ServerError, Basic("NpBasicSystemRequest9002B"));
    }

    [Fact]
    public void AStateSavedBeforeTheInitWasKeptStillAnswersTheLists()
    {
        // a save state of an older build has no "initialised" byte: the game may have called sceNpBasicInit before it
        HleModule social = ModuleWith("sceNpBasicGetFriendListEntryCount");
        FieldInfo? unknown = social.GetType().GetField("_basicInitUnknown", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(unknown);
        unknown.SetValue(social, true);
        uint count = _harness.Word(0xFFFFFFFF);
        Assert.Equal(0, Count("Friend", count));
        Assert.Equal(0u, GuestMemory.R32(count));
        Assert.Equal(0, Basic("sceNpBasicInit", 0u));
        Assert.Equal(AlreadyInitialized, Basic("sceNpBasicInit", 0u));
    }

    [Fact]
    public void TheCaptureSaysWhetherTheLibraryIsInitializedAndTheLastListError()
    {
        uint count = _harness.Word(0);
        Assert.Contains("np basic: not initialized, list requests 0", CaptureContext.Describe(_harness.Emu, "start"));
        Assert.Equal(NotInitialized, Count("Friend", count));
        Assert.Contains("np basic: not initialized, list requests 1, last list error 0x80551D04 (sceNpBasicGetFriendListEntryCount)", CaptureContext.Describe(_harness.Emu, "stop"));
        Assert.Equal(0, Basic("sceNpBasicInit", 0u));
        Assert.Equal(0, Count("Block", count));
        Assert.Contains("np basic: initialized, list requests 2, last list error 0x80551D04 (sceNpBasicGetFriendListEntryCount)", CaptureContext.Describe(_harness.Emu, "stop"));
    }
}
