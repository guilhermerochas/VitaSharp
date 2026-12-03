namespace VitaSharp.Core.Util;

/// <summary>
/// Executables kept by commit (build/keep-build.sh and .ps1, docs/notes/kept-builds.md): each main merge's desktop
/// build in &lt;store&gt;/&lt;full commit hash&gt;/, outside the repository, so a bisection only boots builds instead of
/// compiling them. The store is <see cref="EnvVars.KeptBuilds"/>, else VitaSharp/kept-builds in the user's local
/// application data folder (Windows %LOCALAPPDATA%, Linux $XDG_DATA_HOME or ~/.local/share, macOS
/// ~/Library/Application Support): the same folder the scripts use. <see cref="GoodRuns"/> names the kept build of the
/// version that last ran a title without a stall.
/// </summary>
public static class KeptBuilds
{
    /// <summary>Shortest commit prefix a version may carry to be looked up (git's own short hash length).</summary>
    public const int MinCommitLength = 7;

    /// <summary>The store: <see cref="EnvVars.KeptBuilds"/> when set, else the default folder.</summary>
    public static string Root()
    {
        string? configured = Environment.GetEnvironmentVariable(EnvVars.KeptBuilds);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VitaSharp", "kept-builds");
    }

    /// <summary>The commit of an informational version ("1.0.0+&lt;hash&gt;"), or null when it carries none.</summary>
    public static string? CommitOf(string version)
    {
        int plus = version.IndexOf('+');
        if (plus < 0)
        {
            return null;
        }

        string commit = version[(plus + 1)..].Trim();
        if (commit.Length < MinCommitLength || !commit.All(Uri.IsHexDigit))
        {
            return null;
        }

        return commit.ToLowerInvariant();
    }

    /// <summary>The folder of the kept build of <paramref name="version"/>'s commit in <paramref name="store"/> (a
    /// folder named by the full hash, the version's short or full hash a prefix of it), or null when none is kept.</summary>
    public static string? Find(string store, string version)
    {
        string? commit = CommitOf(version);
        if (commit is null || !Directory.Exists(store))
        {
            return null;
        }

        try
        {
            foreach (string folder in Directory.EnumerateDirectories(store))
            {
                string name = Path.GetFileName(folder).ToLowerInvariant();
                if (name.Length >= MinCommitLength && name.StartsWith(commit, StringComparison.Ordinal) && File.Exists(Path.Combine(folder, "build.txt")))
                {
                    return folder;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"kept builds: {store} not read: {e.Message}");
        }

        return null;
    }
}
