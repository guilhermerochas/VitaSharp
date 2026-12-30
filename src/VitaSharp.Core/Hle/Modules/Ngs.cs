using System.Collections.Concurrent;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Audio;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceNgs: the Vita's voice-graph audio engine. Voices (players, ATRAC9 decoders, busses) are patched together;
/// sceNgsSystemUpdate renders one granule and the master buss output is read back by the game.
/// </summary>
public sealed partial class Ngs : HleModule
{
    /// <summary>libngs (SceNgs) mixes voices in user mode; SceSulphaNgs (the debug trace link) is a kernel
    /// entry.</summary>
    public override HleCost DefaultCost => HleCost.UserLibrary;

    const int OK = 0, ERROR = unchecked((int)0x804A0001), INVALID_ARG = unchecked((int)0x804A0002), INVALID_STATE = unchecked((int)0x804A0010),
        INVALID_HANDLE = unchecked((int)0x804A000C), PATCH_NOT_AVAIL = unchecked((int)0x804A000E);
    const int AT9_END_OF_DATA = 0, AT9_SWAPPED = 1, AT9_DECODE_ERROR = 3, AT9_LOOPED = 4;
    const int PLAYER_END_OF_DATA = 0, PLAYER_SWAPPED = 1, PLAYER_LOOPED = 2;
    static readonly bool At9ErrorSilence = Environment.GetEnvironmentVariable(EnvVars.At9ErrorSilence) != "0";

    readonly ConcurrentDictionary<uint, NgsSystem> _systems = new();
    readonly ConcurrentDictionary<uint, NgsRack> _racks = new();
    readonly ConcurrentDictionary<uint, NgsVoice> _voices = new();
    readonly ConcurrentDictionary<uint, NgsPatch> _patches = new();
    uint _definitions;

    uint Definitions()
    {
        if (_definitions != 0) return _definitions;
        uint a = Emu.Memory.Alloc((uint)NgsBuss.Max * 8, "NGS voice definitions", MemoryRegion.User, 16);
        for (uint i = 0; i < (uint)NgsBuss.Max; i++)
        {
            GuestMemory.W32(a + i * 8, i);
            GuestMemory.W32(a + i * 8 + 4, NgsModules.OutputCount((NgsBuss)i));
        }
        return _definitions = a;
    }

    uint Def(NgsBuss b) => Definitions() + (uint)b * 8;

    [Hle("sceNgsVoiceDefGetMasterBussInternal")]
    [Hle] uint sceNgsVoiceDefGetMasterBuss() => Def(NgsBuss.Master);
    [Hle("sceNgsVoiceDefGetCompressorBussInternal")]
    [Hle] uint sceNgsVoiceDefGetCompressorBuss() => Def(NgsBuss.Compressor);
    [Hle("sceNgsVoiceDefGetCompressorSideChainBussInternal")]
    [Hle] uint sceNgsVoiceDefGetCompressorSideChainBuss() => Def(NgsBuss.SideChainCompressor);
    [Hle("sceNgsVoiceDefGetDelayBussInternal")]
    [Hle] uint sceNgsVoiceDefGetDelayBuss() => Def(NgsBuss.Delay);
    [Hle("sceNgsVoiceDefGetDistortionBussInternal")]
    [Hle] uint sceNgsVoiceDefGetDistortionBuss() => Def(NgsBuss.Distortion);
    [Hle("sceNgsVoiceDefGetEnvelopeBussInternal")]
    [Hle] uint sceNgsVoiceDefGetEnvelopeBuss() => Def(NgsBuss.Envelope);
    [Hle("sceNgsVoiceDefGetEqBussInternal")]
    [Hle] uint sceNgsVoiceDefGetEqBuss() => Def(NgsBuss.Equalization);
    [Hle("sceNgsVoiceDefGetMixerBussInternal")]
    [Hle] uint sceNgsVoiceDefGetMixerBuss() => Def(NgsBuss.Mixer);
    [Hle("sceNgsVoiceDefGetPauserBussInternal")]
    [Hle] uint sceNgsVoiceDefGetPauserBuss() => Def(NgsBuss.Pauser);
    [Hle("sceNgsVoiceDefGetPitchShiftBussInternal")]
    [Hle] uint sceNgsVoiceDefGetPitchShiftBuss() => Def(NgsBuss.PitchShift);
    [Hle("sceNgsVoiceDefGetReverbBussInternal")]
    [Hle] uint sceNgsVoiceDefGetReverbBuss() => Def(NgsBuss.Reverb);
    [Hle("sceNgsVoiceDefGetSasEmuVoiceInternal")]
    [Hle] uint sceNgsVoiceDefGetSasEmuVoice() => Def(NgsBuss.SasEmulation);
    [Hle("sceNgsVoiceDefGetSimpleVoiceInternal")]
    [Hle] uint sceNgsVoiceDefGetSimpleVoice() => Def(NgsBuss.Simple);
    [Hle("sceNgsVoiceDefGetAtrac9VoiceInternal")]
    [Hle] uint sceNgsVoiceDefGetAtrac9Voice() => Def(NgsBuss.Atrac9);
    [Hle("sceNgsVoiceDefGetSimpleAtrac9VoiceInternal")]
    [Hle] uint sceNgsVoiceDefGetSimpleAtrac9Voice() => Def(NgsBuss.SimpleAtrac9);
    [Hle("sceNgsVoiceDefGetScreamVoiceInternal")]
    [Hle] uint sceNgsVoiceDefGetScreamVoice() => Def(NgsBuss.Scream);
    [Hle("sceNgsVoiceDefGetScreamVoiceAT9Internal")]
    [Hle] uint sceNgsVoiceDefGetScreamAtrac9Voice() => Def(NgsBuss.ScreamAtrac9);
    [Hle("sceNgsVoiceDefGetTemplate1Internal")]
    [Hle] uint sceNgsVoiceDefGetTemplate1() => Def(NgsBuss.NormalPlayer);

    // =================================================================== system / rack

    [Hle("sceNgsSystemGetRequiredMemorySizeInternal")]
    [Hle]
    int sceNgsSystemGetRequiredMemorySize(uint parameters, Ptr<uint> size)
    {
        if (parameters == 0 || size.Address == 0) return INVALID_ARG;
        size.Value = 256;
        return OK;
    }

    // Sulpha is the NGS debugging/profiling link to the PC tools: nothing is connected
    [Hle(Cost = HleCost.KernelEntry)] int sceSulphaNgsSetVoiceName(uint voice, uint name) => 0;
    [Hle(Cost = HleCost.KernelEntry)] int sceSulphaNgsSetSynthName(uint synth, uint name) => 0;
    [Hle(Cost = HleCost.KernelEntry)] int sceSulphaNgsSetRackName(uint rack, uint name) => 0;
    [Hle(Cost = HleCost.KernelEntry)] int sceSulphaNgsTrace(uint message) => 0;

    /// <summary>SceSulphaNgsConfig (8): max_named_samples, api_trace_buffer_size (FW 3.60 defaults 1024 / 4096).</summary>
    [Hle(Cost = HleCost.KernelEntry)]
    int sceSulphaNgsGetDefaultConfig(uint config)
    {
        if (config == 0) return INVALID_ARG; // Sulpha's own error codes are undocumented
        GuestMemory.W32(config, 1024);
        GuestMemory.W32(config + 4, 4096);
        return OK;
    }

    /// <summary>Memory for the trace agent. The HLE never uses it; the size is an HLE choice, not the firmware's.</summary>
    [Hle(Cost = HleCost.KernelEntry)]
    int sceSulphaNgsGetNeededMemory(uint config, Ptr<uint> size)
    {
        if (config == 0 || size.IsNull) return INVALID_ARG;
        size.Value = 16 + GuestMemory.R32(config) * 16 + GuestMemory.R32(config + 4);
        return OK;
    }

    [Hle(Cost = HleCost.KernelEntry)] int sceSulphaNgsInit(uint config, uint buffer, uint size) => config == 0 || buffer == 0 ? INVALID_ARG : OK;
    [Hle(Cost = HleCost.KernelEntry)] int sceSulphaNgsShutdown() => OK;
    [Hle(Cost = HleCost.KernelEntry)] int sceSulphaNgsSetSampleName(uint location, uint length, uint name) => location == 0 || length == 0 ? INVALID_ARG : OK;

    [Hle("sceNgsSystemInitInternal")]
    [Hle]
    int sceNgsSystemInit(uint memspace, uint memsize, uint p, Ptr<uint> outSystem)
    {
        if (memspace == 0 || p == 0 || outSystem.Address == 0) return INVALID_ARG;
        var s = new NgsSystem
        {
            Handle = memspace,
            MaxVoices = (int)GuestMemory.R32(p + 4),
            Granularity = Math.Max((int)GuestMemory.R32(p + 8), 1),
            SampleRate = (int)GuestMemory.R32(p + 12),
        };
        if (s.SampleRate <= 0) s.SampleRate = 48000;
        s.CallbackInfo = Emu.Memory.Alloc(64, "NGS callback info", MemoryRegion.User, 16);
        _systems[memspace] = s;
        outSystem.Value = memspace;
        Log.Info($"NGS system: granularity {s.Granularity}, {s.SampleRate} Hz, {s.MaxVoices} voices");
        AudioDiagnostics.StreamOpened($"ngs:{memspace:X8}", $"NGS system 0x{memspace:X8}: granularity {s.Granularity}, {s.SampleRate} Hz, {s.MaxVoices} voices");
        AudioDiagnostics.StreamDetails($"ngs:{memspace:X8}", () => DescribeGraph(s));
        return OK;
    }

