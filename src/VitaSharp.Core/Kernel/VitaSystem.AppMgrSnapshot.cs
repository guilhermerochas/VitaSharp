using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// What the kernel appmgr keeps for the whole system, in a save state (section <c>appmgr</c>): the shell's event queue
/// (the FW 3.74 kernel appmgr's queue of 180 0x40-byte records that sceAppMgrReceiveShellEvent drains), the launches
/// applications asked for and the shell has not answered yet (their application entries exist before their processes:
/// <see cref="PendingLaunch"/>), the notification requests, the audio-out and input owners, the BGM proxy and whether
/// the shell finished starting. They are console state like the kernel objects: a state saved between a launch
/// request (shell event 6) and the shell's second stage, or with an event still queued, lost them, so after the load
/// the shell's handler found no entry (sceAppMgrLaunchAppByName2ndStage: not found) or never saw the event, and a state
/// with a pending entry could not even be booted without its programs (its application record was "not in this
/// session"). A state of a build before the section keeps the running system's.
/// </summary>
public sealed partial class VitaSystem
{
    private const int AppMgrSnapshotVersion = 1;

    /// <summary>Writes the system's appmgr state.</summary>
    internal void SaveAppMgr(SnapshotWriter writer)
    {
        writer.Write(AppMgrSnapshotVersion);
        writer.Write(ShellUp);
        writer.Write(SoundOutExclusiveOwner);
        writer.Write(BtrmOwner);
        writer.Write(BgmProxyApp);
        writer.Write(BgmProxyBy);
        lock (_shellEvents)
        {
            writer.Write(_shellEvents.Count);
            foreach (byte[] shellEvent in _shellEvents)
            {
                writer.Write(shellEvent);
            }
        }

        lock (NotificationRequests)
        {
            writer.Write(NotificationRequests.Count);
            foreach (byte[] request in NotificationRequests)
            {
                writer.Write(request);
            }
        }

        lock (_pendingLaunches)
        {
            writer.Write(_pendingLaunches.Count);
            foreach ((int appId, PendingLaunch launch) in _pendingLaunches.OrderBy(entry => entry.Key))
            {
                writer.Write(appId);
                writer.Write(launch.TitleId);
                writer.Write(launch.Dir);
                writer.Write(launch.Flags);
                writer.Write(launch.Param);
                writer.Write(launch.Callback);
            }
        }

        writer.Write(SystemChatPid);
        writer.Write(VoiceOwner);
    }

    /// <summary>Writes the system volume SceAVConfig applies to the output and the volume it started from (section
    /// <c>avconfig</c>): a state saved with the volume lowered plays at that level after the load.</summary>
    internal void SaveSystemVolume(SnapshotWriter writer)
    {
        writer.Write(SystemVolume);
        writer.Write(StartVolume);
        writer.Write(SystemMuted);
    }

    /// <summary>Puts back the system volume of a save state; a state of a build before the section has none (-1: the
    /// output at its full level, as it played then).</summary>
    internal void LoadSystemVolume(byte[]? section)
    {
        if (section == null)
        {
            RestoreSystemVolume(-1, -1);
            return;
        }

        var reader = new SnapshotReader(section);
        int volume = reader.ReadInt32();
        int startVolume = reader.ReadInt32();
        // the mute came after the first form of the section (volume and start only): such a state is not muted
        bool muted = section.Length > 8 && reader.ReadBool();
        SystemMuted = false;
        RestoreSystemVolume(volume, startVolume);
        if (muted)
        {
            SetMuted(true, "the save state");
        }

        Log.Info($"Load state: system volume {volume} (start {startVolume}), output gain {SystemVolumeGain:0.####}");
    }

    /// <summary>The application ids of the launches pending in a saved appmgr section: their application records have
    /// no process, and a load makes them when the running session does not have them.</summary>
    internal static HashSet<int> PendingLaunchIds(byte[]? section)
    {
        var ids = new HashSet<int>();
        if (section == null)
        {
            return ids;
        }

        foreach (SavedLaunch launch in ReadAppMgr(section).Launches)
        {
            ids.Add(launch.AppId);
        }

        return ids;
    }

