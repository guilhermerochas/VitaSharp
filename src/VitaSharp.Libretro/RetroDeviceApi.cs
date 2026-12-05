using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

// The part of libretro.h (see RetroApi.cs) about the frontend's devices other than its pad and screen.

/// <summary>libretro.h's constants of the pointer, the mouse, the sensors, the microphone and the core's options.</summary>
internal static class RetroDeviceApi
{
    private const uint Experimental = 0x10000; // RETRO_ENVIRONMENT_EXPERIMENTAL

    // RETRO_ENVIRONMENT_*
    public const uint EnvironmentSetInputDescriptors = 11;
    public const uint EnvironmentSetKeyboardCallback = 12;
    public const uint EnvironmentGetVariable = 15;
    public const uint EnvironmentSetVariables = 16;
    public const uint EnvironmentGetVariableUpdate = 17;
    public const uint EnvironmentSetVariable = 70;
    public const uint EnvironmentGetRumbleInterface = 23;
    public const uint EnvironmentSetControllerInfo = 35;
    public const uint EnvironmentGetSensorInterface = 25 | Experimental;
    public const uint EnvironmentGetMicrophoneInterface = 75 | Experimental;

    // RETRO_DEVICE_*
    public const uint DeviceNone = 0;
    public const uint DeviceMouse = 2;
    public const uint DevicePointer = 6;

    // RETRO_DEVICE_ID_POINTER_*
    public const uint PointerX = 0;
    public const uint PointerY = 1;
    public const uint PointerPressed = 2;
    public const uint PointerCount = 3;
    public const uint PointerIsOffscreen = 15;

    // RETRO_DEVICE_ID_MOUSE_*
    public const uint MouseX = 0;
    public const uint MouseY = 1;
    public const uint MouseLeft = 2;
    public const uint MouseRight = 3;
    public const uint MouseWheelUp = 4;
    public const uint MouseWheelDown = 5;
    public const uint MouseMiddle = 6;

    // enum retro_rumble_effect
    public const int RumbleStrong = 0;
    public const int RumbleWeak = 1;

    // enum retro_sensor_action
    public const int AccelerometerEnable = 0;
    public const int AccelerometerDisable = 1;
    public const int GyroscopeEnable = 2;
    public const int GyroscopeDisable = 3;

    // RETRO_SENSOR_*_X; Y and Z follow
    public const uint AccelerometerX = 0;
    public const uint GyroscopeX = 3;

    /// <summary>RETRO_MICROPHONE_INTERFACE_VERSION.</summary>
    public const uint MicrophoneVersion = 1;
}

/// <summary>struct retro_variable.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroVariable
{
    public byte* Key;
    public byte* Value;
}

/// <summary>struct retro_input_descriptor.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroInputDescriptor
{
    public uint Port;
    public uint Device;
    public uint Index;
    public uint Id;
    public byte* Description;
}

/// <summary>struct retro_controller_description.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroControllerDescription
{
    public byte* Name;
    public uint Id;
}

/// <summary>struct retro_controller_info.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroControllerInfo
{
    public RetroControllerDescription* Types;
    public uint TypeCount;
}

/// <summary>struct retro_sensor_interface.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroSensorInterface
{
    public delegate* unmanaged[Cdecl]<uint, int, uint, byte> SetState;
    public delegate* unmanaged[Cdecl]<uint, uint, float> GetInput;
}

/// <summary>struct retro_microphone_interface.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroMicrophoneInterface
{
    public uint Version;
    public delegate* unmanaged[Cdecl]<uint*, void*> Open; // retro_microphone_params_t is its rate
    public delegate* unmanaged[Cdecl]<void*, void> Close;
    public delegate* unmanaged[Cdecl]<void*, uint*, byte> GetParameters;
    public delegate* unmanaged[Cdecl]<void*, byte, byte> SetState;
    public delegate* unmanaged[Cdecl]<void*, byte> GetState;
    public delegate* unmanaged[Cdecl]<void*, short*, nuint, int> Read;
}
