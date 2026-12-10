namespace VitaSharp.Core.Package;

/// <summary>An application's folder copied to where the firmware keeps it (the launcher's "add a game folder").</summary>
public static class AppFolderInstaller
{
    /// <summary>Copies <paramref name="source"/> to <paramref name="destination"/>, replacing what is there.
    /// <paramref name="copied"/> is told after each file (the path copied).</summary>
    public static void Copy(string source, string destination, string ux0Root, CancellationToken cancellationToken, Action<string>? copied = null)
    {
        if (Directory.Exists(destination))
        {
            Directory.Delete(destination, true);
        }

        CopyTree(source, destination, cancellationToken, copied);
    }

    private static void CopyTree(string source, string destination, CancellationToken cancellationToken, Action<string>? copied)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string target = Path.Combine(destination, Path.GetFileName(file));
            File.Copy(file, target, true);
            copied?.Invoke(target);
        }

        foreach (string directory in Directory.GetDirectories(source))
        {
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)), cancellationToken, copied);
        }
    }
}