    [Hle("sceNgsSystemReleaseInternal")]
    [Hle]
    int sceNgsSystemRelease(uint system)
    {
        if (!_systems.TryRemove(system, out var s)) return INVALID_HANDLE;
        AudioDiagnostics.StreamClosed($"ngs:{system:X8}");
        lock (s.Lock)
        {
            foreach (var r in s.Racks) ReleaseRack(r);
            s.Racks.Clear();
            s.Queue.Clear();
        }
        return OK;
    }

    [Hle("sceNgsSystemSetFlagsInternal")]
    [Hle] int sceNgsSystemSetFlags(uint system, uint flags) => OK;
    // sceNgsSystemLock keeps sceNgsSystemUpdate (on other threads) from running while the game changes several voices.
    // It is not owned: Sengoku Musou 2 Empires counts its lock users and the last one out unlocks, whichever thread
    // locked first. A host Monitor (owned, and blocking while holding an emulated core) deadlocked it.
    [Hle("sceNgsSystemLockInternal")]
    [Hle]
    int sceNgsSystemLock(uint system)
    {
        if (!_systems.TryGetValue(system, out var s)) return OK;
        object self = Self;
        if (!WaitGuestUnlocked(s, self, acquire: true))
            using (Scheduler.Block()) WaitGuestUnlocked(s, self, acquire: true, block: true);
        return OK;
    }

    static object Self => (object?)GuestThread.Current ?? Thread.CurrentThread;
    bool Live => Emu is null || Emu.Running;

    [Hle("sceNgsSystemUnlockInternal")]
    [Hle]
    int sceNgsSystemUnlock(uint system)
    {
        if (!_systems.TryGetValue(system, out var s)) return OK;
        lock (s.GuestLockGate)
        {
            if (s.GuestLockCount > 0 && --s.GuestLockCount == 0)
            {
                s.GuestLocker = null;
                Monitor.PulseAll(s.GuestLockGate);
            }
        }
        return OK;
    }

    /// <summary>
    /// True when the guest lock is free or last taken by <paramref name="self"/> (then taken again when
    /// <paramref name="acquire"/>). With <paramref name="block"/> it first waits for that, so call it inside
    /// Scheduler.Block() to not hold an emulated core meanwhile.
    /// </summary>
    bool WaitGuestUnlocked(NgsSystem s, object self, bool acquire, bool block = false)
    {
        lock (s.GuestLockGate)
        {
            while (block && s.GuestLockCount != 0 && s.GuestLocker != self && Live)
                Monitor.Wait(s.GuestLockGate, 50);
            if (s.GuestLockCount != 0 && s.GuestLocker != self && !(block && !Live)) return false;
            if (acquire) { s.GuestLockCount++; s.GuestLocker = self; }
            return true;
        }
    }

    /// <summary>sceNgsSystemUpdate does not run while another thread holds the guest lock.</summary>
    void WaitForGuestLock(NgsSystem s)
    {
        object self = Self;
        if (!WaitGuestUnlocked(s, self, acquire: false))
            using (Scheduler.Block()) WaitGuestUnlocked(s, self, acquire: false, block: true);
    }
    [Hle("sceNgsSystemSetParamErrorCallbackInternal")]
    [Hle] int sceNgsSystemSetParamErrorCallback(uint system, uint cb) => OK;
    [Hle("sceNgsRackSetParamErrorCallbackInternal")]
    [Hle] int sceNgsRackSetParamErrorCallback(uint rack, uint cb) => OK;

    /// <summary>What the HLE itself keeps for one voice (handle, parameter blocks, patch records). It lives in a block
    /// of its own, outside the game's rack buffer, which only gets the bytes the firmware uses.</summary>
    static uint VoiceFootprint(NgsBuss type, uint patchesPerOutput)
    {
        uint paramBytes = 0;
        foreach (var k in NgsModules.Chain(type)) paramBytes += 2 * ((NgsModules.ParamSize(k) + 15) & ~15u);
        return 32 + paramBytes + patchesPerOutput * NgsModules.OutputCount(type) * 32;
    }

    /// <summary>SceNgsRackDescription {definition, voices, channelsPerVoice, maxPatchesPerInput, patchesPerOutput}.</summary>
    int ReadRackDescription(NgsSystem system, uint desc, out NgsBuss type, out int voices, out int channels, out int patchesPerOutput)
    {
        type = NgsBuss.Max;
        voices = 0;
        channels = 0;
        patchesPerOutput = 0;
        uint def = desc == 0 ? 0 : GuestMemory.R32(desc);
        if (def == 0)
        {
            return INVALID_ARG;
        }

        type = (NgsBuss)GuestMemory.R32(def);
        voices = (int)GuestMemory.R32(desc + 4);
        channels = (int)GuestMemory.R32(desc + 8);
        int maxPatchesPerInput = (int)GuestMemory.R32(desc + 12);
        patchesPerOutput = (int)GuestMemory.R32(desc + 16);
        return CheckRackDescription(system, type, voices, channels, maxPatchesPerInput, patchesPerOutput);
    }

    [Hle("sceNgsRackGetRequiredMemorySizeInternal")]
    [Hle]
    int sceNgsRackGetRequiredMemorySize(uint system, uint desc, Ptr<uint> size)
    {
        if (!_systems.TryGetValue(system, out NgsSystem? sys)) return INVALID_HANDLE;
        if (desc == 0 || size.Address == 0) return INVALID_ARG;
        int status = ReadRackDescription(sys, desc, out NgsBuss type, out int voices, out int channels, out int patchesPerOutput);
        if (status != OK)
        {
            return status;
        }

        size.Value = FirmwareRackBytes(type, (uint)voices, (uint)channels, (uint)patchesPerOutput, (uint)sys.Granularity);
        return OK;
    }

    [Hle("sceNgsRackInitInternal")]
    [Hle]
    int sceNgsRackInit(uint system, uint bufferInfo, uint desc, Ptr<uint> outRack)
    {
        if (!_systems.TryGetValue(system, out var sys)) return INVALID_HANDLE;
        if (bufferInfo == 0 || desc == 0 || outRack.Address == 0) return INVALID_ARG;
        uint mem = GuestMemory.R32(bufferInfo), memSize = GuestMemory.R32(bufferInfo + 4);
        uint def = GuestMemory.R32(desc);
        if (mem == 0 || def == 0) return INVALID_ARG;
        int status = ReadRackDescription(sys, desc, out NgsBuss type, out int voiceCount, out int channels, out int patchesPerOutput);
        if (status != OK)
        {
            return status;
        }

        uint firmwareBytes = FirmwareRackBytes(type, (uint)voiceCount, (uint)channels, (uint)patchesPerOutput, (uint)sys.Granularity);
        if (memSize < firmwareBytes)
        {
            Log.Info($"NGS rack init: memory 0x{mem:X8} size 0x{memSize:X} is below the 0x{firmwareBytes:X} the firmware needs");
            return MEMORY_TOO_SMALL;
        }

        // The firmware lays its rack, voice and parameter records over the game's buffer; the HLE clears exactly that
        // span and keeps its own records in a block of its own, so nothing past the firmware's size is touched.
        // The cursor starts 48 bytes in: allocations are aligned relative to the rack handle (the old layout), which
        // can move the first one up to 15 bytes, still inside the 64 spare bytes of the block.
        uint stateBytes = 64 + (uint)voiceCount * VoiceFootprint(type, (uint)Math.Max(patchesPerOutput, 1));
        uint state = Emu.Memory.Alloc(stateBytes, "NGS rack state", MemoryRegion.User, 16);
        var rack = new NgsRack
        {
            Handle = mem, System = sys, Type = type, Chain = NgsModules.Chain(type),
            ChannelsPerVoice = channels, MaxPatchesPerInput = (int)GuestMemory.R32(desc + 12),
            PatchesPerOutput = Math.Max(patchesPerOutput, 1),
            OutputCount = GuestMemory.R32(def + 4), AllocCursor = state + 48, AllocEnd = state + stateBytes,
            GameBytes = firmwareBytes, StateBlock = state,
        };
        GuestMemory.Fill(mem, 0, firmwareBytes);
        Log.Info($"NGS rack init: {type} x{voiceCount}, memory 0x{mem:X8} size 0x{memSize:X}, firmware uses 0x{firmwareBytes:X} (HLE wrote 0x{mem:X8}..0x{mem + firmwareBytes:X8}), HLE state 0x{state:X8} size 0x{stateBytes:X}");
        lock (sys.Lock)
        {
            for (int v = 0; v < voiceCount; v++)
            {
                uint handle = rack.Alloc(32);
                if (handle == 0) return ERROR;
                var voice = new NgsVoice { Handle = handle, Rack = rack };
                voice.Patches = new NgsPatch?[4][];
                for (int o = 0; o < 4; o++) voice.Patches[o] = new NgsPatch?[rack.PatchesPerOutput];
                voice.Input = new float[sys.Granularity * 2];
                voice.Modules = new NgsModuleData[rack.Chain.Length];
                for (int m = 0; m < rack.Chain.Length; m++)
                {
                    var kind = rack.Chain[m];
                    uint psize = NgsModules.ParamSize(kind);
                    uint addr = psize == 0 ? 0 : rack.Alloc(2 * ((psize + 15) & ~15u));
                    if (psize != 0 && addr == 0) return ERROR;
                    if (addr != 0) GuestMemory.Fill(addr, 0, psize);
                    var md = new NgsModuleData { Voice = voice, Index = m, Kind = kind, ParamAddr = addr, ParamSize = psize };
                    md.GuestState = kind switch
                    {
                        NgsModuleKind.Player or NgsModuleKind.Atrac9 => new byte[24],
                        NgsModuleKind.Output => new byte[sys.Granularity * 4],
                        NgsModuleKind.Envelope => new byte[20],
                        NgsModuleKind.Compressor => new byte[16],
                        _ => [],
                    };
                    if (kind is NgsModuleKind.Player or NgsModuleKind.Atrac9) md.Source = new NgsSourceState();
                    voice.Modules[m] = md;
                }
                rack.Voices.Add(voice);
                _voices[handle] = voice;
            }
            sys.Racks.Add(rack);
        }
        _racks[mem] = rack;
        outRack.Value = mem;
        return OK;
    }

