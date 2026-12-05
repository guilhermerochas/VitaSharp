using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

/// <summary>The core's options in the frontend's menu: the desktop's settings of the same services, with the same
/// defaults (the first value).</summary>
internal static unsafe class CoreOptions
{
    public const string Console = "vitasharp_console";
    public const string InternalResolution = "vitasharp_internal_resolution";
    public const string CameraFront = "vitasharp_camera_front";
    public const string CameraBack = "vitasharp_camera_back";
    public const string Microphone = "vitasharp_microphone";
    public const string ArCards = "vitasharp_ar_cards";
    public const string Location = "vitasharp_location";
    public const string Adhoc = "vitasharp_adhoc_lan";
    public const string KeyboardMouse = "vitasharp_keyboard_mouse";
    public const string Pointer = "vitasharp_pointer";
    public const string MouseStick = "vitasharp_mouse_stick";

    /// <summary>The value that picks the host's default device.</summary>
    private const string Default = "default";

    /// <summary>The computer's microphone, for a frontend that gives none. It is a choice, because RetroArch answers in the same
    /// way when the player turned the microphone off there.</summary>
    public const string ComputerMicrophone = "computer";

    // the frontend may keep the pointers: these live as long as the library
    private static readonly RetroVariable* s_variables = Build(
        (Console, "Console (next start); vita|pstv"),
        (InternalResolution, "Internal resolution; 1x|2x|3x|4x"),
        (CameraFront, "Front camera (next start); default|none"),
        (CameraBack, "Rear camera (next start); default|none"),
        (Microphone, "Microphone (next start); default|computer|none|tone"),
        (ArCards, "AR cards in front of the rear camera; off|on"),
        (Location, "Location (next start); none|system"),
        (Adhoc, "Ad hoc mode over the local network (next start); off|on"),
        (Pointer, "Mouse pointer over the picture in full screen; on|off"),
        (KeyboardMouse, "Keyboard and mouse paired with the Vita (next start); off|on"),
        (MouseStick, "Mouse as a stick; off|right|left"));

    /// <summary>Puts the options in the frontend's menu.</summary>
    public static void Declare()
    {
        if (RetroCore.Environment != null)
        {
            RetroCore.Environment(RetroDeviceApi.EnvironmentSetVariables, s_variables);
        }
    }

    /// <summary>The player's choice; "" for the default device and where the frontend has no options.</summary>
    public static string Get(string key)
    {
        for (RetroVariable* variable = s_variables; variable->Key != null; variable++)
        {
            if (Marshal.PtrToStringUTF8((nint)variable->Key) == key && RetroCore.Environment != null)
            {
                var asked = new RetroVariable { Key = variable->Key };
                RetroCore.Environment(RetroDeviceApi.EnvironmentGetVariable, &asked);
                string? value = Marshal.PtrToStringUTF8((nint)asked.Value);
                return value is null or Default ? "" : value;
            }
        }

        return "";
    }

    /// <summary>Whether the player turned an option on.</summary>
    public static bool IsOn(string key) => Get(key) == "on";

    /// <summary>The internal resolution: 1 (the Vita's own) to 4 times it, as on the desktop.</summary>
    public static int ResolutionFactor() => Get(InternalResolution) switch
    {
        "2x" => 2,
        "3x" => 3,
        "4x" => 4,
        _ => 1,
    };

    /// <summary>The player changed an option since the last call.</summary>
    public static bool Changed()
    {
        byte changed = 0;
        return RetroCore.Environment != null
            && RetroCore.Environment(RetroDeviceApi.EnvironmentGetVariableUpdate, &changed) != 0 && changed != 0;
    }

    private static RetroVariable* Build(params (string Key, string Values)[] options)
    {
        var variables = (RetroVariable*)NativeMemory.AllocZeroed((nuint)options.Length + 1, (nuint)sizeof(RetroVariable));
        for (int i = 0; i < options.Length; i++)
        {
            variables[i].Key = (byte*)Marshal.StringToCoTaskMemUTF8(options[i].Key);
            variables[i].Value = (byte*)Marshal.StringToCoTaskMemUTF8(options[i].Values);
        }

        return variables;
    }
}
