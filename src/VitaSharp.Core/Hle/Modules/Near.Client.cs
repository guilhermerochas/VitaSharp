using System.Text;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

// What libSceNearUtil and libSceNearDialogUtil share (FW 3.74, read in the modules): both carry the same client code.
// On the console the client asks the shell for "nearutil:", which starts a background application (NPXS10032), and
// talks to its "NearUtilService" over IPC. That service only reads and writes a database of the console (near.db); it
// needs neither an account nor a network. The Near server only ever fed that database through the Near application,
// so on a console without it the database stays empty: Initialize succeeds, nobody was met, no gift was found, and the
// gift the title leaves is kept. This is what the HLE answers.

public sealed partial class NearUtil
{
    internal const int ERR_INVALID_ARG = unchecked((int)0x80104901), ERR_INVALID_COMM_ID = unchecked((int)0x80104902),
        ERR_ALREADY_INITIALIZED = unchecked((int)0x80104903), ERR_NO_MEMORY = unchecked((int)0x80104904),
        ERR_NOT_INITIALIZED = unchecked((int)0x80104905), ERR_INVALID_TEXT = unchecked((int)0x80104906),
        ERR_IMAGE_TOO_LARGE = unchecked((int)0x80104907), ERR_DATA_TOO_LARGE = unchecked((int)0x80104908),
        ERR_INVALID_DURATION = unchecked((int)0x80104909), ERR_INVALID_CONDITION = unchecked((int)0x8010490A),
        ERR_GIFT_NOT_FOUND = unchecked((int)0x80104912), ERR_IMAGE_BUFFER_SMALL = unchecked((int)0x80104913),
        ERR_DATA_BUFFER_SMALL = unchecked((int)0x80104914), ERR_NO_SUCH_GIFT = unchecked((int)0x80104918),
        ERR_NOT_OPEN = unchecked((int)0x8010491B), ERR_NO_DISCOVERED_GIFT = unchecked((int)0x8010491E),
        ERR_NEWER_VERSION = unchecked((int)0x80104920), ERR_NO_NEIGHBOR = unchecked((int)0x80104924),
        ERR_RESERVED_GIFT_ID = unchecked((int)0x80104925), ERR_INVALID_LANGUAGE_TEXT = unchecked((int)0x80104926),
        ERR_STORAGE = unchecked((int)0x80104933);

    private const int CommIdSize = 12, CommIdTextSize = 9, CommIdNumber = 10, StatusSize = 0x20, GiftTextSize = 0x1A0, GiftConditionSize = 0x2C;
    private const int MinWorkSize = 0x40000, MaxImageSize = 0x2000, MaxDataSize = 0x19000;
    private const int MaxNameSize = 0x86, MaxDescriptionSize = 0x10D;

    /// <summary>The name's length word and text, up to the description's.</summary>
    private const int NameBlockSize = 0x8C;

    private const int LanguageCount = 20, LanguageTextSize = 0x1A4;
    private const uint ReservedGiftIdBits = 0x1F000000, SdkWithReservedGiftIds = 0x02100000;

    /// <summary>The stored gift: id, duration, version, image size and data size (words), then the text, the condition,
    /// the image and the data.</summary>
    private const int GiftHeaderSize = 20, GiftImageOffset = GiftHeaderSize + GiftTextSize + GiftConditionSize;

    /// <summary>One library's client state.</summary>
    [GenerateSnapshot]
    internal sealed partial class Client
    {
        public bool Initialized;
        public byte[] CommId = [];
        public uint Version;
        public byte[]? Gift;
    }

    [SnapshotMissing]
    private Client _util = new();
    [SnapshotMissing]
    private Client _utility = new();
    private readonly object _clientLock = new();

    private AppMgr AppMgr => Emu.Hle.Modules.OfType<AppMgr>().First();

    // ---------------------------------------------------------------- for the F8 capture

    [SnapshotIgnore]
    private string _initializeCall = "", _lastCall = "";
    [SnapshotIgnore]
    private int _initializeResult, _lastResult;
    [SnapshotIgnore]
    private long _calls;

    /// <summary>Keeps the call and its result for the capture (no text is built: the names are literals).</summary>
    private int Answer(string call, int result)
    {
        _lastCall = call;
        _lastResult = result;
        _calls++;
        return result;
    }