    void ReleaseRack(NgsRack rack)
    {
        foreach (var v in rack.Voices)
        {
            rack.System.Queue.Remove(v);
            _voices.TryRemove(v.Handle, out _);
            foreach (var po in v.Patches) foreach (var p in po) if (p != null) _patches.TryRemove(p.Handle, out _);
        }
        _racks.TryRemove(rack.Handle, out _);
        if (rack.StateBlock != 0)
        {
            Emu.Memory.Free(rack.StateBlock);
            rack.StateBlock = 0;
        }
    }

    [Hle("sceNgsRackReleaseInternal")]
    [Hle]
    int sceNgsRackRelease(uint rack, uint callback)
    {
        if (!_racks.TryGetValue(rack, out var r)) return INVALID_ARG;
        lock (r.System.Lock)
        {
            ReleaseRack(r);
            r.System.Racks.Remove(r);
        }
        if (callback != 0) GuestThread.Current?.CallGuest(callback, rack);
        return OK;
    }

    [Hle("sceNgsRackGetVoiceHandleInternal")]
    [Hle]
    int sceNgsRackGetVoiceHandle(uint rack, uint index, Ptr<uint> outVoice)
    {
        if (!_racks.TryGetValue(rack, out var r) || outVoice.Address == 0) return INVALID_ARG;
        if (index >= r.Voices.Count) return INVALID_ARG;
        outVoice.Value = r.Voices[(int)index].Handle;
        return OK;
    }

    // =================================================================== patches

    [Hle("sceNgsPatchCreateRoutingInternal")]
    [Hle]
    int sceNgsPatchCreateRouting(uint setup, Ptr<uint> outPatch)
    {
        if (setup == 0 || outPatch.Address == 0) return INVALID_ARG;
        if (!_voices.TryGetValue(GuestMemory.R32(setup), out var src) || !_voices.TryGetValue(GuestMemory.R32(setup + 12), out var dst)) return INVALID_ARG;
        int outIndex = (int)GuestMemory.R32(setup + 4), sub = (int)GuestMemory.R32(setup + 8), destIndex = (int)GuestMemory.R32(setup + 16);
        var sys = src.Rack.System;
        lock (sys.Lock)
        {
            if (outIndex < 0 || outIndex >= 4) return ERROR;
            var slots = src.Patches[outIndex];
            if (sub == -1)
            {
                for (int i = 0; i < slots.Length; i++)
                    if (slots[i] == null || !slots[i]!.Active) { sub = i; break; }
            }
            if (sub < 0 || sub >= slots.Length) return ERROR;
            if (slots[sub] is { Active: true }) return ERROR;
            var p = slots[sub];
            if (p == null)
            {
                uint h = src.Rack.Alloc(32);
                if (h == 0) h = Emu.Memory.Alloc(32, "NGS patch", MemoryRegion.User, 16);
                p = new NgsPatch { Handle = h, Source = src, Dest = dst };
                slots[sub] = p;
                _patches[h] = p;
            }
            else { p.Source = src; p.Dest = dst; }
            p.OutputIndex = outIndex;
            p.SubIndex = sub;
            p.DestIndex = destIndex;
            Array.Clear(p.Volume);
            Resort(sys);
            outPatch.Value = p.Handle;
        }
        return OK;
    }

    [Hle("sceNgsPatchRemoveRoutingInternal")]
    [Hle]
    int sceNgsPatchRemoveRouting(uint patch)
    {
        if (!_patches.TryGetValue(patch, out var p)) return INVALID_ARG;
        lock (p.Source.Rack.System.Lock) p.SubIndex = -1;
        return OK;
    }

    [Hle]
    int sceNgsPatchGetInfo(uint patch, uint propInfo, uint deliveryInfo)
    {
        if (!_patches.TryGetValue(patch, out var p)) return INVALID_ARG;
        if (propInfo != 0)
        {
            GuestMemory.W32(propInfo, (uint)p.Source.Rack.ChannelsPerVoice);
            GuestMemory.W32(propInfo + 4, (uint)p.Dest.Rack.ChannelsPerVoice);
            for (int i = 0; i < 2; i++) for (int j = 0; j < 2; j++) GuestMemory.Write(propInfo + 8 + (uint)(i * 2 + j) * 4, p.Volume[i, j]);
        }
        if (deliveryInfo != 0)
        {
            GuestMemory.W32(deliveryInfo, p.Source.Handle);
            GuestMemory.W32(deliveryInfo + 4, (uint)p.OutputIndex);
            GuestMemory.W32(deliveryInfo + 8, (uint)p.SubIndex);
            GuestMemory.W32(deliveryInfo + 12, p.Dest.Handle);
            GuestMemory.W32(deliveryInfo + 16, (uint)p.DestIndex);
        }
        return OK;
    }

    [Hle]
    int sceNgsVoicePatchSetVolumesMatrix(uint patch, uint matrix)
    {
        if (!_patches.TryGetValue(patch, out var p) || !p.Active || matrix == 0) return INVALID_ARG;
        for (int i = 0; i < 2; i++) for (int j = 0; j < 2; j++) p.Volume[i, j] = GuestMemory.Read<float>(matrix + (uint)(i * 2 + j) * 4);
        return OK;
    }

    [Hle]
    int sceNgsVoicePatchSetVolume(uint patch, int outCh, int inCh, float vol)
    {
        if (!_patches.TryGetValue(patch, out var p) || !p.Active || outCh is < 0 or > 1 || inCh is < 0 or > 1) return INVALID_ARG;
        p.Volume[outCh, inCh] = vol;
        return OK;
    }

    [Hle]
    int sceNgsVoicePatchSetVolumes(uint patch, int outCh, uint volumes, int count)
    {
        if (!_patches.TryGetValue(patch, out var p) || !p.Active || volumes == 0 || outCh is < 0 or > 1) return INVALID_ARG;
        for (int i = 0; i < Math.Min(count, 2); i++) p.Volume[outCh, i] = GuestMemory.Read<float>(volumes + (uint)i * 4);
        return OK;
    }

    [Hle("sceNgsVoiceGetOutputPatchInternal")]
    [Hle]
    int sceNgsVoiceGetOutputPatch(uint voice, int outIndex, int sub, Ptr<uint> outPatch)
    {
        if (!_voices.TryGetValue(voice, out var v) || outPatch.Address == 0 || outIndex is < 0 or >= 4) return INVALID_ARG;
        if (sub < 0 || sub >= v.Patches[outIndex].Length) return INVALID_ARG;
        var p = v.Patches[outIndex][sub];
        // no routing on that output: SCE_NGS_ERROR_PATCH_NOT_AVAIL with a null handle (as in Vita3K). Games test the
        // result, not the handle: FIFA 13 creates its crowd/commentary voices' routings only when this call fails, and
        // with OK + 0 those voices were never connected to the mixer
        outPatch.Value = p is { Active: true } ? p.Handle : 0;
        return p is { Active: true } ? OK : PATCH_NOT_AVAIL;
    }

    /// <summary>Keeps every source voice before its destinations in the processing queue.</summary>
    static void Resort(NgsSystem s)
    {
        var q = s.Queue;
        for (int pass = 0; pass < q.Count; pass++)
        {
            bool moved = false;
            for (int i = 0; i < q.Count; i++)
            {
                var v = q[i];
                foreach (var outs in v.Patches)
                    foreach (var p in outs)
                    {
                        if (p is not { Active: true }) continue;
                        int d = q.IndexOf(p.Dest);
                        if (d >= 0 && d < i)
                        {
                            q.RemoveAt(d);
                            q.Add(p.Dest);
                            moved = true;
                        }
                    }
            }
            if (!moved) break;
        }
    }

    // =================================================================== voices

    NgsModuleData? Module(uint voice, uint index) => _voices.TryGetValue(voice, out var v) && index < v.Modules.Length ? v.Modules[index] : null;

