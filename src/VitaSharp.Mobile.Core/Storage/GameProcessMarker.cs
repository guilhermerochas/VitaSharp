using System.Text.Json;

namespace VitaSharp.Mobile.Core.Storage;

/// <summary>The game process that is running (or was, until the marker is found stale).</summary>
/// <param name="GpuConfig">The GPU driver configuration the process loaded (<see cref="Gpu.GpuDriverScreen.ConfigOf"/>):
/// a process loads one Vulkan driver, so a different configuration needs a restart of the game.</param>
/// <param name="Leaving">The player left the game: the process saves what it has to and ends (it must not be killed, and
/// no game may start in it).</param>
public sealed record GameProcessInfo(int Pid, string TitleId, string Title, string GpuConfig, DateTime StartedUtc, bool Leaving = false);

/// <summary>
/// &lt;internal&gt;/run/game.json: written by the game process (":game") when a game starts and removed when it ends, so
/// the screens' process knows whether a game is running and with which GPU driver ("Driver da GPU" offers to restart
/// it after a change). A marker whose process is gone (killed, crashed) is ignored and deleted.
/// </summary>
public static class GameProcessMarker
{
    public static void Write(string path, GameProcessInfo info)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string tmp = path + ".tmp";
        using (FileStream stream = File.Create(tmp))
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("pid", info.Pid);
            w.WriteString("titleId", info.TitleId);
            w.WriteString("title", info.Title);
            w.WriteString("gpuConfig", info.GpuConfig);
            w.WriteString("started", info.StartedUtc);
            w.WriteBoolean("leaving", info.Leaving);
            w.WriteEndObject();
        }
        File.Move(tmp, path, true);
    }

    /// <summary>The running game, or null (no marker, unreadable, or its process is gone: then the marker is deleted).</summary>
    public static GameProcessInfo? Read(string path, Func<int, bool> isAlive)
    {
        GameProcessInfo? info;
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement r = doc.RootElement;
            string StringProperty(string k) => r.TryGetProperty(k, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int pid = r.TryGetProperty("pid", out JsonElement p) && p.TryGetInt32(out int n) ? n : 0;
            DateTime started = r.TryGetProperty("started", out JsonElement s) && s.TryGetDateTime(out DateTime d) ? d : default;
            bool leaving = r.TryGetProperty("leaving", out JsonElement l) && l.ValueKind == JsonValueKind.True;
            info = new GameProcessInfo(pid, StringProperty("titleId"), StringProperty("title"), StringProperty("gpuConfig"), started, leaving);
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException)
        {
            info = null;
        }
        if (info != null && info.Pid > 0 && isAlive(info.Pid))
        {
            return info;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        return null;
    }

    /// <summary>The game process <paramref name="pid"/> is ending: the marker says so until the process is gone, so the
    /// next start waits for it (<see cref="GameLaunchWait"/>). Written also for a game that had no marker yet.</summary>
    public static void MarkLeaving(string path, int pid, string titleId)
    {
        GameProcessInfo? info = Read(path, _ => true);
        if (info == null || info.Pid != pid)
        {
            info = new GameProcessInfo(pid, titleId, "", "", DateTime.UtcNow);
        }

        Write(path, info with { Leaving = true });
    }

    /// <summary>A session of process <paramref name="pid"/> ended. The marker goes, unless the process is leaving: it
    /// still has caches to save then, and the marker only goes with the process (<see cref="Read"/>).</summary>
    public static void SessionEnded(string path, int pid)
    {
        if (Read(path, _ => true) is { Leaving: false })
        {
            Clear(path, pid);
        }
    }

    /// <summary>Removes the marker if it is this process's (a newer game process may have replaced it).</summary>
    public static void Clear(string path, int pid)
    {
        GameProcessInfo? info = Read(path, _ => true);
        if (info == null || info.Pid != pid)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
    }

    /// <summary>True when <paramref name="pid"/> is a live game process of this app (Linux /proc: its command line is
    /// "&lt;package&gt;:game"). Processes of the same app share a user id, so /proc shows them.</summary>
    public static bool IsGameProcess(int pid)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/cmdline").TrimEnd('\0').EndsWith(":game", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