    /// <summary>The Near service in the F8 capture's context.txt: what the program asked, who answers and the code it got
    /// back. Null when the program never used it.</summary>
    internal string? CaptureLine()
    {
        if (FirmwareClientPath() is { } client)
        {
            return FirmwareCaptureLine(client);
        }

        if (_calls == 0)
        {
            return null;
        }

        string initialize = _initializeCall.Length == 0 ? "not initialized" : $"{_initializeCall} -> 0x{_initializeResult:X8}";
        string gift = _util.Gift != null || _utility.Gift != null ? "a gift left by the program" : "no gift left";
        return $"near: answered by the HLE (no Near server: 0 neighbours, 0 discovered gifts, {gift}); {initialize}; last call {_lastCall} -> 0x{_lastResult:X8}; {_calls} calls{ServiceRequestNote()}; route: {HleRoute()}";
    }

    /// <summary>Why the HLE answers: the route the sysmodule load took (<see cref="SystemMisc.ShellServiceClient(uint, out SystemMisc.ShellServiceRouteKind)"/>).</summary>
    private string HleRoute()
    {
        SystemMisc.ShellServiceRouteKind route = Emu.Hle.Modules.OfType<SystemMisc>().FirstOrDefault()?.ShellServiceRoute(NearUtilSysmodule)
                                                 ?? SystemMisc.ShellServiceRouteKind.NotLoaded;
        return route switch
        {
            SystemMisc.ShellServiceRouteKind.HleWithoutShell => "no shell, HLE",
            SystemMisc.ShellServiceRouteKind.HleServiceNotRunning => $"shell up but {ServicePipe} not running at the sysmodule load, HLE",
            SystemMisc.ShellServiceRouteKind.HleOlderState => "sysmodule 0x2B loaded in a save state of an older build (no route kept), HLE",
            _ => "sysmodule 0x2B not loaded, HLE",
        };
    }

    /// <summary>"; nearutil: asked the shell, ..." when the sysmodule load asked the shell for the service: whether it
    /// came up and after how long (host ms); empty when the load asked nothing (no shell, service already running).</summary>
    private string ServiceRequestNote()
    {
        SystemMisc.ShellServiceRequest? request = Emu.Hle.Modules.OfType<SystemMisc>().FirstOrDefault()?.ShellServiceRequestOf(NearUtilSysmodule);
        if (request is not { } asked)
        {
            return "";
        }

        string outcome = asked.ServiceCameUp ? $"up in {asked.Milliseconds} ms" : $"not up after {asked.Milliseconds} ms";
        return $"; {asked.Uri} asked the shell, {ServicePipe} {outcome}";
    }

    /// <summary>The libipmi server pipe of the firmware's Near service ("&lt;service&gt;ServerMP", libipmi 3.74).</summary>
    internal const string ServicePipe = "NearUtilServiceServerMP";

    /// <summary>SCE_SYSMODULE_NEAR_UTIL.</summary>
    private const uint NearUtilSysmodule = 0x2B;

    /// <summary>The firmware client module file name (the sysmodule loads it when the service runs).</summary>
    private const string FirmwareClientFile = "libSceNearUtil.suprx";

    /// <summary>Where this process loaded the firmware's libSceNearUtil from, or null when the HLE is its client.</summary>
    private string? FirmwareClientPath()
    {
        foreach (Loader.LoadedModule module in K.Modules.Values)
        {
            // a fixed file name of the firmware (the sysmodule's module), not a choice of behaviour by name
            if (module.Path.EndsWith(FirmwareClientFile, StringComparison.OrdinalIgnoreCase))
            {
                return module.Path;
            }
        }

        return null;
    }

    /// <summary>The capture line when the firmware's client talks to the shell's service: whether the service's server
    /// pipe is up and which process holds it (a client waits while the pipe's creator is the process it connected to).</summary>
    private string FirmwareCaptureLine(string client)
    {
        Kernel.MsgPipe? server = Emu.Vita.Objects.All<Kernel.MsgPipe>().FirstOrDefault(p => p.Name == ServicePipe && !p.IsDeleted);
        string service = server == null
            ? $"{ServicePipe} not up (the shell starts NPXS10032 on \"nearutil:\")"
            : $"{ServicePipe} up in process 0x{server.OwnerPid:X}";
        return $"near: answered by the firmware (client {client}, service {service}); the HLE is not called{ServiceRequestNote()}; route: shell and {ServicePipe} up at the sysmodule load, firmware";
    }

    // ---------------------------------------------------------------- the client