    [Hle("sceNgsVoiceInitInternal")]
    [Hle]
    int sceNgsVoiceInit(uint voice, uint preset, uint flags)
    {
        if (!_voices.TryGetValue(voice, out var v)) return INVALID_ARG;
        if (v.State == NgsVoiceState.Active) return INVALID_STATE;
        TraceVoice(v, $"init flags {flags} preset 0x{preset:X8}");
        lock (v.Rack.System.Lock)
        {
            if (flags is 0 or 7) v.State = NgsVoiceState.Available;
            if ((flags & 1) != 0)
                foreach (var outs in v.Patches) foreach (var p in outs) if (p != null) p.SubIndex = -1;
            if ((flags & 2) != 0)
            {
                if (preset != 0) SetPreset(v, preset);
                else foreach (var m in v.Modules) { m.Source?.Reset(); Array.Clear(m.GuestState); }
            }
            if ((flags & 4) != 0) foreach (var m in v.Modules) { m.Callback = 0; m.UserData = 0; }
        }
        return OK;
    }

    bool SetPreset(NgsVoice v, uint preset)
    {
        int dataOff = (int)GuestMemory.R32(preset + 8);
        uint dataSize = GuestMemory.R32(preset + 12);
        int bypassOff = (int)GuestMemory.R32(preset + 16);
        uint bypassCount = GuestMemory.R32(preset + 20);
        bool ok = true;
        if (dataOff != 0) ok = ParseParamsBlock(v, (uint)(preset + dataOff), dataSize) == 0;
        if (bypassOff != 0)
            for (uint i = 0; i < bypassCount; i++)
            {
                uint idx = GuestMemory.R32((uint)(preset + bypassOff) + i * 4);
                if (idx < v.Modules.Length) v.Modules[idx].Bypassed = true;
            }
        return ok;
    }

    [Hle("sceNgsVoiceSetPresetInternal")]
    [Hle]
    int sceNgsVoiceSetPreset(uint voice, uint preset)
    {
        if (!_voices.TryGetValue(voice, out var v) || preset == 0) return INVALID_ARG;
        lock (v.Rack.System.Lock) return SetPreset(v, preset) ? OK : ERROR;
    }

    static int ParseParamsBlock(NgsVoice v, uint header, uint size)
    {
        int errors = 0;
        uint p = header, end = header + size;
        while (p + 16 <= end)
        {
            uint moduleId = GuestMemory.R32(p);
            uint descSize = GuestMemory.R32(p + 12);
            if (descSize == 0) { errors++; break; }
            if (moduleId < v.Modules.Length)
            {
                var m = v.Modules[moduleId];
                if (m.Locked != null || descSize > m.ParamSize || m.ParamAddr == 0) errors++;
                else GuestMemory.Copy(m.ParamAddr, p + 8, descSize);
            }
            else errors++;
            p += 8 + descSize;
        }
        return errors;
    }

    [Hle]
    int sceNgsVoiceSetParamsBlock(uint voice, uint header, uint size, Ptr<int> numErrors)
    {
        if (!_voices.TryGetValue(voice, out var v)) return INVALID_ARG;
        int errors;
        lock (v.Rack.System.Lock) errors = ParseParamsBlock(v, header, size);
        TraceVoice(v, $"params block ({errors} errors)");
        numErrors.TrySet(errors);
        return errors == 0 ? OK : ERROR;
    }

    [Hle]
    int sceNgsVoiceLockParams(uint voice, uint module, uint paramId, uint bufferInfo)
    {
        var m = Module(voice, module);
        if (m == null || bufferInfo == 0) return INVALID_ARG;
        lock (m.Voice.Rack.System.Lock)
        {
            if (m.Locked != null) return ERROR;
            if (m.LockBuffer == null || m.LockBuffer.Length != (int)m.ParamSize) m.LockBuffer = new byte[m.ParamSize];
            if (m.ParamSize != 0) GuestMemory.Span(m.ParamAddr, (int)m.ParamSize).CopyTo(m.LockBuffer);
            m.Locked = m.LockBuffer;
            if (m.ParamAddr != 0) GuestMemory.W32(m.ParamAddr, paramId);
        }
        GuestMemory.W32(bufferInfo, m.ParamAddr);
        GuestMemory.W32(bufferInfo + 4, m.ParamSize);
        return OK;
    }

    [Hle]
    int sceNgsVoiceUnlockParams(uint voice, uint module)
    {
        var m = Module(voice, module);
        if (m == null) return INVALID_ARG;
        lock (m.Voice.Rack.System.Lock)
        {
            if (m.Locked == null) return ERROR;
            m.Locked = null;
        }
        if (m.Source != null) TraceVoice(m.Voice, "unlock params");
        else if (Trace && m.ParamAddr != 0) Log.Info($"[ngs] voice 0x{m.Voice.Handle:X8} t{m.Voice.FrameCount} module {m.Index} {m.Kind} params: {Convert.ToHexString(GuestMemory.Span(m.ParamAddr, (int)m.ParamSize))}");
        return OK;
    }

    [Hle("sceNgsVoiceBypassModuleInternal")]
    [Hle]
    int sceNgsVoiceBypassModule(uint voice, uint module, uint flag)
    {
        var m = Module(voice, module);
        if (m == null) return INVALID_ARG;
        m.Bypassed = (flag & 2) != 0;
        return OK;
    }

    [Hle("sceNgsVoiceGetModuleBypassInternal")]
    [Hle]
    int sceNgsVoiceGetModuleBypass(uint voice, uint module, Ptr<uint> flag)
    {
        var m = Module(voice, module);
        if (m == null) return INVALID_ARG;
        flag.TrySet(m.Bypassed ? 2u : 0u);
        return OK;
    }

    [Hle]
    int sceNgsVoiceGetModuleType(uint voice, uint module, Ptr<uint> type)
    {
        var m = Module(voice, module);
        if (m == null) return INVALID_ARG;
        type.TrySet(NgsModules.Id(m.Kind));
        return OK;
    }

    [Hle("sceNgsVoiceSetModuleCallbackInternal")]
    [Hle]
    int sceNgsVoiceSetModuleCallback(uint voice, uint module, uint callback, uint userData)
    {
        var m = Module(voice, module);
        if (m == null) return INVALID_ARG;
        m.Callback = callback;
        m.UserData = userData;
        return OK;
    }

    [Hle("sceNgsVoiceSetFinishedCallbackInternal")]
    [Hle]
    int sceNgsVoiceSetFinishedCallback(uint voice, uint callback, uint userData)
    {
        if (!_voices.TryGetValue(voice, out var v)) return INVALID_ARG;
        v.FinishedCallback = callback;
        v.FinishedUserData = userData;
        return OK;
    }

    [Hle]
    int sceNgsVoiceGetStateData(uint voice, uint module, uint mem, uint size)
    {
        var m = Module(voice, module);
        if (m == null)
        {
            if (Trace) Log.Info($"[ngs] state read of voice 0x{voice:X8} module {module} failed (unknown voice or module) by {CallerInfo()}");
            return INVALID_ARG;
        }
        if (mem != 0)
        {
            GuestMemory.Fill(mem, 0, size);
            TraceStateRead(m);
            lock (m.Voice.Rack.System.Lock)
                m.GuestState.AsSpan(0, (int)Math.Min(size, (uint)m.GuestState.Length)).CopyTo(GuestMemory.Span(mem, (int)size));
        }
        return OK;
    }

    static uint StateBits(NgsVoice v)
    {
        uint s = v.State switch { NgsVoiceState.Active => 1u, NgsVoiceState.Finalizing => 4u, NgsVoiceState.Unloading => 8u, _ => 0u };
        if (v.Pending) s |= 0x10;
        if (v.Paused) s |= 0x20;
        if (v.KeyedOff) s |= 0x40;
        return s;
    }

    int _infoCalls;

    [Hle]
    int sceNgsVoiceGetInfo(uint voice, uint info)
    {
        if (!_voices.TryGetValue(voice, out var v) || info == 0) return INVALID_ARG;
        if (Log.Level <= LogLevel.Debug && (++_infoCalls & 63) == 0)
        {
            var pm = v.Modules.Length > 0 ? v.Modules[0] : null;
            Log.Debug($"ngs info voice 0x{voice:X8} state 0x{StateBits(v):X} frames {v.FrameCount} queued {v.Rack.System.Queue.Contains(v)}"
                + (pm?.Source != null ? $" player pos {GetState(pm, 0)} buf {GetState(pm, 4)} samples {GetState(pm, 8)} bytes {GetState(pm, 12)} avail {pm.Source.Available}" : ""));
        }
        GuestMemory.W32(info, StateBits(v));
        GuestMemory.W32(info + 4, (uint)v.Modules.Length);
        GuestMemory.W32(info + 8, 1);
        GuestMemory.W32(info + 12, v.Rack.OutputCount);
        GuestMemory.W32(info + 16, (uint)v.Rack.PatchesPerOutput);
        GuestMemory.W32(info + 20, v.FrameCount);
        return OK;
    }

    [Hle] int sceNgsVoiceGetParamsOutOfRange(uint voice, uint module, uint buf) => OK;

