using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Io;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The two functions SceAppMgr 3.74 registers in the system root (0x81009fac, read in the module, study only): the
// information of one application (sysroot +0x3E8, 0x81009f00) and the system's state (+0x3EC, 0x81009d44). Their callers
// (SceCoredump's APP_LIST_INFO and DEVICE_INFO) reach them by SceSysrootForKernel 6D111FA7 and 2A03DFA1.
public sealed partial class AppMgrShell
{
    internal const int ApplicationInfoSize = 0x144, SystemStateSize = 0xF8, SystemStateSlots = 0x10;

    const uint ApplicationInfoLaunchFlags = 0x170000;

    /// <summary>The applications with an entry in SceAppMgr, in the order they were made (the shell's included).</summary>
    private static List<Emulator> ApplicationEntries(Emulator emulator) =>
        emulator.Vita.Processes.Where(p => !p.IsKernelProcess && !p.WithoutAppMgrEntry).ToList();

    /// <summary>
    /// An application's information: +0 its id, +4 the id the shell keeps for it (its status +0x44), +8 the pid, +0xC 0 (its
    /// status +0), +0x10 the budget made for it alone (-1: none), +0x14 its name (0x20 bytes), +0x34 its launch flags
    /// 0x170000, +0x38 bits 0-2 of the flags of its status (+0x74), +0x3C and +0x40 what its own budget takes (0), +0x44 the
    /// executable's path (0xFF bytes). Null without such an application.
    /// </summary>
    internal static byte[]? ApplicationInfo(Emulator emulator, int appId)
    {
        if (ApplicationEntries(emulator).Find(p => p.AppId == appId) is not { } application)
        {
            return null;
        }

        byte[] info = new byte[ApplicationInfoSize];
        void Put(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(offset), value);
        Put(0, application.AppId);
        Put(4, application.AppId);
        Put(8, application.Pid);
        Put(0x10, -1);
        PutText(info.AsSpan(0x14, 0x1F), application.AppName);
        Put(0x34, (int)(application.LaunchFlags & ApplicationInfoLaunchFlags));
        Put(0x38, application.IsShell || (application.LaunchFlags & ServiceLaunchFlag) != 0 ? 1 : 0);
        PutText(info.AsSpan(0x44, 0xFE), ExecutablePath(application));
        return info;
    }

    private static void PutText(Span<byte> destination, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        bytes.AsSpan(0, Math.Min(bytes.Length, destination.Length)).CopyTo(destination);
    }

    /// <summary>The path its launch gave for the executable ("ux0:app/TITLEID/eboot.bin"), app0: for a host folder.</summary>
    private static string ExecutablePath(Emulator application)
    {
        const string App0 = "app0:";
        string path = application.MainModule?.Path ?? "";
        return path.StartsWith(App0, StringComparison.Ordinal) && application.AppPath.Length > 0
            ? FirmwareLayout.HostToGuest(application.Options.FsRoot, Path.Combine(application.AppPath, path[App0.Length..].TrimStart('/'))) ?? path
            : path;
    }

    /// <summary>
    /// The system's state: the ids of the first 16 applications, then who has each device (pids, -1 none): +0x40 the sound
    /// output alone, +0x44 the main sound ports, +0x48 the BGM, +0x4C the voice ports, +0x50 the microphone, +0x54 the
    /// application's picture, +0x58 the camera and the motion sensors, +0x5C an application id (-1), +0x60 the shell, +0x64
    /// the id of the application in front; +0x68 the 16 processes of the touch panels' picture and +0xA8 the 16 that read
    /// them; +0xE8 the two display layers, the system's chat and the id of the application shown.
    /// </summary>
    internal static byte[] SystemState(Emulator emulator)
    {
        const int None = -1;
        int[] words = new int[SystemStateSize / 4];
        Array.Fill(words, None);
        List<Emulator> applications = ApplicationEntries(emulator);
        for (int i = 0; i < Math.Min(applications.Count, SystemStateSlots); i++)
        {
            words[i] = applications[i].AppId;
        }

        int shell = emulator.Vita.Shell?.Pid ?? None;
        Emulator? front = emulator.Vita.Foreground is { IsShell: false, IsKernelProcess: false } application ? application : null;
        int frontPid = front?.Pid ?? None;
        int frontId = front?.AppId ?? None;
        int alone = emulator.Vita.SoundOutExclusiveOwner;
        words[0x40 / 4] = alone;
        words[0x44 / 4] = alone == None ? frontPid : alone == shell ? None : alone;
        words[0x48 / 4] = alone == None ? emulator.Vita.BgmHolder(out _)?.Pid ?? None : alone;
        words[0x4C / 4] = emulator.Vita.VoiceOwner;
        words[0x50 / 4] = emulator.Vita.VoiceOwner;
        words[0x54 / 4] = frontPid;
        words[0x58 / 4] = front == null ? shell : frontPid;
        words[0x60 / 4] = shell;
        words[0x64 / 4] = frontId;
        words[0x68 / 4] = frontPid;
        int reader = 0xA8 / 4;
        foreach (int pid in (ReadOnlySpan<int>)[shell, frontPid])
        {
            if (pid != None)
            {
                words[reader++] = pid;
            }
        }

        words[0xE8 / 4] = frontPid;
        words[0xEC / 4] = shell;
        words[0xF0 / 4] = emulator.Vita.SystemChatPid;
        words[0xF4 / 4] = frontId;
        byte[] state = new byte[SystemStateSize];
        Buffer.BlockCopy(words, 0, state, 0, SystemStateSize);
        return state;
    }

    /// <summary>The function at sysroot +0x3E8 (id, info): 0x80020005 for a null info, 0x80802012 for an id without an
    /// application.</summary>
    internal static int GetApplicationInfo(Emulator emulator, int appId, uint info)
    {
        if (info == 0)
        {
            return SceError.INVALID_ARGUMENT;
        }

        if (ApplicationInfo(emulator, appId) is not { } data)
        {
            return ERR_NOT_FOUND;
        }

        data.CopyTo(GuestMemory.Span(info, ApplicationInfoSize));
        return 0;
    }

    /// <summary>The function at sysroot +0x3EC (state): 0x80020005 for a null state.</summary>
    internal static int GetSystemState(Emulator emulator, uint state)
    {
        if (state == 0)
        {
            return SceError.INVALID_ARGUMENT;
        }

        SystemState(emulator).CopyTo(GuestMemory.Span(state, SystemStateSize));
        return 0;
    }
}
