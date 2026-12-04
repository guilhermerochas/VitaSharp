using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceNearUtil and SceNearDialogUtil: the "near" neighbour and gift service, with the results of a console whose Near
/// server is gone (Near.Client.cs has the contract): it initializes, nobody was met and no gift was found.
/// </summary>
public sealed partial class NearUtil : HleModule
{
    internal const int ERR_DIALOG_NOT_RUNNING = unchecked((int)0x80020404), ERR_DIALOG_IN_USE = unchecked((int)0x80107E06);

    // ---------------------------------------------------------------- SceNearUtil (sceNear*)
    // The NIDs without a name are the launch titles' entries of the same functions (wrappers in the 3.74 module).

    [Hle("sceNearInitialize")]
    [Hle("sceNearUtil_A412E9CA", Nid = 0xA412E9CA, Library = "SceNearUtil")]
    int sceNearInitialize(uint commId, uint memory, uint version) =>
        Initialize(_util, "sceNearInitialize", commId, memory, version);

    [Hle("sceNearFinalize")]
    [Hle("sceNearUtil_E608000B", Nid = 0xE608000B, Library = "SceNearUtil")]
    int sceNearFinalize(uint commId) =>
        Answer("sceNearFinalize", Finalize(_util, commId));

    [Hle("sceNearRefresh")]
    int sceNearRefresh(uint commId) =>
        Answer("sceNearRefresh", Refresh(_util, commId));

    [Hle("sceNearGetMyStatus")]
    [Hle("sceNearUtil_8E47CFDC", Nid = 0x8E47CFDC, Library = "SceNearUtil")]
    int sceNearGetMyStatus(uint status) =>
        Answer("sceNearGetMyStatus", MyStatus(_util, status));

    [Hle("sceNearGetNeighbors")]
    [Hle("sceNearUtil_9044B509", Nid = 0x9044B509, Library = "SceNearUtil")]
    int sceNearGetNeighbors(uint count, uint list) =>
        Answer("sceNearGetNeighbors", EmptyList(_util, count, list));

    [Hle("sceNearGetNewNeighbors")]
    int sceNearGetNewNeighbors(uint since, uint count, uint list) =>
        Answer("sceNearGetNewNeighbors", EmptyListSince(_util, since, count, list));

    [Hle("sceNearGetRecentNeighbors")]
    int sceNearGetRecentNeighbors(uint since, uint count, uint list) =>
        Answer("sceNearGetRecentNeighbors", EmptyListSince(_util, since, count, list));

    [Hle("sceNearGetLastNeighborFoundDateTime")]
    int sceNearGetLastNeighborFoundDateTime(uint tick) =>
        Answer("sceNearGetLastNeighborFoundDateTime", LastNeighborTime(_util, tick));

    [Hle("sceNearSetGift")]
    [Hle("sceNearUtil_88540CEC", Nid = 0x88540CEC, Library = "SceNearUtil")]
    int sceNearSetGift(uint id, uint text, uint imageSize, uint image, uint dataSize, uint data, uint duration, uint condition) =>
        Answer("sceNearSetGift", SetGift(_util, id, text, imageSize, image, dataSize, data, duration, condition));

    [Hle("sceNearSetGift2")]
    int sceNearSetGift2(uint id, uint count, uint texts, uint imageSize, uint image, uint dataSize, uint data, uint duration, uint condition) =>
        Answer("sceNearSetGift2", SetGift2(_util, id, count, texts, imageSize, image, dataSize, data, duration, condition));

    [Hle("sceNearGetGift")]
    [Hle("sceNearUtil_49A97D5F", Nid = 0x49A97D5F, Library = "SceNearUtil")]
    int sceNearGetGift(uint id, uint text, uint imageSize, uint image, uint dataSize, uint data, uint duration, uint condition) =>
        Answer("sceNearGetGift", GetGift(_util, id, text, imageSize, image, dataSize, data, duration, condition));

    [Hle("sceNearGetGiftStatus")]
    int sceNearGetGiftStatus(uint id, uint status) =>
        Answer("sceNearGetGiftStatus", GiftStatus(_util, id, status));

    [Hle("sceNearDeleteGift")]
    [Hle("sceNearUtil_D22CB2DE", Nid = 0xD22CB2DE, Library = "SceNearUtil")]
    int sceNearDeleteGift(uint id) =>
        Answer("sceNearDeleteGift", DeleteGift(_util, id));

    [Hle("sceNearGetDiscoveredGifts")]
    [Hle("sceNearUtil_69EE6FB3", Nid = 0x69EE6FB3, Library = "SceNearUtil")]
    int sceNearGetDiscoveredGifts(uint count, uint list) =>
        Answer("sceNearGetDiscoveredGifts", EmptyList(_util, count, list));