    void Transition(NgsVoice v, NgsVoiceState to)
    {
        var from = v.State;
        v.State = to;
        foreach (var m in v.Modules)
        {
            if (m.Kind == NgsModuleKind.Envelope && to == NgsVoiceState.Active && from == NgsVoiceState.Available) ResetEnvelope(m);
            if (m.Source == null) continue;
            if (to == NgsVoiceState.Active && from == NgsVoiceState.Available)
            {
                m.Source.Reset();
                // key on restarts the position and the "since key on" counters (+0..+15); the running totals (+16
                // samples, +20 bytes) keep counting across plays (Vita3K): FIFA 13's EAAudioCore measures each streamed
                // segment as total bytes minus a base it keeps per stream, and a total reset to 0 read as a finished
                // segment (the voice was killed and restarted 4-8 ticks into each commentary clip)
                Array.Clear(m.GuestState, 0, Math.Min(16, m.GuestState.Length));
                if (m.Kind == NgsModuleKind.Player)
                {
                    var pl = PlayerLayout(m); SetState(m, 4, pl.StartBuffer >= 0 ? m.ParamI8(pl.StartBuffer) : 0); // start buffer
                    SetState(m, 0, pl.StartBytes >= 0 ? (int)m.Param32(pl.StartBytes) : 0); // start bytes
                }
            }
        }
    }

    /// <summary>
    /// Offsets inside SceNgsPlayerParams. Two SDK layouts exist and games ship either: the 84-byte one with 12-byte
    /// buffer entries (buffer, bytes, loops, next) and a startBytes/startBuffer tail, and the 96-byte one (older
    /// titles such as God of War) with 16-byte entries (4 reserved bytes) and no start fields. The params descriptor
    /// size tells them apart.
    /// </summary>
    readonly record struct PlayerParamLayout(int Stride, int Freq, int StartBytes, int Channels, int Type, int StartBuffer);

    static PlayerParamLayout PlayerLayout(NgsModuleData m)
    {
        uint size = m.ParamSize == 0 ? 0 : m.Param32(4);
        return size >= 0x60
            ? new PlayerParamLayout(16, 0x48, -1, 0x58, 0x5B, -1)
            : new PlayerParamLayout(12, 56, 72, 76, 79, 81);
    }

    static void SetState(NgsModuleData m, int off, int v) => BitConverter.TryWriteBytes(m.GuestState.AsSpan(off), v);

    /// <summary>
    /// Follows a buffer's next index into the player state's current buffer (+4). An index that names no buffer slot
    /// (-1 ends the chain) leaves the last played buffer there: games read +4 as a slot number. Wwise's streamed
    /// voices release ring buffers from their own index up to it, stepping modulo the ring size, and with -1 there
    /// that loop never ended (Batman: Arkham Origins Blackgate's sound thread spun forever when a stream ran dry).
    /// </summary>
    static void SetChainedBuffer(NgsModuleData m, int next)
    {
        if (next is >= 0 and < 4) SetState(m, 4, next);
    }
    static int GetState(NgsModuleData m, int off) => BitConverter.ToInt32(m.GuestState, off);

    [Hle("sceNgsVoicePlayInternal")]
    [Hle]
    int sceNgsVoicePlay(uint voice)
    {
        if (!_voices.TryGetValue(voice, out var v)) return INVALID_ARG;
        var s = v.Rack.System;
        lock (s.Lock)
        {
            if (v.State != NgsVoiceState.Available) return ERROR;
            Transition(v, NgsVoiceState.Active);
            TraceVoice(v, "play");
            if (!v.Paused && !s.Queue.Contains(v))
            {
                s.Queue.Add(v);
                Resort(s);
            }
        }
        return OK;
    }

    void Stop(NgsVoice v)
    {
        if (v.State is not (NgsVoiceState.Active or NgsVoiceState.Finalizing)) return;
        TraceStaleSummary(v);
        TraceVoice(v, "stop");
        Transition(v, NgsVoiceState.Available);
        v.Rack.System.Queue.Remove(v);
        v.Paused = false;
    }

    [Hle("sceNgsVoiceKillInternal")]
    [Hle]
    int sceNgsVoiceKill(uint voice)
    {
        if (!_voices.TryGetValue(voice, out var v)) return INVALID_ARG;
        TraceVoice(v, $"kill from {CallerInfo()}");
        lock (v.Rack.System.Lock) Stop(v);
        return OK;
    }

    [Hle("sceNgsVoiceKeyOffInternal")]
    [Hle]
    int sceNgsVoiceKeyOff(uint voice)
    {
        if (!_voices.TryGetValue(voice, out var v)) return INVALID_ARG;
        TraceVoice(v, $"key off from {CallerInfo()}");
        // the voice finishes in the next sceNgsSystemUpdate, which calls its finished callback (Update): calling it here,
        // on the caller's thread, deadlocked MotorStorm RC, whose audio thread keys voices off while holding the
        // spinlock its finished callback takes
        lock (v.Rack.System.Lock)
        {
            if (v.State is not (NgsVoiceState.Active or NgsVoiceState.Finalizing)) return OK;
            v.State = NgsVoiceState.Finalizing;
            // with an envelope the voice plays its release and ends when it does (ProcessEnvelope); without one, or
            // with a 0 ms release, it ends in the next update
            if (ActiveEnvelope(v) is not { } env || !StartRelease(env)) v.KeyedOff = true;
        }
        return OK;
    }

    [Hle("sceNgsVoicePauseInternal")]
    [Hle]
    int sceNgsVoicePause(uint voice)
    {
        if (!_voices.TryGetValue(voice, out var v)) return INVALID_ARG;
        lock (v.Rack.System.Lock)
        {
            if (v.Paused) return INVALID_STATE;
            v.Paused = true;
            v.Rack.System.Queue.Remove(v);
        }
        return OK;
    }

    [Hle("sceNgsVoiceResumeInternal")]
    [Hle]
    int sceNgsVoiceResume(uint voice)
    {
        if (!_voices.TryGetValue(voice, out var v)) return INVALID_ARG;
        var s = v.Rack.System;
        lock (s.Lock)
        {
            if (!v.Paused) return OK;
            v.Paused = false;
            if (v.State is NgsVoiceState.Active or NgsVoiceState.Finalizing && !s.Queue.Contains(v)) { s.Queue.Add(v); Resort(s); }
        }
        return OK;
    }

    // =================================================================== update

    readonly record struct PendingCallback(NgsVoice Voice, uint Callback, uint UserData, uint ModuleId, int Reason, int Reason2, uint Ptr);

    // the callbacks of the sceNgsSystemUpdate running on this thread: called once it has left the system lock, so a
    // callback that waits for a lock of the game held by a thread inside an NGS call (MotorStorm RC's audio thread
    // holds its spinlock across sceNgsVoiceLockParams, and its finished callback takes that spinlock) cannot deadlock
    [ThreadStatic] static List<PendingCallback>? t_deferred, t_spare;

    void InvokeCallback(NgsVoice v, uint callback, uint userData, uint moduleId, int reason, int reason2, uint ptr)
    {
        TraceVoice(v, $"callback 0x{callback:X8} module 0x{moduleId:X4} reason {reason} {reason2} ptr 0x{ptr:X8}");
        if (callback == 0) return;
        if (t_deferred is { } deferred) { deferred.Add(new(v, callback, userData, moduleId, reason, reason2, ptr)); return; }
        CallNow(v, callback, userData, moduleId, reason, reason2, ptr);
    }

    void CallNow(NgsVoice v, uint callback, uint userData, uint moduleId, int reason, int reason2, uint ptr)
    {
        var t = GuestThread.Current;
        if (t == null) return;
        uint info = v.Rack.System.CallbackInfo;
        GuestMemory.W32(info, v.Handle);
        GuestMemory.W32(info + 4, v.Rack.Handle);
        GuestMemory.W32(info + 8, moduleId);
        GuestMemory.W32(info + 12, (uint)reason);
        GuestMemory.W32(info + 16, (uint)reason2);
        GuestMemory.W32(info + 20, ptr);
        GuestMemory.W32(info + 24, userData);
        t.CallGuest(callback, info);
    }

    [Hle("sceNgsSystemUpdateInternal")]
    [Hle]
    int sceNgsSystemUpdate(uint system)
    {
        if (!_systems.TryGetValue(system, out var s)) return INVALID_HANDLE;
        WaitForGuestLock(s);
        var outer = t_deferred;
        var callbacks = t_spare ?? new List<PendingCallback>();
        t_spare = null;
        t_deferred = callbacks;
        try
        {
            lock (s.Lock)
            {
                // snapshot (voices may leave the queue while it runs) into a reused buffer; a nested update gets its own
                int n = s.Queue.Count;
                NgsVoice[] buf;
                if (s.UpdateDepth == 0)
                {
                    if (s.UpdateSnapshot.Length < n) s.UpdateSnapshot = new NgsVoice[Math.Max(n, s.UpdateSnapshot.Length * 2)];
                    buf = s.UpdateSnapshot;
                }
                else buf = new NgsVoice[n];
                s.Queue.CopyTo(buf);
                s.UpdateDepth++;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try { Update(new ReadOnlySpan<NgsVoice>(buf, 0, n)); }
                finally
                {
                    s.UpdateDepth--;
                    Interlocked.Add(ref s_updateTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
                    Interlocked.Increment(ref s_updates);
                    Interlocked.Add(ref s_voices, n);
                }
            }
        }
        finally { t_deferred = outer; }
        if (callbacks.Count > 0)
        {
            long tc = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var c in callbacks) CallNow(c.Voice, c.Callback, c.UserData, c.ModuleId, c.Reason, c.Reason2, c.Ptr);
            Interlocked.Add(ref s_callbackTicks, System.Diagnostics.Stopwatch.GetTimestamp() - tc);
        }
        callbacks.Clear();
        t_spare = callbacks;
        return OK;
    }

