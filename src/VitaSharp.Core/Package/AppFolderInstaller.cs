namespace VitaSharp.Core.Package;

/// <summary>An application's folder copied to where the firmware keeps it (the launcher's "add a game folder").</summary>
public static class AppFolderInstaller
{
    /// <summary>Copies <paramref name="source"/> to <paramref name="destination"/>, replacing what is there: the copy is
    /// made beside the installed folder and swapped in when it is complete (VpkInstaller.MoveIntoPlace), so a copy that
    /// stops half way leaves the installed game as it was. <paramref name="copied"/> is told after each file (the path
    /// copied).</summary>
    public static void Copy(string source, string destination, string ux0Root, CancellationToken cancellationToken, Action<string>? copied = null)
    {
        string temporaryRoot = Path.Combine(ux0Root, VpkInstaller.TemporaryFolder);
        string temporary = Path.Combine(temporaryRoot, Guid.NewGuid().ToString("N"));
        try
        {
            CopyTree(source, temporary, cancellationToken, copied);
            cancellationToken.ThrowIfCancellationRequested();
            VpkInstaller.MoveIntoPlace(temporary, destination, temporaryRoot, null);
        }
        finally
        {
            VpkInstaller.TryDelete(temporary);
            VpkInstaller.TryDeleteIfEmpty(temporaryRoot);
        }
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
