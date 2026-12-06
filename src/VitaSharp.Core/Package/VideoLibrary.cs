namespace VitaSharp.Core.Package;

/// <summary>The videos the user copied into ux0:video. Not read yet.</summary>
public static class VideoLibrary
{
    /// <summary>The videos the database has (-1: not read).</summary>
    internal static int RowCount(string fsRoot)
    {
        _ = fsRoot;
        return -1;
    }

    /// <summary>The videos of ux0:video the Videos application does not list (none known yet).</summary>
    public static List<(string Guest, long Size)>? Unlisted(string fsRoot)
    {
        _ = fsRoot;
        return [];
    }

    /// <summary>How many videos of ux0:video the Videos application does not list.</summary>
    public static int UnlistedCount(string fsRoot)
    {
        return Unlisted(fsRoot)?.Count ?? 0;
    }

    /// <summary>The F8 capture's lines (none yet).</summary>
    public static IEnumerable<string> Describe(string fsRoot)
    {
        _ = fsRoot;
        return [];
    }
}