    [Hle("sceNearGetDiscoveredGiftInfo")]
    [Hle("sceNearUtil_76C4807C", Nid = 0x76C4807C, Library = "SceNearUtil")]
    int sceNearGetDiscoveredGiftInfo(uint id, uint info) =>
        Answer("sceNearGetDiscoveredGiftInfo", GetDiscovered(_util, id, info));

    [Hle("sceNearGetDiscoveredGiftSender")]
    [Hle("sceNearUtil_BF2BBE1F", Nid = 0xBF2BBE1F, Library = "SceNearUtil")]
    int sceNearGetDiscoveredGiftSender(uint id, uint sender) =>
        Answer("sceNearGetDiscoveredGiftSender", GetDiscovered(_util, id, sender));

    [Hle("sceNearGetDiscoveredGiftStatus")]
    [Hle("sceNearUtil_1AA394BA", Nid = 0x1AA394BA, Library = "SceNearUtil")]
    int sceNearGetDiscoveredGiftStatus(uint id, uint status) =>
        Answer("sceNearGetDiscoveredGiftStatus", GetDiscovered(_util, id, status));

    [Hle("sceNearConvertDiscoveredGiftParam")]
    [Hle("sceNearUtil_DDEB6C8C", Nid = 0xDDEB6C8C, Library = "SceNearUtil")]
    int sceNearConvertDiscoveredGiftParam(uint param, uint id) =>
        Answer("sceNearConvertDiscoveredGiftParam", ConvertParam(_util, param, id));

    [Hle("sceNearDeleteDiscoveredGift")]
    [Hle("sceNearUtil_CA742B97", Nid = 0xCA742B97, Library = "SceNearUtil")]
    int sceNearDeleteDiscoveredGift(uint id) =>
        Answer("sceNearDeleteDiscoveredGift", RemoveDiscovered(_util, id));

    [Hle("sceNearIgnoreDiscoveredGift")]
    int sceNearIgnoreDiscoveredGift(uint id) =>
        Answer("sceNearIgnoreDiscoveredGift", RemoveDiscovered(_util, id));

    [Hle("sceNearOpenDiscoveredGiftImage")]
    [Hle("sceNearUtil_CCC99AF1", Nid = 0xCCC99AF1, Library = "SceNearUtil")]
    int sceNearOpenDiscoveredGiftImage(uint id) =>
        Answer("sceNearOpenDiscoveredGiftImage", FindDiscovered(_util, id));

    [Hle("sceNearReadDiscoveredGiftImage")]
    [Hle("sceNearUtil_79A4283C", Nid = 0x79A4283C, Library = "SceNearUtil")]
    int sceNearReadDiscoveredGiftImage(uint file, uint buffer, uint size) =>
        Answer("sceNearReadDiscoveredGiftImage", ReadDiscovered(_util, buffer, size));

    [Hle("sceNearCloseDiscoveredGiftImage")]
    [Hle("sceNearUtil_46604AA3", Nid = 0x46604AA3, Library = "SceNearUtil")]
    int sceNearCloseDiscoveredGiftImage(uint file) =>
        Answer("sceNearCloseDiscoveredGiftImage", CloseDiscovered(_util));

    [Hle("sceNearOpenReceivedGiftData")]
    [Hle("sceNearUtil_1AE3EC1C", Nid = 0x1AE3EC1C, Library = "SceNearUtil")]
    int sceNearOpenReceivedGiftData(uint id) =>
        Answer("sceNearOpenReceivedGiftData", FindDiscovered(_util, id));

    [Hle("sceNearReadReceivedGiftData")]
    [Hle("sceNearUtil_8095FDEF", Nid = 0x8095FDEF, Library = "SceNearUtil")]
    int sceNearReadReceivedGiftData(uint file, uint buffer, uint size) =>
        Answer("sceNearReadReceivedGiftData", ReadDiscovered(_util, buffer, size));

    [Hle("sceNearCloseReceivedGiftData")]
    [Hle("sceNearUtil_9FB9277B", Nid = 0x9FB9277B, Library = "SceNearUtil")]
    int sceNearCloseReceivedGiftData(uint file) =>
        Answer("sceNearCloseReceivedGiftData", CloseDiscovered(_util));

    [Hle("sceNearLaunchNearAppForDownload")]
    int sceNearLaunchNearAppForDownload(uint id) =>
        Answer("sceNearLaunchNearAppForDownload", FindDiscovered(_util, id));

    [Hle("sceNearFinalizeAndLaunchNearApp")]
    [Hle("sceNearUtil_9B3F2DCE", Nid = 0x9B3F2DCE, Library = "SceNearUtil")]
    int sceNearFinalizeAndLaunchNearApp(int mode, int type, uint giftId) =>
        Answer("sceNearFinalizeAndLaunchNearApp", FinalizeAndLaunch(_util, "sceNearFinalizeAndLaunchNearApp", mode, type, giftId));

