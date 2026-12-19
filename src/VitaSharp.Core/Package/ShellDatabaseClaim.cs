using Microsoft.Win32.SafeHandles;

namespace VitaSharp.Core.Package;

/// <summary>
/// The right to write the shell's database (ur0:shell/db/app.db) of one data folder: one holder at a time, in this
/// process or in another one. The firmware's SQLite writes the file through sceIo, with no host lock on it, so a second
/// writer would damage it: a running Vita System holds the claim from before it opens the database until its threads are
/// gone, and an installation takes it only while it writes. It is an open file of the data folder that nobody else can
/// open meanwhile; the host closes it when a process ends in any way, so a crash leaves no claim behind (the empty file
/// stays, and means nothing by itself).
/// </summary>
public sealed class ShellDatabaseClaim : IDisposable
{
    /// <summary>The file, at the top of the data folder: no guest device shows it.</summary>
    public const string FileName = ".vitasharp-shell.lock";

    private const int RetryDelayMs = 50;

    /// <summary>What excludes a second opener: on Windows no share of the content (the folder can still be deleted, as
    /// without the claim); elsewhere only <see cref="FileShare.None"/> takes the exclusive lock.</summary>
    private static readonly FileShare s_exclusive = OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None;

    private readonly SafeFileHandle _file;

    private ShellDatabaseClaim(SafeFileHandle file) => _file = file;

    /// <summary>The claim on the database of <paramref name="fsRoot"/>, or null when another holder has it (or the folder
    /// cannot be written). <paramref name="attempts"/>: an installation holds it for an instant only, so the shell tries
    /// again before it gives up.</summary>
    public static ShellDatabaseClaim? TryTake(string fsRoot, int attempts = 1)
    {
        if (!Directory.Exists(fsRoot))
        {
            return null;
        }

        string path = Path.Combine(fsRoot, FileName);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return new ShellDatabaseClaim(File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, s_exclusive));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= attempts)
                {
                    return null;
                }
            }

            Thread.Sleep(RetryDelayMs);
        }
    }

    public void Dispose() => _file.Dispose();
}