    /// <summary>
    /// The id as text ("NPWR12345_00"), as the module has SceNpCommon make it from the SceNpCommunicationId (nine
    /// characters, a terminator, the number), or null when it refuses it. The same text passed instead of the structure
    /// goes through too: its first digit is then read as the number.
    /// </summary>
    private static string? CommIdText(ReadOnlySpan<byte> id)
    {
        byte number = id[CommIdNumber];
        bool valid = number <= 99 && !id[..4].ContainsAnyExceptInRange((byte)'A', (byte)'Z')
            && !id[4..CommIdTextSize].ContainsAnyExceptInRange((byte)'0', (byte)'9');
        return valid ? $"{Encoding.ASCII.GetString(id[..CommIdTextSize])}_{number:D2}" : null;
    }

    private int Initialize(Client client, string call, uint commId, uint memory, uint version)
    {
        int result;
        lock (_clientLock)
        {
            result = InitializeLocked(client, commId, memory, version);
        }

        _initializeCall = call;
        _initializeResult = result;
        Log.Info($"{call}: 0x{result:X8} (no Near server: nobody met, no gift found)");
        return Answer(call, result);
    }

    private int InitializeLocked(Client client, uint commId, uint memory, uint version)
    {
        if (client.Initialized)
        {
            return ERR_ALREADY_INITIALIZED;
        }

        if (commId == 0 || memory == 0 || GuestMemory.R32(memory) == 0)
        {
            return ERR_INVALID_ARG;
        }

        if (GuestMemory.R32(memory + 4) < MinWorkSize)
        {
            return ERR_NO_MEMORY;
        }

        if (CommIdText(GuestMemory.Span(commId, CommIdSize)) == null)
        {
            Log.Warn($"near: communication id refused, its first 16 bytes: {Convert.ToHexString(GuestMemory.Span(commId, 16))}");
            return ERR_INVALID_COMM_ID;
        }

        client.CommId = GuestMemory.Span(commId, CommIdSize).ToArray();
        client.Version = version;
        client.Gift = LoadGift(client);
        client.Initialized = true;
        return 0;
    }

    /// <summary>What Finalize and Refresh start with: initialized, and the id Initialize was given.</summary>
    private static int CheckOwner(Client client, uint commId)
    {
        if (!client.Initialized)
        {
            return ERR_NOT_INITIALIZED;
        }

        if (commId == 0)
        {
            return ERR_INVALID_ARG;
        }

        return GuestMemory.Span(commId, CommIdSize).SequenceEqual(client.CommId) ? 0 : ERR_INVALID_COMM_ID;
    }

    private static void Close(Client client)
    {
        client.Initialized = false;
        client.CommId = [];
        client.Version = 0;
        client.Gift = null;
    }

    private int Finalize(Client client, uint commId)
    {
        lock (_clientLock)
        {
            int result = CheckOwner(client, commId);
            if (result == 0)
            {
                Close(client);
            }

            return result;
        }
    }

    /// <summary>Reads the service's lists again: still empty; the gift is the stored one.</summary>
    private int Refresh(Client client, uint commId)
    {
        lock (_clientLock)
        {
            int result = CheckOwner(client, commId);
            if (result == 0)
            {
                client.Gift = LoadGift(client);
            }

            return result;
        }
    }

    /// <summary>(SceUInt32 *count, T **list) of an empty list: with *count 0 the call asks how many there are and needs
    /// no list; else the list is required and *count becomes the number written.</summary>
    private static int EmptyList(Client client, uint count, uint list)
    {
        if (!client.Initialized)
        {
            return ERR_NOT_INITIALIZED;
        }

        if (count == 0)
        {
            return ERR_INVALID_ARG;
        }

        if (GuestMemory.R32(count) == 0)
        {
            return 0;
        }

        if (list == 0 || GuestMemory.R32(list) == 0)
        {
            return ERR_INVALID_ARG;
        }

        GuestMemory.W32(count, 0);
        return 0;
    }

    /// <summary>The neighbours met since a tick (New, Recent).</summary>
    private static int EmptyListSince(Client client, uint since, uint count, uint list)
    {
        if (client.Initialized && since == 0)
        {
            return ERR_INVALID_ARG;
        }

        return EmptyList(client, count, list);
    }

    /// <summary>(void *status): the numbers of items, titles and people met and the distance travelled.</summary>
    private static int MyStatus(Client client, uint status)
    {
        if (!client.Initialized)
        {
            return ERR_NOT_INITIALIZED;
        }

        if (status == 0)
        {
            return ERR_INVALID_ARG;
        }

        GuestMemory.Fill(status, 0, StatusSize);
        return 0;
    }