    /// <summary>Needs no initialization: asks the shell to open the Near application.</summary>
    [Hle]
    int sceNearLaunchNearAppForUpdate() =>
        Answer("sceNearLaunchNearAppForUpdate", LaunchNear("sceNearLaunchNearAppForUpdate"));

    // ---------------------------------------------------------------- SceNearDialogUtil (sceNearDialog*)

    internal const int DialogNone = 0, DialogFinished = 2; // SceCommonDialogStatus
    const int ResultAborted = 2;                             // SCE_COMMON_DIALOG_RESULT_ABORTED

    int _dialogStatus = DialogNone;
    internal int DialogStatus => _dialogStatus;

    /// <summary>The dialog "opens" and finishes at once as aborted.</summary>
    [Hle] int sceNearDialogInit(uint param) { _dialogStatus = DialogFinished; return 0; }
    [Hle] int sceNearDialogGetStatus() => _dialogStatus;

    /// <summary>The result struct size is unknown (0x2C is a guess): only its first word, the common result, is written.</summary>
    [Hle]
    int sceNearDialogGetResult(uint result)
    {
        if (_dialogStatus != DialogFinished) return ERR_DIALOG_NOT_RUNNING;
        if (result != 0) GuestMemory.W32(result, ResultAborted);
        return 0;
    }

    [Hle] int sceNearDialogAbort() => 0;
    [Hle] int sceNearDialogTerm() { _dialogStatus = DialogNone; return 0; }

    // ---------------------------------------------------------------- SceNearDialogUtil (sceNearUtility*)
    // The same functions on a client of their own, refused while the Near dialog is open.

    bool DialogInUse => _dialogStatus != DialogNone;

    [Hle]
    int sceNearUtilityInitialize(uint commId, uint memory, uint version) =>
        DialogInUse ? Answer("sceNearUtilityInitialize", ERR_DIALOG_IN_USE) : Initialize(_utility, "sceNearUtilityInitialize", commId, memory, version);

    [Hle]
    int sceNearUtilityFinalize(uint commId) =>
        Answer("sceNearUtilityFinalize", DialogInUse ? ERR_DIALOG_IN_USE : Finalize(_utility, commId));

    [Hle]
    int sceNearUtilityRefresh(uint commId) =>
        Answer("sceNearUtilityRefresh", DialogInUse ? ERR_DIALOG_IN_USE : Refresh(_utility, commId));

    [Hle]
    int sceNearUtilityGetMyStatus(uint status) =>
        Answer("sceNearUtilityGetMyStatus", DialogInUse ? ERR_DIALOG_IN_USE : MyStatus(_utility, status));

    [Hle]
    int sceNearUtilityGetNeighbors(uint count, uint list) =>
        Answer("sceNearUtilityGetNeighbors", DialogInUse ? ERR_DIALOG_IN_USE : EmptyList(_utility, count, list));

    [Hle]
    int sceNearUtilityGetNewNeighbors(uint since, uint count, uint list) =>
        Answer("sceNearUtilityGetNewNeighbors", DialogInUse ? ERR_DIALOG_IN_USE : EmptyListSince(_utility, since, count, list));

    [Hle]
    int sceNearUtilityGetRecentNeighbors(uint since, uint count, uint list) =>
        Answer("sceNearUtilityGetRecentNeighbors", DialogInUse ? ERR_DIALOG_IN_USE : EmptyListSince(_utility, since, count, list));

    [Hle]
    int sceNearUtilityGetLastNeighborFoundDateTime(uint tick) =>
        Answer("sceNearUtilityGetLastNeighborFoundDateTime", DialogInUse ? ERR_DIALOG_IN_USE : LastNeighborTime(_utility, tick));

    [Hle]
    int sceNearUtilitySetGift(uint id, uint text, uint imageSize, uint image, uint dataSize, uint data, uint duration, uint condition) =>
        Answer("sceNearUtilitySetGift", DialogInUse ? ERR_DIALOG_IN_USE : SetGift(_utility, id, text, imageSize, image, dataSize, data, duration, condition));

    [Hle]
    int sceNearUtilitySetGift2(uint id, uint count, uint texts, uint imageSize, uint image, uint dataSize, uint data, uint duration, uint condition) =>
        Answer("sceNearUtilitySetGift2", DialogInUse ? ERR_DIALOG_IN_USE : SetGift2(_utility, id, count, texts, imageSize, image, dataSize, data, duration, condition));

