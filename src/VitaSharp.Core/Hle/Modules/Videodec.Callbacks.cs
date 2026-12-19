using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The notification callbacks of the H.264 decoder (SceAvcodec 3.74 over SceCodecEngineWrapper 3.74, read in the modules,
// study only). A player that feeds units on one thread and takes pictures on another (the Videos application) registers a
// kernel callback of its picture thread, which sleeps in a CB wait until a picture is ready:
//  - sceAvcdecRegisterCallback*(ctrl, callback UID, events): one of six places of the process. Events outside 0x3B06 and a
//    UID of another kind of object are 0x80620002, all places taken 0x80620008, an unknown UID the kernel's own error.
//  - an event notifies the callback with the events that happened and were asked for: 2 = a picture is ready, 4 = the decoder
//    takes more input, 0x3B00 = errors. It runs on the thread that created it, in that thread's CB wait.
//  - sceAvcdecUnregisterCallback*(ctrl) removes all of them, the WithCbid form the callback named; none found is 0.
// Here the decode calls finish the work before they return, so the picture event is raised as they end. Not raised: the
// input event (no player seen asks for it) and the errors (the host decoder conceals them).
public sealed partial class Videodec
{
    const int ERR_CALLBACKS_FULL = unchecked((int)0x80620008);
    const uint CallbackEvents = 0x3B06, CallbackEventPicture = 2;
    const uint CallbackSlots = 6;
    const uint AnyCallback = 0;

    /// <summary>The registered callbacks. Key: the decoder's handle plus the place &lt;&lt; 16 (handles are small numbers;
    /// place 0 is the key older save states have). Value: the callback's UID and the events asked for.</summary>
    readonly Dictionary<uint, (uint Callback, uint Arg)> _callbacks = new();

    static uint DecoderOfCallback(uint key) => key & 0xFFFF;

    /// <summary>(SceAvcdecCtrl *ctrl, SceUID callback, uint32_t events).</summary>
    [Hle("sceAvcdecRegisterCallbackInternal")]
    [Hle("_sceAvcdecRegisterCallbackInternal")]
    [Hle("_sceAvcdecRegisterCallbackNongameapp")]
    int RegisterCallback(uint ctrl, uint callback, uint events)
    {
        var d = Find(ctrl, out int err);
        if (d == null)
        {
            return err;
        }

        if (d.Mpeg4 || (events & ~CallbackEvents) != 0)
        {
            return ERR_INVALID_PARAM;
        }

        int invalid = CheckCallback(callback);
        if (invalid != 0)
        {
            return invalid;
        }

        uint handle = GuestMemory.R32(ctrl);
        lock (_callbacks)
        {
            if (_callbacks.Count >= CallbackSlots)
            {
                return ERR_CALLBACKS_FULL;
            }

            uint slot = 0;
            while (!_callbacks.TryAdd(handle + (slot << 16), (callback, events)))
            {
                slot++;
            }
        }

        return 0;
    }

    /// <summary>0 for the UID of a callback; the kernel's error for an unknown UID.</summary>
    int CheckCallback(uint callback)
    {
        int uid = Emu.Hle.Modules.OfType<SysmemKernel>().First().kscePUIDtoGUIDThroughEntry(0, (int)callback);
        if (uid < 0)
        {
            return uid;
        }

        return Emu.Kernel.Objects.Get<Callback>(uid) == null ? ERR_INVALID_PARAM : 0;
    }

    /// <summary>(SceAvcdecCtrl *ctrl): every callback.</summary>
    [Hle("sceAvcdecUnregisterCallbackInternal")]
    [Hle("_sceAvcdecUnregisterCallbackInternal")]
    [Hle("_sceAvcdecUnregisterCallbackNongameapp")]
    int UnregisterCallback(uint ctrl) => Unregister(ctrl, AnyCallback);

    /// <summary>(SceAvcdecCtrl *ctrl, SceUID callback): the callback named (0: every one).</summary>
    [Hle("_sceAvcdecUnregisterCallbackWithCbidInternal")]
    [Hle("_sceAvcdecUnregisterCallbackWithCbidNongameapp")]
    int UnregisterCallbackWithCbid(uint ctrl, uint cbid) => Unregister(ctrl, cbid);

    int Unregister(uint ctrl, uint callback)
    {
        var d = Find(ctrl, out int err);
        if (d == null)
        {
            return err;
        }

        if (callback != AnyCallback)
        {
            int invalid = CheckCallback(callback);
            if (invalid != 0)
            {
                return invalid;
            }
        }

        RemoveCallbacks(GuestMemory.R32(ctrl), callback);
        return 0;
    }

    /// <summary>Takes a decoder's callback out, or all of them (<see cref="AnyCallback"/>).</summary>
    void RemoveCallbacks(uint handle, uint callback)
    {
        lock (_callbacks)
        {
            foreach ((uint key, (uint registered, _)) in _callbacks.ToArray())
            {
                if (DecoderOfCallback(key) == handle && (callback == AnyCallback || registered == callback))
                {
                    _callbacks.Remove(key);
                }
            }
        }
    }

    /// <summary>The decoder's callbacks that asked for the picture event, in the order of their places.</summary>
    uint[] PictureCallbacks(uint handle)
    {
        lock (_callbacks)
        {
            if (_callbacks.Count == 0)
            {
                return [];
            }

            return _callbacks.Where(entry => DecoderOfCallback(entry.Key) == handle && (entry.Value.Arg & CallbackEventPicture) != 0)
                .OrderBy(static entry => entry.Key).Select(static entry => entry.Value.Callback).ToArray();
        }
    }

    /// <summary>Moves the pictures the codec has finished to the decoder's queue, for the next
    /// sceAvcdecDecodeGetPicture, and returns how many there were. Without a callback waiting for them nothing is moved
    /// (0). Called with the decoder's lock held.</summary>
    int QueuePictures(Decoder d, uint handle)
    {
        if (PictureCallbacks(handle).Length == 0)
        {
            return 0;
        }

        int pictures = 0;
        while (d.Take() is { } picture)
        {
            d.Ready.Add(picture);
            pictures++;
        }

        return pictures;
    }

    /// <summary>Notifies the decoder's callbacks once for each picture. Called without the decoder's lock: the thread it
    /// wakes takes the picture at once.</summary>
    void NotifyPictures(uint handle, int pictures)
    {
        if (pictures == 0)
        {
            return;
        }

        foreach (uint uid in PictureCallbacks(handle))
        {
            Callback? callback = Emu.Kernel.Objects.Get<Callback>((int)uid);
            for (int picture = 0; picture < pictures; picture++)
            {
                callback?.Notify((int)CallbackEventPicture);
            }
        }
    }

    /// <summary>What the F8 capture says about a decoder's callbacks.</summary>
    string CallbackText(uint handle)
    {
        lock (_callbacks)
        {
            string[] events = _callbacks.Where(entry => DecoderOfCallback(entry.Key) == handle)
                .Select(static entry => $"0x{entry.Value.Arg:X}").ToArray();
            return events.Length == 0 ? "no callback registered" : $"callback registered (events {string.Join(", ", events)})";
        }
    }
}