    private static int LastNeighborTime(Client client, uint tick)
    {
        if (!client.Initialized)
        {
            return ERR_NOT_INITIALIZED;
        }

        return tick == 0 ? ERR_INVALID_ARG : ERR_NO_NEIGHBOR;
    }

    /// <summary>A discovered gift by its id: there is none (id 0 is refused before the list is looked at).</summary>
    private static int FindDiscovered(Client client, uint id)
    {
        if (!client.Initialized)
        {
            return ERR_NOT_INITIALIZED;
        }

        return id == 0 ? ERR_GIFT_NOT_FOUND : ERR_NO_DISCOVERED_GIFT;
    }

    private static int GetDiscovered(Client client, uint id, uint output) =>
        client.Initialized && output == 0 ? ERR_INVALID_ARG : FindDiscovered(client, id);

    private static int RemoveDiscovered(Client client, uint id)
    {
        int result = FindDiscovered(client, id);
        return result == ERR_GIFT_NOT_FOUND ? ERR_NO_SUCH_GIFT : result;
    }

    /// <summary>A read of a discovered gift's image or data: none can be open.</summary>
    private static int ReadDiscovered(Client client, uint buffer, uint size)
    {
        if (!client.Initialized)
        {
            return ERR_NOT_INITIALIZED;
        }

        return size != 0 && buffer == 0 ? ERR_INVALID_ARG : ERR_NOT_OPEN;
    }

    private static int CloseDiscovered(Client client) => client.Initialized ? ERR_NOT_OPEN : ERR_NOT_INITIALIZED;

    /// <summary>The launch parameter the Near application gives a title (communication id, gift, sender, version at
    /// +0x34) to the gift's id.</summary>
    private static int ConvertParam(Client client, uint param, uint id)
    {
        if (!client.Initialized)
        {
            return ERR_NOT_INITIALIZED;
        }

        if (param == 0 || id == 0)
        {
            return ERR_INVALID_ARG;
        }

        if (!GuestMemory.Span(param, CommIdSize).SequenceEqual(client.CommId))
        {
            return ERR_GIFT_NOT_FOUND;
        }

        return GuestMemory.R32(param + 0x34) > client.Version ? ERR_NEWER_VERSION : ERR_NO_DISCOVERED_GIFT;
    }

    // ---------------------------------------------------------------- the gift the title leaves

    /// <summary>Where a title's gift is kept, one per communication id and title (the keys of the service's table).</summary>
    private string GiftPath(Client client) =>
        Path.Combine(Emu.Options.FsRoot, "ur0", "user", "00", "near", "gift", $"{CommIdText(client.CommId)}-{Emu.TitleId}.gift");