    void Update(ReadOnlySpan<NgsVoice> queue)
    {
        {
            foreach (var v in queue) Array.Clear(v.Input);
            foreach (var v in queue)
            {
                v.Product = null;
                if (v.KeyedOff && v.State == NgsVoiceState.Finalizing)
                {
                    // keyed off since the last update (sceNgsVoiceKeyOff): it ends here
                    InvokeCallback(v, v.FinishedCallback, v.FinishedUserData, 0, 0, 0, 0);
                    v.KeyedOff = false;
                    Stop(v);
                    continue;
                }
                bool finished = false;
                uint finishedModule = 0;
                foreach (var m in v.Modules)
                {
                    long tm = System.Diagnostics.Stopwatch.GetTimestamp();
                    bool done = Process(v, m);
                    CountModule(m.Kind, System.Diagnostics.Stopwatch.GetTimestamp() - tm);
                    if (done)
                    {
                        finished = true;
                        finishedModule = NgsModules.Id(m.Kind);
                    }
                }
                if (finished)
                {
                    v.KeyedOff = true;
                    v.State = NgsVoiceState.Finalizing;
                    InvokeCallback(v, v.FinishedCallback, v.FinishedUserData, finishedModule, 0, 0, 0);
                    v.KeyedOff = false;
                    Stop(v);
                }
                DumpVoice(v);
                if (v.Product != null)
                {
                    long td = System.Diagnostics.Stopwatch.GetTimestamp();
                    Deliver(v, queue);
                    Interlocked.Add(ref s_deliverTicks, System.Diagnostics.Stopwatch.GetTimestamp() - td);
                }
                v.FrameCount++;
            }
        }
    }

    static bool Contains(ReadOnlySpan<NgsVoice> queue, NgsVoice voice)
    {
        foreach (var q in queue) if (ReferenceEquals(q, voice)) return true;
        return false;
    }

    /// <summary>
    /// Mixes the voice's product into the input of every destination routed from each of its outputs. A definition
    /// with several outputs (Simple and Scream 2, the ATRAC9 and player templates 4) ends in one module per output
    /// (the filters, the equalizers) that all carry the voice's sound; with those modules passthrough here every
    /// output carries the product (Vita3K: the equalizer copies product 0 to 1-3, the scheduler delivers each output
    /// of the definition). Only output 0 was delivered before: Rayman Legends routes its sound effects from output 1
    /// and they never reached the master buss. Busses have one output: their other rows stay undelivered as before.
    /// </summary>
    static void Deliver(NgsVoice v, ReadOnlySpan<NgsVoice> queue)
    {
        int outputs = (int)Math.Min(v.Rack.OutputCount, (uint)v.Patches.Length);
        if (outputs < 1)
        {
            outputs = 1;
        }

        bool delivered = false;
        for (int output = 0; output < outputs; output++)
        {
            delivered |= DeliverOutput(v, v.Patches[output], queue);
        }

        v.ProducedTicks++;
        if (delivered)
        {
            v.DeliveredTicks++;
        }
    }

    /// <summary>Mixes the product into the routings of one output; true when a playing destination took it.</summary>
    static bool DeliverOutput(NgsVoice v, NgsPatch?[] patches, ReadOnlySpan<NgsVoice> queue)
    {
        var src = v.Product!;
        int g = v.Rack.System.Granularity;
        bool delivered = false;
        foreach (var p in patches)
        {
            if (p is not { Active: true } || !Contains(queue, p.Dest)) continue;
            delivered = true;
            var dst = p.Dest.Input;
            float m00 = p.Volume[0, 0], m01 = p.Volume[0, 1], m10 = p.Volume[1, 0], m11 = p.Volume[1, 1];
            if (v.Rack.ChannelsPerVoice == 1) { m10 = 0; m11 = 0; }
            if (p.Dest.Rack.ChannelsPerVoice == 1) { m01 = 0; m11 = 0; }
            var s = src.AsSpan(0, g * 2);
            var d = dst.AsSpan(0, g * 2);
            for (int k = 0; k < s.Length; k += 2)
            {
                float l = s[k], r = s[k + 1];
                float a = d[k] + l * m00 + r * m10, b = d[k + 1] + l * m01 + r * m11;
                d[k] = a < -1f ? -1f : a > 1f ? 1f : a; // Math.Clamp, inline (a call per sample under Mono's AOT)
                d[k + 1] = b < -1f ? -1f : b > 1f ? 1f : b;
            }
        }

        return delivered;
    }

    bool Process(NgsVoice v, NgsModuleData m)
    {
        int g = v.Rack.System.Granularity;
        switch (m.Kind)
        {
            case NgsModuleKind.InputMixer:
                v.Product = v.Input;
                return false;
            case NgsModuleKind.Output:
            {
                // one typed view, no slice per sample (a call each under Mono's AOT)
                var outS = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(m.GuestState.AsSpan());
                var inF = v.Input.AsSpan(0, Math.Min(g * 2, outS.Length));
                for (int i = 0; i < inF.Length; i++)
                {
                    float x = inF[i] * 32768f;
                    outS[i] = (short)(x < -32768f ? -32768f : x > 32767f ? 32767f : x);
                }
                return false;
            }
            case NgsModuleKind.Player:
                return ProcessPlayer(v, m, g);
            case NgsModuleKind.Atrac9:
                return ProcessAtrac9(v, m, g);
            case NgsModuleKind.Envelope:
                return ProcessEnvelope(v, m, g);
            default:
                return false; // effects are passthrough for now
        }
    }

    float[] Emit(NgsModuleData m, int g)
    {
        var st = m.Source!;
        // reused per module: the mixer consumes Product before the next tick
        var outBuf = m.EmitBuf is { } eb && eb.Length == g * 2 ? eb : m.EmitBuf = new float[g * 2];
        Array.Clear(outBuf);
        int avail = Math.Min(st.Available, g);
        // one block copy (the List indexer was a call per sample under Mono's AOT)
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(st.Pcm).Slice(st.PcmRead * 2, avail * 2).CopyTo(outBuf);
        st.PcmRead += avail;
        return outBuf;
    }

    // ---- player (PCM16 / HEVAG)

