using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

// The part of the libretro API the core uses, written from libretro.h (version 1, Copyright (C) 2010-2024 The RetroArch
// team, MIT license: https://github.com/libretro/libretro-common/blob/master/include/libretro.h). A C bool is a byte
// here and a size_t a nuint.

/// <summary>libretro.h's constants.</summary>
internal static class RetroApi
{
    /// <summary>RETRO_API_VERSION.</summary>
    public const uint Version = 1;

    /// <summary>RETRO_REGION_NTSC: the 60 Hz region (the Vita has one refresh rate everywhere).</summary>
    public const uint RegionNtsc = 0;

    /// <summary>RETRO_PIXEL_FORMAT_XRGB8888.</summary>
    public const int PixelFormatXrgb8888 = 1;

    // RETRO_ENVIRONMENT_*
    public const uint EnvironmentGetCanDupe = 3;
    public const uint EnvironmentShutdown = 7;
    public const uint EnvironmentGetSystemDirectory = 9;
    public const uint EnvironmentSetPixelFormat = 10;
    public const uint EnvironmentGetLibretroPath = 19;
    public const uint EnvironmentGetLogInterface = 27;
    public const uint EnvironmentSetSystemAvInfo = 32;
    public const uint EnvironmentSetGeometry = 37;
    public const uint EnvironmentGetThrottleState = 71 | 0x10000; // RETRO_ENVIRONMENT_EXPERIMENTAL

    /// <summary>RETRO_THROTTLE_FAST_FORWARD.</summary>
    public const uint ThrottleFastForward = 2;

    // RETRO_DEVICE_*
    public const uint DeviceJoypad = 1;
    public const uint DeviceAnalog = 5;

    // RETRO_DEVICE_INDEX_ANALOG_* and RETRO_DEVICE_ID_ANALOG_*
    public const uint AnalogLeft = 0;
    public const uint AnalogRight = 1;
    public const uint AnalogButton = 2; // its ids are the RetroPad's buttons
    public const uint AnalogX = 0;
    public const uint AnalogY = 1;
}

/// <summary>RETRO_DEVICE_ID_JOYPAD_*: the RetroPad, which names its buttons as the Super Nintendo's pad.</summary>
internal enum RetroPadButton : uint
{
    B, Y, Select, Start, Up, Down, Left, Right, A, X, L, R, L2, R2, L3, R3,
}

/// <summary>struct retro_system_info.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroSystemInfo
{
    public byte* LibraryName;
    public byte* LibraryVersion;
    public byte* ValidExtensions;
    public byte NeedFullPath;
    public byte BlockExtract;
}

/// <summary>struct retro_game_geometry.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RetroGameGeometry
{
    public uint BaseWidth;
    public uint BaseHeight;
    public uint MaxWidth;
    public uint MaxHeight;
    public float AspectRatio;
}

/// <summary>struct retro_system_timing.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RetroSystemTiming
{
    public double FramesPerSecond;
    public double SampleRate;
}

/// <summary>struct retro_system_av_info.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RetroSystemAvInfo
{
    public RetroGameGeometry Geometry;
    public RetroSystemTiming Timing;
}

/// <summary>struct retro_throttle_state: how often the frontend wants to call retro_run.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RetroThrottleState
{
    public uint Mode;

    /// <summary>Calls a second; 0 = as many as the core manages.</summary>
    public float Rate;
}

/// <summary>struct retro_game_info.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroGameInfo
{
    public byte* Path;
    public void* Data;
    public nuint Size;
    public byte* Meta;
}
