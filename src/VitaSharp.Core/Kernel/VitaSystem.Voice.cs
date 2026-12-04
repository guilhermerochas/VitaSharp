namespace VitaSharp.Core.Kernel;

// Who talks and records, as SceAppMgr 3.74 keeps it (0x81005d00, read in the module, study only): the voice ports and the
// microphone belong to one application. The driver tells SceAppMgr which applications have a voice port or a microphone port
// open; the system's chat is the process that declared itself (sceAppMgrDeclareSystemChatApp). The owner is chosen again when
// any of this changes, and when the application in front or the running ones change.
public sealed partial class VitaSystem
{
    /// <summary>The process that declared itself the system's chat, -1 none. It stays after the process ends, as SceAppMgr
    /// keeps it.</summary>
    public int SystemChatPid { get; private set; } = -1;

    /// <summary>The process that has the voice ports and the microphone, -1 none.</summary>
    public int VoiceOwner { get; private set; } = -1;

    /// <summary>A system program declares itself the system's chat.</summary>
    internal void DeclareSystemChat(int pid)
    {
        lock (_lock)
        {
            SystemChatPid = pid;
        }

        RouteVoice();
    }

    /// <summary>
    /// Chooses the owner among the chat and the application in front, each only with a port open and not suspended. With the
    /// chat's priority on (state block +0) the chat comes first; with it off the application in front does, and a chat behind
    /// it only keeps the ports it already had.
    /// </summary>
    internal void RouteVoice()
    {
        bool chatFirst;
        lock (AppMgrState)
        {
            chatFirst = BitConverter.ToInt32(AppMgrState, 0) != 0;
        }

        lock (_lock)
        {
            int front = _foreground is { IsShell: false } application && Talks(application) ? application.Pid : -1;
            int chat = -1;
            foreach (Emulator process in _processes)
            {
                if (process.Pid == SystemChatPid && Talks(process))
                {
                    chat = process.Pid;
                }
            }

            if (chatFirst)
            {
                VoiceOwner = chat != -1 ? chat : front;
            }
            else if (front != -1)
            {
                VoiceOwner = front;
            }
            else if (chat != VoiceOwner)
            {
                VoiceOwner = -1;
            }
        }
    }

    private static bool Talks(Emulator process) =>
        (process.HasVoicePort || process.HasMicrophonePort) && (!process.Suspended || process.SuspendedForDump)
        && !process.IsKernelProcess && !process.WithoutAppMgrEntry;
}