    unsafe bool ProcessPlayer(NgsVoice v, NgsModuleData m, int g)
    {
        var st = m.Source!;
        var pl = PlayerLayout(m);
        int channels = m.ParamI8(pl.Channels);
        if (channels <= 0) channels = 2;
        bool adpcm = m.ParamI8(pl.Type) != 0;
        float freq = m.ParamF(pl.Freq), scalar = m.ParamF(pl.Freq + 4);
        if (!(freq > 0 && freq <= 192000)) freq = v.Rack.System.SampleRate;
        if (!(scalar > 0 && scalar <= 10)) scalar = 1;
        double ratio = freq * scalar / v.Rack.System.SampleRate;
        bool finished = false;
        st.Compact();
        int guard = 0;
        while (st.Available < g && guard++ < 64)
        {
            int cur = GetState(m, 4);
            if (cur < 0 || cur >= 4) { finished = true; break; }
            int bp = 8 + cur * pl.Stride;
            uint buf = m.Param32(bp);
            int bytes = (int)m.Param32(bp + 4);
            if (buf == 0 || bytes == 0)
            {
                // an empty buffer is skipped silently when it chains to a valid one (Vita3K's player): FMOD's NGS
                // streams start on a 0-byte buffer 0 whose next is the looping stream ring
                int nx = m.ParamI16(bp + 10);
                if (ValidPlayerBuffer(m, pl, nx))
                {
                    SetState(m, 4, nx);
                    SetState(m, 0, 0);
                    st.LoopCount = 0;
                    continue;
                }
                finished = true;
                break;
            }
            int pos = GetState(m, 0);
            if (pos >= bytes)
            {
                SetState(m, 0, 0);
                st.LoopCount++;
                int loops = m.ParamI16(bp + 8);
                if (loops != -1 && st.LoopCount > loops)
                {
                    int next = m.ParamI16(bp + 10);
                    st.LoopCount = 0;
                    SetChainedBuffer(m, next);
                    if (!ValidPlayerBuffer(m, pl, next))
                    {
                        InvokeCallback(v, m.Callback, m.UserData, 0x5CE6, PLAYER_END_OF_DATA, 0, 0);
                        finished = true;
                        break;
                    }
                    InvokeCallback(v, m.Callback, m.UserData, 0x5CE6, PLAYER_SWAPPED, cur, m.Param32(8 + next * pl.Stride));
                }
                else InvokeCallback(v, m.Callback, m.UserData, 0x5CE6, PLAYER_LOOPED, st.LoopCount, buf);
                continue;
            }
            int needFrames = (int)Math.Ceiling((g - st.Available) * ratio) + 16;
            int decodedLen;
            int consumed;
            if (adpcm)
            {
                int frameBytes = 16 * channels;
                if (st.StagingLen > 0 || bytes - pos < frameBytes)
                {
                    // the stream is one byte sequence across the buffers: a frame can start at the end of one buffer
                    // and finish at the start of the next (Wwise's streamed HEVAG skips the file header in the first
                    // buffer, so every later boundary cuts a frame). Dropping the tail misaligned all later frames
                    // into noise (Batman: Arkham Origins Blackgate's music); keep it and complete it (Vita3K).
                    if (st.Staging.Length < frameBytes) Array.Resize(ref st.Staging, frameBytes);
                    consumed = Math.Min(frameBytes - st.StagingLen, bytes - pos);
                    RecordInput(v, AudioInputCodec.Hevag, buf, pos, bytes, consumed);
                    GuestMemory.Span(buf + (uint)pos, consumed).CopyTo(st.Staging.AsSpan(st.StagingLen));
                    st.StagingLen += consumed;
                    decodedLen = 0;
                    if (st.StagingLen == frameBytes)
                    {
                        st.StagingLen = 0;
                        fixed (byte* frame = st.Staging) decodedLen = DecodeHevag(frame, frameBytes, channels, st);
                    }
                }
                else
                {
                    int frames = Math.Max(1, (needFrames + 27) / 28);
                    consumed = Math.Min(frames * frameBytes, bytes - pos);
                    consumed -= consumed % frameBytes;
                    RecordInput(v, AudioInputCodec.Hevag, buf, pos, bytes, consumed);
                    decodedLen = DecodeHevag(GuestMemory.Ptr(buf + (uint)pos), consumed, channels, st);
                }
            }
            else
            {
                consumed = Math.Min(needFrames * channels * 2, bytes - pos);
                consumed -= consumed % (channels * 2);
                if (consumed <= 0) { SetState(m, 0, bytes); continue; }
                RecordInput(v, AudioInputCodec.Pcm16, buf, pos, bytes, consumed);
                var src = GuestMemory.Span<short>(buf + (uint)pos, consumed / 2);
                int n = consumed / 2 / channels;
                var decoded = st.DecodeBuffer(n * 2);
                decodedLen = n * 2;
                for (int i = 0; i < n; i++)
                {
                    float l = src[i * channels] / 32768f;
                    decoded[i * 2] = l;
                    decoded[i * 2 + 1] = channels > 1 ? src[i * channels + 1] / 32768f : l;
                }
            }
            st.Push(st.DecodeBuf.AsSpan(0, decodedLen), ratio);
            SetState(m, 0, pos + consumed);
            SetState(m, 12, GetState(m, 12) + consumed);
            SetState(m, 20, GetState(m, 20) + consumed);
        }
        int produced = Math.Min(st.Available, g);
        v.Product = Emit(m, g);
        SetState(m, 8, GetState(m, 8) + produced * channels);
        SetState(m, 16, GetState(m, 16) + produced * channels);
        return finished;
    }

    /// <summary>Gravar tudo: the voice is about to read <paramref name="consumed"/> bytes at <paramref name="pos"/> of
    /// its buffer <paramref name="buf"/> (<paramref name="bytes"/> long). A recording keeps them (hash, bytes within
    /// the files limit); a re-run puts the recording's back first or counts the difference. Off (one read) without a
    /// capture.</summary>
    static void RecordInput(NgsVoice v, uint codec, uint buf, int pos, int bytes, int consumed)
    {
        IAudioInputHook? inputs = CaptureHooks.AudioInputs;
        if (inputs == null || consumed <= 0)
        {
            return;
        }

        inputs.Decoding(AudioInputSource.NgsVoice, v.Handle, codec, GuestMemory.Span(buf + (uint)pos, bytes - pos));
        inputs.Decoded(AudioInputSource.NgsVoice, v.Handle, codec, GuestMemory.Span(buf + (uint)pos, consumed));
    }

    static bool ValidPlayerBuffer(NgsModuleData m, PlayerParamLayout pl, int index) =>
        index is >= 0 and < 4 && m.Param32(8 + index * pl.Stride) != 0 && m.Param32(8 + index * pl.Stride + 4) != 0;

    /// <summary>Decodes into the source state's reusable buffer; returns the number of floats written.</summary>
    static unsafe int DecodeHevag(byte* input, int size, int channels, NgsSourceState st)
    {
        int framesPerChannel = size / 16 / channels;
        int outLen = framesPerChannel * 28 * 2;
        var outBuf = st.DecodeBuffer(outLen);
        int ch = 0, block = 0;
        // one view of the input (each GuestMemory.Read resolves the thread's address space) and the coefficient row
        // per frame (2-D array reads are calls under Mono's AOT): the HEVAG decode was the busiest NGS work on a phone
        var coefs = HevagTables.Coefs;
        for (int f = 0; f < size / 16; f++)
        {
            byte* fr = input + f * 16;
            byte b0 = fr[0], b1 = fr[1];
            int coef = ((b0 >> 4) & 0xF) | (b1 & 0xF0);
            int shift = b0 & 0xF;
            int flag = b1 & 0xF;
            if (coef > 127) coef = 0;
            shift = 20 - shift;
            int h1 = st.AdpcmHist[ch, 0], h2 = st.AdpcmHist[ch, 1], h3 = st.AdpcmHist[ch, 2], h4 = st.AdpcmHist[ch, 3];
            int k0 = coefs[coef, 0], k1 = coefs[coef, 1], k2 = coefs[coef, 2], k3 = coefs[coef, 3];
            for (int j = 0; j < 28; j++)
            {
                int sample = 0;
                if (flag < 7)
                {
                    byte nib = fr[2 + j / 2];
                    sample = HevagTables.Nibbles[(j & 1) != 0 ? nib >> 4 : nib & 0xF] << shift;
                    sample += (h1 * k0 + h2 * k1 + h3 * k2 + h4 * k3) >> 5;
                    sample >>= 8;
                }
                float fs = Math.Clamp(sample, -32768, 32767) / 32768f;
                int o = (block * 28 + j) * 2;
                if (channels == 1) { outBuf[o] = fs; outBuf[o + 1] = fs; }
                else if (ch < 2) outBuf[o + ch] = fs;
                h4 = h3; h3 = h2; h2 = h1; h1 = sample;
            }
            st.AdpcmHist[ch, 0] = h1; st.AdpcmHist[ch, 1] = h2; st.AdpcmHist[ch, 2] = h3; st.AdpcmHist[ch, 3] = h4;
            ch++;
            if (ch == channels) { ch = 0; block++; }
        }
        return outLen;
    }

    // ---- ATRAC9