    /// <summary>Puts back the system's appmgr state of a save (after its kernel objects, whose application records
    /// the pending launches take back by id).</summary>
    internal void LoadAppMgr(byte[] section)
    {
        SavedAppMgr saved = ReadAppMgr(section);
        if (saved.ShellUp)
        {
            _shellUp.Set();
        }
        else
        {
            _shellUp.Reset();
        }

        SoundOutExclusiveOwner = saved.SoundOutExclusiveOwner;
        BtrmOwner = saved.BtrmOwner;
        BgmProxyApp = saved.BgmProxyApp;
        BgmProxyBy = saved.BgmProxyBy;
        lock (_lock)
        {
            SystemChatPid = saved.SystemChatPid;
            VoiceOwner = saved.VoiceOwner;
        }

        lock (_shellEvents)
        {
            _shellEvents.Clear();
            foreach (byte[] shellEvent in saved.ShellEvents)
            {
                _shellEvents.Enqueue(shellEvent);
            }
        }

        lock (NotificationRequests)
        {
            NotificationRequests.Clear();
            foreach (byte[] request in saved.Notifications)
            {
                NotificationRequests.Enqueue(request);
            }
        }

        lock (_pendingLaunches)
        {
            _pendingLaunches.Clear();
            foreach (SavedLaunch launch in saved.Launches)
            {
                AppObject app = Objects.Get<AppObject>(launch.AppId)
                    ?? throw new SnapshotException($"the state's pending launch of {launch.TitleId} (application 0x{launch.AppId:X}) has no application record");
                _pendingLaunches[launch.AppId] = new PendingLaunch
                {
                    App = app,
                    TitleId = launch.TitleId,
                    Dir = launch.Dir,
                    Flags = launch.Flags,
                    Param = launch.Param,
                    Callback = launch.Callback,
                };
            }
        }

        // in the log (and the capture's log.txt): what the shell still had to handle at the saved moment
        string launches = string.Join(", ", saved.Launches.Select(launch => $"{launch.TitleId} 0x{launch.AppId:X}"));
        Log.Info($"Load state: appmgr: {saved.ShellEvents.Count} shell events queued, {saved.Launches.Count} launches waiting for the shell"
            + (launches.Length > 0 ? $" ({launches})" : "") + $", shell up {saved.ShellUp}");
    }

    private sealed record SavedLaunch(int AppId, string TitleId, string Dir, int Flags, string? Param, int Callback);

    private sealed record SavedAppMgr(bool ShellUp, int SoundOutExclusiveOwner, int BtrmOwner, int BgmProxyApp, int BgmProxyBy,
        List<byte[]> ShellEvents, List<byte[]> Notifications, List<SavedLaunch> Launches, int SystemChatPid, int VoiceOwner);

    private static SavedAppMgr ReadAppMgr(byte[] section)
    {
        var reader = new SnapshotReader(section);
        int version = reader.ReadInt32();
        if (version != AppMgrSnapshotVersion)
        {
            throw new SnapshotException($"the state's appmgr section has version {version}, this build reads {AppMgrSnapshotVersion}");
        }

        bool shellUp = reader.ReadBool();
        int soundOut = reader.ReadInt32();
        int btrm = reader.ReadInt32();
        int bgmProxyApp = reader.ReadInt32();
        int bgmProxyBy = reader.ReadInt32();
        var shellEvents = new List<byte[]>();
        int eventCount = reader.ReadInt32();
        for (int index = 0; index < eventCount; index++)
        {
            shellEvents.Add(reader.ReadBytes() ?? new byte[ShellEventSize]);
        }

        var notifications = new List<byte[]>();
        int notificationCount = reader.ReadInt32();
        for (int index = 0; index < notificationCount; index++)
        {
            notifications.Add(reader.ReadBytes() ?? []);
        }

        var launches = new List<SavedLaunch>();
        int launchCount = reader.ReadInt32();
        for (int index = 0; index < launchCount; index++)
        {
            int appId = reader.ReadInt32();
            string titleId = reader.ReadStringNotNull();
            string dir = reader.ReadStringNotNull();
            int flags = reader.ReadInt32();
            string? param = reader.ReadString();
            int callback = reader.ReadInt32();
            launches.Add(new SavedLaunch(appId, titleId, dir, flags, param, callback));
        }

        // a state of a build before them: no chat
        int systemChatPid = reader.AtEnd ? -1 : reader.ReadInt32();
        int voiceOwner = reader.AtEnd ? -1 : reader.ReadInt32();
        return new SavedAppMgr(shellUp, soundOut, btrm, bgmProxyApp, bgmProxyBy, shellEvents, notifications, launches, systemChatPid, voiceOwner);
    }
}