    [Hle]
    int sceNearUtilityGetGift(uint id, uint text, uint imageSize, uint image, uint dataSize, uint data, uint duration, uint condition) =>
        Answer("sceNearUtilityGetGift", DialogInUse ? ERR_DIALOG_IN_USE : GetGift(_utility, id, text, imageSize, image, dataSize, data, duration, condition));

    [Hle]
    int sceNearUtilityGetGiftStatus(uint id, uint status) =>
        Answer("sceNearUtilityGetGiftStatus", DialogInUse ? ERR_DIALOG_IN_USE : GiftStatus(_utility, id, status));

    [Hle]
    int sceNearUtilityDeleteGift(uint id) =>
        Answer("sceNearUtilityDeleteGift", DialogInUse ? ERR_DIALOG_IN_USE : DeleteGift(_utility, id));

    [Hle]
    int sceNearUtilityGetDiscoveredGifts(uint count, uint list) =>
        Answer("sceNearUtilityGetDiscoveredGifts", DialogInUse ? ERR_DIALOG_IN_USE : EmptyList(_utility, count, list));

    [Hle]
    int sceNearUtilityGetDiscoveredGiftInfo(uint id, uint info) =>
        Answer("sceNearUtilityGetDiscoveredGiftInfo", DialogInUse ? ERR_DIALOG_IN_USE : GetDiscovered(_utility, id, info));

    [Hle]
    int sceNearUtilityGetDiscoveredGiftSender(uint id, uint sender) =>
        Answer("sceNearUtilityGetDiscoveredGiftSender", DialogInUse ? ERR_DIALOG_IN_USE : GetDiscovered(_utility, id, sender));

    [Hle]
    int sceNearUtilityGetDiscoveredGiftStatus(uint id, uint status) =>
        Answer("sceNearUtilityGetDiscoveredGiftStatus", DialogInUse ? ERR_DIALOG_IN_USE : GetDiscovered(_utility, id, status));

    [Hle]
    int sceNearUtilityConvertDiscoveredGiftParam(uint param, uint id) =>
        Answer("sceNearUtilityConvertDiscoveredGiftParam", DialogInUse ? ERR_DIALOG_IN_USE : ConvertParam(_utility, param, id));

    [Hle]
    int sceNearUtilityDeleteDiscoveredGift(uint id) =>
        Answer("sceNearUtilityDeleteDiscoveredGift", DialogInUse ? ERR_DIALOG_IN_USE : RemoveDiscovered(_utility, id));

    [Hle]
    int sceNearUtilityIgnoreDiscoveredGift(uint id) =>
        Answer("sceNearUtilityIgnoreDiscoveredGift", DialogInUse ? ERR_DIALOG_IN_USE : RemoveDiscovered(_utility, id));

    [Hle]
    int sceNearUtilityOpenDiscoveredGiftImage(uint id) =>
        Answer("sceNearUtilityOpenDiscoveredGiftImage", DialogInUse ? ERR_DIALOG_IN_USE : FindDiscovered(_utility, id));

    [Hle]
    int sceNearUtilityReadDiscoveredGiftImage(uint file, uint buffer, uint size) =>
        Answer("sceNearUtilityReadDiscoveredGiftImage", DialogInUse ? ERR_DIALOG_IN_USE : ReadDiscovered(_utility, buffer, size));

    [Hle]
    int sceNearUtilityCloseDiscoveredGiftImage(uint file) =>
        Answer("sceNearUtilityCloseDiscoveredGiftImage", DialogInUse ? ERR_DIALOG_IN_USE : CloseDiscovered(_utility));

    [Hle]
    int sceNearUtilityOpenReceivedGiftData(uint id) =>
        Answer("sceNearUtilityOpenReceivedGiftData", DialogInUse ? ERR_DIALOG_IN_USE : FindDiscovered(_utility, id));

    [Hle]
    int sceNearUtilityReadReceivedGiftData(uint file, uint buffer, uint size) =>
        Answer("sceNearUtilityReadReceivedGiftData", DialogInUse ? ERR_DIALOG_IN_USE : ReadDiscovered(_utility, buffer, size));

    [Hle]
    int sceNearUtilityCloseReceivedGiftData(uint file) =>
        Answer("sceNearUtilityCloseReceivedGiftData", DialogInUse ? ERR_DIALOG_IN_USE : CloseDiscovered(_utility));

    [Hle]
    int sceNearUtilityLaunchNearAppForDownload(uint id) =>
        Answer("sceNearUtilityLaunchNearAppForDownload", DialogInUse ? ERR_DIALOG_IN_USE : FindDiscovered(_utility, id));

    [Hle]
    int sceNearUtilityLaunchNearAppForUpdate() =>
        Answer("sceNearUtilityLaunchNearAppForUpdate", LaunchNear("sceNearUtilityLaunchNearAppForUpdate"));
}