    private byte[]? LoadGift(Client client)
    {
        string path = GiftPath(client);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            byte[] gift = File.ReadAllBytes(path);
            bool whole = gift.Length >= GiftImageOffset
                && Word(gift, 12) <= MaxImageSize && Word(gift, 16) <= MaxDataSize
                && gift.Length == GiftImageOffset + Word(gift, 12) + Word(gift, 16);
            // a gift left by a newer version of the title is not shown to an older one
            return whole && Word(gift, 8) <= client.Version ? gift : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"near: the stored gift could not be read: {e.Message}");
            return null;
        }
    }

    private static uint Word(byte[] gift, int offset) => BitConverter.ToUInt32(gift, offset);

    /// <summary>The checks of the buffers, the duration and the condition (SetGift and SetGift2), in the module's order.</summary>
    private int CheckGift(uint id, uint image, uint imageSize, uint data, uint dataSize, uint duration, uint condition)
    {
        if (imageSize == 0 || image == 0)
        {
            return ERR_INVALID_ARG;
        }

        if (imageSize > MaxImageSize)
        {
            return ERR_IMAGE_TOO_LARGE;
        }

        if (dataSize == 0 || data == 0)
        {
            return ERR_INVALID_ARG;
        }

        if (dataSize > MaxDataSize)
        {
            return ERR_DATA_TOO_LARGE;
        }

        if ((int)duration < -1)
        {
            return ERR_INVALID_DURATION;
        }

        if (condition == 0)
        {
            return ERR_INVALID_ARG;
        }

        // a probability in percent, 16 reserved zero bytes, and an end time that is empty or a date
        bool endTimeSet = GuestMemory.Span(condition + 0x14, 0x10).ContainsAnyExcept((byte)0);
        if (GuestMemory.Read<byte>(condition + 0x28) > 100
            || GuestMemory.Span(condition + 4, 0x10).ContainsAnyExcept((byte)0)
            || (endTimeSet && Emu.Hle.Modules.OfType<Rtc>().First().sceRtcCheckValidThroughEntry(condition + 0x14) != 0))
        {
            return ERR_INVALID_CONDITION;
        }

        bool reservedId = (id & ReservedGiftIdBits) != 0
            && Emu.Hle.Modules.OfType<AppUtil>().First().MainModuleSdkVersion() >= SdkWithReservedGiftIds;
        return reservedId ? ERR_RESERVED_GIFT_ID : 0;
    }

    /// <summary>A name and a description: each a length with its text, none empty.</summary>
    private static bool ValidText(uint text)
    {
        uint nameSize = GuestMemory.R32(text), descriptionSize = GuestMemory.R32(text + NameBlockSize);
        return nameSize is > 0 and <= MaxNameSize && descriptionSize is > 0 and <= MaxDescriptionSize
            && GuestMemory.Read<byte>(text + 4) != 0 && GuestMemory.Read<byte>(text + NameBlockSize + 4) != 0;
    }

    private int StoreGift(Client client, uint id, uint text, uint image, uint imageSize, uint data, uint dataSize, uint duration, uint condition)
    {
        byte[] gift = new byte[GiftImageOffset + imageSize + dataSize];
        uint[] header = [id, duration, client.Version, imageSize, dataSize];
        Buffer.BlockCopy(header, 0, gift, 0, GiftHeaderSize);
        Span<byte> stored = gift.AsSpan(GiftHeaderSize, GiftTextSize);
        int nameSize = (int)GuestMemory.R32(text), descriptionSize = (int)GuestMemory.R32(text + NameBlockSize);
        GuestMemory.Span(text, 4 + nameSize).CopyTo(stored);
        GuestMemory.Span(text + NameBlockSize, 4 + descriptionSize).CopyTo(stored[NameBlockSize..]);
        GuestMemory.Span(condition, GiftConditionSize).CopyTo(gift.AsSpan(GiftHeaderSize + GiftTextSize));
        GuestMemory.Span(image, (int)imageSize).CopyTo(gift.AsSpan(GiftImageOffset));
        GuestMemory.Span(data, (int)dataSize).CopyTo(gift.AsSpan(GiftImageOffset + (int)imageSize));
        string path = GiftPath(client);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, gift);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"near: the gift could not be stored: {e.Message}");
            return ERR_STORAGE;
        }

        client.Gift = gift;
        return 0;
    }

    private int SetGift(Client client, uint id, uint text, uint imageSize, uint image, uint dataSize, uint data, uint duration, uint condition)
    {
        lock (_clientLock)
        {
            if (!client.Initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (text == 0)
            {
                return ERR_INVALID_ARG;
            }

            if (!ValidText(text))
            {
                return ERR_INVALID_TEXT;
            }

            int result = CheckGift(id, image, imageSize, data, dataSize, duration, condition);
            return result != 0 ? result : StoreGift(client, id, text, image, imageSize, data, dataSize, duration, condition);
        }
    }

    /// <summary>SetGift with the texts in up to 20 languages ({language, text} of 0x1A4 bytes each): the stored text is
    /// the one in the console's language, else the first.</summary>
    private int SetGift2(Client client, uint id, uint count, uint texts, uint imageSize, uint image, uint dataSize, uint data, uint duration, uint condition)
    {
        lock (_clientLock)
        {
            if (!client.Initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (count is 0 or > LanguageCount || texts == 0)
            {
                return ERR_INVALID_ARG;
            }

            int result = CheckGift(id, image, imageSize, data, dataSize, duration, condition);
            if (result != 0)
            {
                return result;
            }

            for (uint i = 0; i < count; i++)
            {
                uint entry = texts + i * LanguageTextSize;
                if (GuestMemory.R32(entry) >= LanguageCount || !ValidText(entry + 4))
                {
                    return ERR_INVALID_LANGUAGE_TEXT;
                }
            }

            int language = AppUtil.SystemParamInt(1, AppUtil.SystemRegistry(Emu));
            uint chosen = FindText((uint)language, texts, count);
            uint text = (chosen != 0 ? chosen : texts) + 4;
            return StoreGift(client, id, text, image, imageSize, data, dataSize, duration, condition);
        }
    }

    /// <summary>The entry in a language, or in its regional variant (English US 1 and GB 18, Portuguese PT 7 and BR 17).</summary>
    private static uint FindText(uint language, uint texts, uint count)
    {
        uint variant = language switch { 1 => 18, 18 => 1, 7 => 17, 17 => 7, _ => language };
        uint found = 0;
        for (uint i = 0; i < count; i++)
        {
            uint entry = texts + i * LanguageTextSize;
            uint entryLanguage = GuestMemory.R32(entry);
            if (entryLanguage == language)
            {
                return entry;
            }

            if (entryLanguage == variant && found == 0)
            {
                found = entry;
            }
        }

        return found;
    }

    /// <summary>1 with the gift's fields, 0 when the title left none. A buffer size of 0 asks for the size.</summary>
    private int GetGift(Client client, uint id, uint text, uint imageSize, uint image, uint dataSize, uint data, uint duration, uint condition)
    {
        lock (_clientLock)
        {
            if (!client.Initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (id == 0)
            {
                return ERR_INVALID_ARG;
            }

            if (client.Gift is not { } gift)
            {
                return 0;
            }

            GuestMemory.W32(id, Word(gift, 0));
            if (text != 0)
            {
                gift.AsSpan(GiftHeaderSize, GiftTextSize).CopyTo(GuestMemory.Span(text, GiftTextSize));
            }

            int storedImage = (int)Word(gift, 12);
            int result = CopyOut(gift.AsSpan(GiftImageOffset, storedImage), imageSize, image, ERR_IMAGE_BUFFER_SMALL);
            if (result == 0)
            {
                result = CopyOut(gift.AsSpan(GiftImageOffset + storedImage), dataSize, data, ERR_DATA_BUFFER_SMALL);
            }

            if (result != 0)
            {
                return result;
            }

            if (duration != 0)
            {
                GuestMemory.W32(duration, Word(gift, 4));
            }

            if (condition != 0)
            {
                gift.AsSpan(GiftHeaderSize + GiftTextSize, GiftConditionSize).CopyTo(GuestMemory.Span(condition, GiftConditionSize));
            }

            return 1;
        }
    }

    private static int CopyOut(ReadOnlySpan<byte> stored, uint size, uint buffer, int tooSmall)
    {
        if (size == 0)
        {
            return 0;
        }

        uint room = GuestMemory.R32(size);
        if (room != 0)
        {
            if (buffer == 0)
            {
                return ERR_INVALID_ARG;
            }

            if (room < stored.Length)
            {
                return tooSmall;
            }

            stored.CopyTo(GuestMemory.Span(buffer, stored.Length));
        }

        GuestMemory.W32(size, (uint)stored.Length);
        return 0;
    }

    private int GiftStatus(Client client, uint id, uint status)
    {
        lock (_clientLock)
        {
            if (!client.Initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (status == 0)
            {
                return ERR_INVALID_ARG;
            }

            GuestMemory.W32(status, client.Gift is { } gift && Word(gift, 0) == id ? 1u : 0u);
            return 0;
        }
    }

    private int DeleteGift(Client client, uint id)
    {
        lock (_clientLock)
        {
            if (!client.Initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (client.Gift is not { } gift || Word(gift, 0) != id)
            {
                return ERR_NO_SUCH_GIFT;
            }

            try
            {
                File.Delete(GiftPath(client));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"near: the gift could not be deleted: {e.Message}");
                return ERR_STORAGE;
            }

            client.Gift = null;
            return 0;
        }
    }

    // ---------------------------------------------------------------- opening the Near application

    private const string NearApplicationUri = "near:010";

    private int LaunchNear(string call) => AppMgr.LaunchUri(call, 0x20000, NearApplicationUri);

    /// <summary>(int mode, int type, uint *giftId): mode 1 (type 0) opens the Near application, mode 2 (type 4) its page
    /// of a discovered gift. The library is closed first.</summary>
    private int FinalizeAndLaunch(Client client, string call, int mode, int type, uint giftId)
    {
        lock (_clientLock)
        {
            if (!client.Initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            bool application = mode == 1 && type == 0;
            bool gift = mode == 2 && type == 4 && giftId != 0;
            if (!application && !gift)
            {
                return ERR_INVALID_ARG;
            }

            if (gift)
            {
                return FindDiscovered(client, GuestMemory.R32(giftId));
            }

            Close(client);
        }

        return LaunchNear(call);
    }
}
