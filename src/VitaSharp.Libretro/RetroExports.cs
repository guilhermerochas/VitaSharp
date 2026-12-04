using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

/// <summary>
/// Every function of libretro.h, exported with its C name by the Native AOT build. They only translate the C types: the
/// work is <see cref="RetroCore"/>'s. What the core does not do yet answers as the API defines for "not supported"
/// (docs/notes/libretro.md has the list).
/// </summary>
internal static unsafe class RetroExports
{
    private const byte False = 0;

    [UnmanagedCallersOnly(EntryPoint = "retro_api_version", CallConvs = [typeof(CallConvCdecl)])]
    public static uint ApiVersion()
    {
        return RetroApi.Version;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_set_environment", CallConvs = [typeof(CallConvCdecl)])]
    public static void SetEnvironment(delegate* unmanaged[Cdecl]<uint, void*, byte> callback)
    {
        RetroCore.Environment = callback;
        GameSearch.Declare();
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_set_video_refresh", CallConvs = [typeof(CallConvCdecl)])]
    public static void SetVideoRefresh(delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void> callback)
    {
        RetroCore.VideoRefresh = callback;
    }

    /// <summary>The core sends its sound in batches, never sample by sample.</summary>
    [UnmanagedCallersOnly(EntryPoint = "retro_set_audio_sample", CallConvs = [typeof(CallConvCdecl)])]
    public static void SetAudioSample(delegate* unmanaged[Cdecl]<short, short, void> callback)
    {
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_set_audio_sample_batch", CallConvs = [typeof(CallConvCdecl)])]
    public static void SetAudioSampleBatch(delegate* unmanaged[Cdecl]<short*, nuint, nuint> callback)
    {
        RetroCore.AudioSampleBatch = callback;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_set_input_poll", CallConvs = [typeof(CallConvCdecl)])]
    public static void SetInputPoll(delegate* unmanaged[Cdecl]<void> callback)
    {
        RetroCore.InputPoll = callback;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_set_input_state", CallConvs = [typeof(CallConvCdecl)])]
    public static void SetInputState(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> callback)
    {
        RetroCore.InputState = callback;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_init", CallConvs = [typeof(CallConvCdecl)])]
    public static void Init()
    {
        RetroCore.Init();
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_deinit", CallConvs = [typeof(CallConvCdecl)])]
    public static void Deinit()
    {
        RetroCore.Deinit();
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_get_system_info", CallConvs = [typeof(CallConvCdecl)])]
    public static void GetSystemInfo(RetroSystemInfo* info)
    {
        *info = RetroCore.SystemInfo;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_get_system_av_info", CallConvs = [typeof(CallConvCdecl)])]
    public static void GetSystemAvInfo(RetroSystemAvInfo* info)
    {
        *info = RetroCore.AvInfo;
    }

    /// <summary>The Vita has its own pad in port 0 whatever the frontend plugs there.</summary>
    [UnmanagedCallersOnly(EntryPoint = "retro_set_controller_port_device", CallConvs = [typeof(CallConvCdecl)])]
    public static void SetControllerPortDevice(uint port, uint device)
    {
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_reset", CallConvs = [typeof(CallConvCdecl)])]
    public static void Reset()
    {
        RetroCore.Reset();
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_run", CallConvs = [typeof(CallConvCdecl)])]
    public static void Run()
    {
        RetroCore.Run();
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_serialize_size", CallConvs = [typeof(CallConvCdecl)])]
    public static nuint SerializeSize()
    {
        return RetroCore.StateSize;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_serialize", CallConvs = [typeof(CallConvCdecl)])]
    public static byte Serialize(void* data, nuint length)
    {
        return RetroCore.SaveState(data, length) ? (byte)1 : False;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_unserialize", CallConvs = [typeof(CallConvCdecl)])]
    public static byte Unserialize(void* data, nuint length)
    {
        return RetroCore.LoadState(data, length) ? (byte)1 : False;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_cheat_reset", CallConvs = [typeof(CallConvCdecl)])]
    public static void CheatReset()
    {
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_cheat_set", CallConvs = [typeof(CallConvCdecl)])]
    public static void CheatSet(uint index, byte enabled, byte* code)
    {
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_load_game", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LoadGame(RetroGameInfo* game)
    {
        string? path = game == null ? null : Marshal.PtrToStringUTF8((nint)game->Path);
        return RetroCore.LoadGame(path) ? (byte)1 : False;
    }

    /// <summary>False: the core declares no subsystem.</summary>
    [UnmanagedCallersOnly(EntryPoint = "retro_load_game_special", CallConvs = [typeof(CallConvCdecl)])]
    public static byte LoadGameSpecial(uint gameType, RetroGameInfo* info, nuint count)
    {
        return False;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_unload_game", CallConvs = [typeof(CallConvCdecl)])]
    public static void UnloadGame()
    {
        RetroCore.UnloadGame();
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_get_region", CallConvs = [typeof(CallConvCdecl)])]
    public static uint GetRegion()
    {
        return RetroApi.RegionNtsc;
    }

    /// <summary>Null: no memory is handed out (the Vita's saves are files).</summary>
    [UnmanagedCallersOnly(EntryPoint = "retro_get_memory_data", CallConvs = [typeof(CallConvCdecl)])]
    public static void* GetMemoryData(uint id)
    {
        return null;
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_get_memory_size", CallConvs = [typeof(CallConvCdecl)])]
    public static nuint GetMemorySize(uint id)
    {
        return 0;
    }
}