    bool ProcessAtrac9(NgsVoice v, NgsModuleData m, int g)
    {
        var st = m.Source!;
        float freq = m.ParamF(72), scalar = m.ParamF(76);
        if (!(freq > 0 && freq <= 192000)) freq = v.Rack.System.SampleRate;
        if (!(scalar > 0 && scalar <= 10)) scalar = 1;
        double ratio = freq * scalar / v.Rack.System.SampleRate;
        uint config = m.Param32(92);
        int cur0 = GetState(m, 4);
        if (cur0 < 0 || cur0 >= 4 || m.Param32(8 + cur0 * 16) == 0) { v.Product = Emit(m, g); return true; }

        if (st.At9 == null || st.At9Config != config)
        {
            try
            {
                st.At9 = new global::VitaSharp.Core.Hle.Audio.Atrac9.Atrac9Decoder();
                st.At9.Initialize(BitConverter.GetBytes(config));
                st.At9Config = config;
                st.At9Out = new short[st.At9.Config.ChannelCount][];
                for (int c = 0; c < st.At9Out.Length; c++) st.At9Out[c] = new short[st.At9.Config.SuperframeSamples];
                st.Staging = new byte[st.At9.Config.SuperframeBytes];
                st.StagingLen = 0;
            }
            catch (Exception e)
            {
                Log.WarnOnce($"at9cfg{config}", $"NGS ATRAC9: bad config 0x{config:X8}: {e.GetBaseException()}");
                v.Product = Emit(m, g);
                return true;
            }
        }
        var cfg = st.At9.Config;
        int sfBytes = cfg.SuperframeBytes, sfSamples = cfg.SuperframeSamples;
        bool finished = false;
        st.Compact();
        if (Trace && m.ParamI16(8 + cur0 * 16 + 8) == -1) TraceRingWrites(v, m, m.Param32(8 + cur0 * 16), (int)m.Param32(8 + cur0 * 16 + 4), sfBytes);
        int guard = 0;
        while (st.Available < g && guard++ < 64)
        {
            int cur = GetState(m, 4);
            if (cur < 0 || cur >= 4) { finished = true; break; }
            int bp = 8 + cur * 16;
            uint buf = m.Param32(bp);
            int bytes = (int)m.Param32(bp + 4);
            if (buf == 0 || bytes == 0) { finished = true; break; }
            int pos = GetState(m, 0);
            if (pos >= bytes)
            {
                SetState(m, 0, 0);
                st.LoopCount++;
                int loops = m.ParamI16(bp + 8);
                if (loops != -1 && st.LoopCount > loops)
                {
                    int next = m.ParamI16(bp + 10);
                    st.LoopCount = 0;
                    SetChainedBuffer(m, next);
                    st.RingLaps.Reset();
                    if (next < 0 || next >= 4 || m.Param32(8 + next * 16) == 0 || m.Param32(8 + next * 16 + 4) == 0)
                    {
                        InvokeCallback(v, m.Callback, m.UserData, 0x5CAA, AT9_END_OF_DATA, 0, 0);
                        finished = true;
                        break;
                    }
                    InvokeCallback(v, m.Callback, m.UserData, 0x5CAA, AT9_SWAPPED, cur, m.Param32(8 + next * 16));
                }
                else
                {
                    if (Trace) Log.Info($"[ngs] voice 0x{v.Handle:X8} t{v.FrameCount} lap {st.LoopCount} ring hashes {RingHashes(buf, bytes)}");
                    if (loops != -1 || !st.RingLaps.MayBeStuck || bytes <= 0)
                    {
                        st.RingLaps.SkipLap();
                    }
                    else if (st.RingLaps.Lap(System.IO.Hashing.XxHash32.HashToUInt32(GuestMemory.ReadSpan(buf, bytes))))
                    {
                        Interlocked.Increment(ref s_stuckRings);
                        Log.Warn($"[ngs] voice 0x{v.Handle:X8} may be stuck on its ring 0x{buf:X8}: a second lap over the same {bytes} bytes, {st.RingLaps.LastBad} of {st.RingLaps.LastGood + st.RingLaps.LastBad} superframes invalid, {GetState(m, 20)} bytes in all, the first invalid at {st.RingLaps.FirstBad:HH:mm:ss.fff}. {Kernel.Scheduler.CoreLossesAround(st.RingLaps.FirstBad)}");
                    }
                    InvokeCallback(v, m.Callback, m.UserData, 0x5CAA, AT9_LOOPED, st.LoopCount, buf);
                }
                continue;
            }
            // skip a RIFF header if the game hands us a whole .at9 file
            if (pos == 0 && bytes > 12 && GuestMemory.R32(buf) == 0x46464952 && GuestMemory.R32(buf + 8) == 0x45564157)
            {
                uint p = buf + 12;
                while (p + 8 <= buf + (uint)bytes && GuestMemory.R32(p) != 0x61746164) p += 8 + GuestMemory.R32(p + 4);
                SetState(m, 0, (int)(p + 8 - buf));
                continue;
            }
            int take = Math.Min(sfBytes - st.StagingLen, bytes - pos);
            RecordInput(v, AudioInputCodec.Atrac9, buf, pos, bytes, take);
            GuestMemory.Span(buf + (uint)pos, take).CopyTo(st.Staging.AsSpan(st.StagingLen));
            st.StagingLen += take;
            SetState(m, 0, pos + take);
            if (st.StagingLen < sfBytes) continue;
            st.StagingLen = 0;

            int start = 0, count = sfSamples;
            int sampleIndex = pos / sfBytes * sfSamples;
            int discardStart = m.ParamI16(bp + 12), discardEnd = m.ParamI16(bp + 14);
            if (discardStart > sampleIndex) { int skip = Math.Min(sfSamples, discardStart - sampleIndex); start += skip; count -= skip; }
            int samplesLeftAfter = Math.Max(0, (bytes - pos) / sfBytes - 1) * sfSamples;
            if (discardEnd > samplesLeftAfter) count -= Math.Min(count, discardEnd - samplesLeftAfter);
            // a superframe that does not decode plays as a superframe of silence and counts as consumed (bytes and
            // samples). FIFA 13 pads the end of each streamed commentary clip in its ring with zero superframes and
            // kills the voice once the consumed bytes reach the clip's size, padding included: the padding is the time
            // the game needs to notice. Skipped at once, the voice ran past it into the previous lap's data before the
            // kill, and without counting its bytes it played that stale data for a whole lap (the commentary repeated
            // what it had just said). VITASHARP_AT9_ERROR_SILENCE=0 skips it instead (no samples, bytes counted; A/B)
            bool decoded = true;
            DumpSuperframe(v, config, st.Staging);
            if (Trace && take == sfBytes) TraceStale(m, buf, pos / sfBytes, st.Staging);
            long ta = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                st.At9.Decode(st.Staging, st.At9Out!);
            }
            catch (Exception e)
            {
                if (Trace) Log.Info($"[ngs] voice 0x{v.Handle:X8} ATRAC9 decode error at {pos} of 0x{buf:X8}: {e.Message} frame {Convert.ToHexString(st.Staging)}");
                InvokeCallback(v, m.Callback, m.UserData, 0x5CAA, AT9_DECODE_ERROR, GetState(m, 0), buf);
                decoded = false;
                st.RingLaps.NoteBad(DateTime.Now);
                if (!At9ErrorSilence)
                {
                    SetState(m, 12, GetState(m, 12) + sfBytes);
                    SetState(m, 20, GetState(m, 20) + sfBytes);
                    continue;
                }
            }
            if (decoded)
            {
                st.RingLaps.Good++;
            }

            Interlocked.Add(ref s_at9DecodeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - ta);
            Interlocked.Increment(ref s_at9Superframes);
            var pcm = st.DecodeBuffer(Math.Max(count, 0) * 2); // reused scratch: one superframe per call (zeroed)
            for (int i = 0; decoded && i < count; i++)
            {
                float l = st.At9Out![0][start + i] / 32768f;
                pcm[i * 2] = l;
                pcm[i * 2 + 1] = st.At9Out.Length > 1 ? st.At9Out[1][start + i] / 32768f : l;
            }
            st.Push(pcm.AsSpan(0, Math.Max(count, 0) * 2), ratio);
            SetState(m, 12, GetState(m, 12) + sfBytes);
            SetState(m, 20, GetState(m, 20) + sfBytes);
        }
        // samples generated count what this tick hands on (like the player module), not what was decoded ahead: a
        // 1024-sample superframe decoded every other 512-sample tick left the counter still on alternate ticks, and
        // Crazy Market's SndStream read the zero progress as its stream's position going back to 0
        // (sndsi_UpdateVoicePositionOfStream: locationDelta < 0, thousands of warnings)
        int produced = Math.Min(st.Available, g), ch = Math.Max(1, (int)m.ParamI8(88));
        v.Product = Emit(m, g);
        SetState(m, 8, GetState(m, 8) + produced * ch);
        SetState(m, 16, GetState(m, 16) + produced * ch);
        return finished;
    }

    // =================================================================== misc

    [Hle]
    int sceNgsAT9GetSectionDetails(uint samplesStart, uint numSamples, uint config, uint info)
    {
        if (info == 0) return INVALID_ARG;
        if ((config & 0xFF) != 0xFE) return ERROR;
        uint srIndex = (config >> 12) & 0xF;
        uint frameBytes = ((((config >> 16) & 0xFF) << 3) | ((config >> 29) & 7)) + 1;
        int spf = srIndex switch { 1 => 64, 4 => 128, 7 => 256, _ => 0 };
        if (spf == 0) return ERROR;
        bool super = ((config >> 27) & 3) != 0;
        if ((samplesStart & 0x80000000) != 0)
        {
            samplesStart &= 0x7FFFFFFF;
            samplesStart = samplesStart > spf ? samplesStart - (uint)spf : 0;
        }
        GuestMemory.W32(info + 12, super ? 1u : 0u);
        if (super)
        {
            int sfb = (int)frameBytes * 4, sfs = spf * 4;
            int s0 = (int)samplesStart + spf;
            int sfOff = s0 / sfs;
            int startByte = sfOff * sfb, startSkip = s0 - sfOff * sfs;
            int total = (s0 + (int)numSamples + sfs - 1) / sfs;
            int numBytes = (total - sfOff) * sfb;
            int endSkip = total * sfs - (s0 + (int)numSamples);
            if (startSkip < spf && sfOff > 0) { startByte -= sfb; startSkip += sfs; numBytes += sfb; }
            GuestMemory.W32(info, (uint)startByte);
            GuestMemory.W32(info + 4, (uint)numBytes);
            GuestMemory.Write(info + 8, (short)startSkip);
            GuestMemory.Write(info + 10, (short)endSkip);
        }
        else
        {
            int fOff = (int)samplesStart / spf;
            int startSkip = ((int)samplesStart + spf) - fOff * spf;
            int total = (startSkip + (int)numSamples + spf - 1) / spf;
            GuestMemory.W32(info, (uint)(fOff * frameBytes));
            GuestMemory.W32(info + 4, (uint)(total * frameBytes));
            GuestMemory.Write(info + 8, (short)startSkip);
            GuestMemory.Write(info + 10, (short)(total * spf - (startSkip + (int)numSamples)));
        }
        return OK;
    }

    [Hle("sceNgsModuleGetNumPresetsInternal")]
    [Hle] int sceNgsModuleGetNumPresets(uint system, uint module, Ptr<uint> num) { num.TrySet(0); return OK; }
    [Hle("sceNgsModuleGetPresetInternal")]
    [Hle] int sceNgsModuleGetPreset(uint system, uint module, uint index, uint buf) => ERROR;
}
