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
    public const string Touchpad = "vitasharp_touchpad";
    public const string KeyboardMouse = "vitasharp_keyboard_mouse";
    public const string Pointer = "vitasharp_pointer";
    public const string MouseStick = "vitasharp_mouse_stick";
    public const string Capture = "vitasharp_capture";
    public const string PreRoll = "vitasharp_capture_preroll";

    /// <summary>The value that picks the host's default device.</summary>
    private const string Default = "default";

    /// <summary>The computer's microphone, for a frontend that gives none. It is a choice, because RetroArch answers in the same
    /// way when the player turned the microphone off there.</summary>
    public const string ComputerMicrophone = "computer";

    // saved choices are these keys and values
    private static readonly CoreOption[] s_options =
    [
        new(Console, "CoreOptionConsole", "CoreOptionConsoleDetail", true, ("vita", "ConsoleModelVita"), ("pstv", "ConsoleModelPsTv")),
        new(InternalResolution, "InternalResolution", "CoreOptionResolutionDetail", false, ("1x", null), ("2x", null), ("3x", null), ("4x", null)),
        new(CameraFront, "CameraFront", "CoreOptionCameraFrontDetail", true, (Default, "CameraDefault"), ("none", "CameraNone")),
        new(CameraBack, "CameraBack", "CoreOptionCameraBackDetail", true, (Default, "CameraBackDefault"), ("none", "CameraNone")),
        new(Microphone, "Microphone", "CoreOptionMicrophoneDetail", true, (Default, "CoreOptionMicrophoneDefault"),
            (ComputerMicrophone, "CoreOptionMicrophoneComputer"), ("none", "MicrophoneNone"), ("tone", "MicrophoneTone")),
        new(ArCards, "ArCards", "CoreOptionArCardsDetail", false, ("off", "MOff"), ("on", "MOn")),
        new(Location, "Location", "CoreOptionLocationDetail", true, ("none", "LocationOff"), ("system", "CoreOptionLocationSystem")),
        new(Adhoc, "AdhocLan", "CoreOptionAdhocDetail", true, ("off", "MOff"), ("on", "MOn")),
        new(Pointer, "CoreOptionPointer", "CoreOptionPointerDetail", false, ("on", "MOn"), ("off", "MOff")),
        new(Touchpad, "CoreOptionTouchpad", "CoreOptionTouchpadDetail", false, ("on", "MOn"), ("off", "MOff")),
        new(KeyboardMouse, "BluetoothKeyboardMouse", "CoreOptionKeyboardMouseDetail", true, ("off", "MOff"), ("on", "MOn")),
        new(MouseStick, "CsHeaderMouseStick", "CoreOptionMouseStickDetail", false, ("off", "CsOff"), ("right", "CsModeRight"), ("left", "CsModeLeft")),
        new(Capture, "CoreOptionCapture", "CoreOptionCaptureDetail", false, ("off", "MOff"), ("on", "MOn")),
        new(PreRoll, "PreRoll", "CoreOptionPreRollDetail", false, ("off", "MOff"), ("on", "MOn")),
    ];

    private static readonly CoreOptionsMenu s_english = CoreOptionsMenu.InEnglish(s_options);
    private static CoreOptionsMenu? s_portuguese;

    /// <summary>Puts the options in the frontend's menu, in the frontend's language.</summary>
    public static void Declare()
    {
        if (RetroCore.Environment == null)
        {
            return;
        }

        uint language = 0;
        bool isPortuguese = RetroCore.Environment(RetroOptionsApi.EnvironmentGetLanguage, &language) != 0
            && language is RetroOptionsApi.LanguagePortugueseBrazil or RetroOptionsApi.LanguagePortuguesePortugal;
        CoreOptionsMenu.Declare(s_english, isPortuguese ? s_portuguese ??= CoreOptionsMenu.InPortuguese(s_options) : null);
    }

    /// <summary>The player's choice; "" for the default device and where the frontend has no options.</summary>
    public static string Get(string key)
    {
        for (RetroVariable* variable = s_english.Variables; variable->Key != null; variable++)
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

    /// <summary>Changes the player's choice (RETRO_ENVIRONMENT_SET_VARIABLE); false where the frontend cannot.</summary>
    public static bool Set(string key, string value)
    {
        if (RetroCore.Environment == null)
        {
            return false;
        }

        nint keyText = Marshal.StringToCoTaskMemUTF8(key), valueText = Marshal.StringToCoTaskMemUTF8(value);
        try
        {
            var variable = new RetroVariable { Key = (byte*)keyText, Value = (byte*)valueText };
            return RetroCore.Environment(RetroDeviceApi.EnvironmentSetVariable, &variable) != 0;
        }
        finally
        {
            Marshal.FreeCoTaskMem(keyText);
            Marshal.FreeCoTaskMem(valueText);
        }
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
}
