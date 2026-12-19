using VitaSharp.Core.Util;

namespace VitaSharp.Core.Package;

/// <summary>
/// The shell's database while system programs run: the claim on it (<see cref="ShellDatabaseClaim"/>), and the list of
/// themes brought in line when the shell starts, before it opens the database, and when the system ends, after its
/// threads are gone. What each start found is kept for the F8 capture.
/// </summary>
public sealed class ShellDatabaseSession : IDisposable
{
    private const int ClaimAttempts = 10;

    private readonly string _fsRoot;
    private ShellDatabaseClaim? _claim;

    public ShellDatabaseSession(string fsRoot)
    {
        _fsRoot = fsRoot;
        StartedAt = DateTime.Now;
        _claim = ShellDatabaseClaim.TryTake(fsRoot, ClaimAttempts);
        if (_claim == null)
        {
            Log.Warn("theme: another program uses the Vita System's database: the list of themes is not updated in this session");
        }
    }

    /// <summary>When the system programs started (the host's clock, as the installation dates).</summary>
    public DateTime StartedAt { get; private set; }

    /// <summary>What the last start of the shell did to the list of themes.</summary>
    public string StartResult { get; private set; } = "not updated (the shell did not start by itself)";

    /// <summary>The shell starts: called before it opens the database.</summary>
    public void ShellStarts()
    {
        StartedAt = DateTime.Now;
        StartResult = Update();
        Log.Info($"theme: list at the shell's start: {StartResult}");
    }

    /// <summary>The system ended and the files of its programs are closed: themes installed meanwhile are registered.</summary>
    public void ShellEnded() => Log.Info($"theme: list at the system's end: {Update()}");

    private string Update()
    {
        if (_claim == null)
        {
            return "not updated (another program uses the database)";
        }

        try
        {
            int changed = CustomTheme.Sync(_fsRoot, Log.Info);
            return CustomTheme.RegisteredIds(_fsRoot) is { } ids ? $"{changed} changed, {ids.Count} listed" : "not updated (no app.db yet)";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return $"not updated ({e.GetType().Name})";
        }
    }

    public void Dispose()
    {
        _claim?.Dispose();
        _claim = null;
    }
}
