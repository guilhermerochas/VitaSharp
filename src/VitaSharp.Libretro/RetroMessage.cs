using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

/// <summary>Messages of the core on the frontend's screen. Only for the frontend's thread.</summary>
internal static unsafe class RetroMessage
{
    // RETRO_ENVIRONMENT_*
    public const uint EnvironmentSetMessage = 6;
    public const uint EnvironmentSetMessageExt = 60;

    /// <summary>How long a warning stays.</summary>
    public const uint WarningMilliseconds = 10_000;

    private const int LevelInfo = 1, LevelWarn = 2; // RETRO_LOG_*
    private const int TargetScreen = 1; // RETRO_MESSAGE_TARGET_OSD: the log has its own lines
    private const int TypeNotification = 0, TypeProgress = 3; // RETRO_MESSAGE_TYPE_*

    /// <summary>Something the player has to read.</summary>
    public static void Warn(string text)
    {
        Show(text, new RetroMessageExt
        {
            Duration = WarningMilliseconds,
            Priority = 3,
            Level = LevelWarn,
            Target = TargetScreen,
            Type = TypeNotification,
            Progress = -1,
        });
    }

    /// <summary>Something the player is told: what the capture does, and where it was saved.</summary>
    public static void Info(string text)
    {
        Show(text, new RetroMessageExt
        {
            Duration = WarningMilliseconds,
            Priority = 2,
            Level = LevelInfo,
            Target = TargetScreen,
            Type = TypeNotification,
            Progress = -1,
        });
    }

    /// <summary>How far an installation is; the next call replaces it.</summary>
    public static void Progress(string text, int percent)
    {
        Show(text, new RetroMessageExt
        {
            Duration = 2_000,
            Priority = 2,
            Level = LevelInfo,
            Target = TargetScreen,
            Type = TypeProgress,
            Progress = (sbyte)percent,
        });
    }

    private static void Show(string text, RetroMessageExt message)
    {
        if (RetroCore.Environment == null)
        {
            return;
        }

        // the frontend copies the text
        message.Text = (byte*)Marshal.StringToCoTaskMemUTF8(text);
        if (RetroCore.Environment(EnvironmentSetMessageExt, &message) == 0)
        {
            var simple = new RetroMessageSimple { Text = message.Text, Frames = message.Duration * 60 / 1000 };
            RetroCore.Environment(EnvironmentSetMessage, &simple);
        }

        Marshal.FreeCoTaskMem((nint)message.Text);
    }
}

/// <summary>struct retro_message_ext.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroMessageExt
{
    public byte* Text;
    public uint Duration;
    public uint Priority;
    public int Level;
    public int Target;
    public int Type;
    public sbyte Progress;
}

/// <summary>struct retro_message.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroMessageSimple
{
    public byte* Text;
    public uint Frames;
}
