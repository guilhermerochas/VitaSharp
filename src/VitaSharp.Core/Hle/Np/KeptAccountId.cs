using System.Globalization;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Np;

/// <summary>
/// The account id of the emulated console once it had an account (--psn=on). On the console the id is in the registry's
/// /CONFIG/NP account_id and signing out only clears enable_np there (shell.self 3.74 0x81328CB0), so the id outlives the
/// session; the shell's trophy server marks the trophy files with it and refuses (0x80551611) the files of another account.
/// Here the first id given is kept in a file of the local PSN services' folder (<see cref="LocalPsn.Root"/>) and not in
/// the registry, where it would change the name of the license the PSM runtime opens (scePsmDrmGetRifName of that
/// account). A console that never had an account has no file and the id 0.
/// </summary>
internal static class KeptAccountId
{
    private const string FileName = "account_id";

    /// <summary>The file holds the id as 16 hexadecimal digits.</summary>
    private const int Digits = 16;

    private enum FileState
    {
        /// <summary>No file: the console never had an account.</summary>
        Missing,

        /// <summary>The file holds an id.</summary>
        Kept,

        /// <summary>The file was read and holds no id.</summary>
        Damaged,

        /// <summary>The file is there and cannot be read now; it may hold an id.</summary>
        Unreadable,
    }

    /// <summary>The programs of the console ask from their own threads.</summary>
    private static readonly Lock s_lock = new();

    /// <summary>The id the system software gets: the registry's (<paramref name="registryId"/>, 0 without one), else the
    /// one kept, else <paramref name="calculatedId"/>, which a signed-in console keeps from then on. 0 on a console
    /// that never had an account.</summary>
    public static ulong Resolve(string folder, bool signedIn, ulong registryId, ulong calculatedId)
    {
        lock (s_lock)
        {
            FileState state = Read(folder, out ulong keptId);
            if (state == FileState.Missing && !signedIn)
            {
                return 0;
            }

            ulong withoutFile = registryId != 0 ? registryId : calculatedId;
            if (state is FileState.Damaged or FileState.Unreadable)
            {
                WarnOnce(folder, state == FileState.Damaged ? "is damaged" : "cannot be read");
            }

            // a file that cannot be read now is left alone: the id in it may be the one the trophy files have
            if (signedIn && state is FileState.Missing or FileState.Damaged)
            {
                Write(folder, withoutFile);
            }

            return registryId == 0 && state == FileState.Kept ? keptId : withoutFile;
        }
    }

    /// <summary>Whether <paramref name="folder"/> keeps an id (the F8 capture tells this and never the id).</summary>
    public static bool IsKept(string folder)
    {
        lock (s_lock)
        {
            return Read(folder, out _) == FileState.Kept;
        }
    }

    private static FileState Read(string folder, out ulong accountId)
    {
        accountId = 0;
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path))
        {
            return FileState.Missing;
        }

        try
        {
            string text = File.ReadAllText(path).Trim();
            bool isId = text.Length == Digits
                        && ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out accountId)
                        && accountId != 0;
            return isId ? FileState.Kept : FileState.Damaged;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return FileState.Unreadable;
        }
    }

    private static void Write(string folder, ulong accountId)
    {
        string path = Path.Combine(folder, FileName);
        string temporaryPath = path + ".tmp";
        try
        {
            Directory.CreateDirectory(folder);
            // write, then rename: a crash in the middle never leaves half an id
            File.WriteAllText(temporaryPath, accountId.ToString("X16", CultureInfo.InvariantCulture));
            File.Move(temporaryPath, path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WarnOnce(folder, "cannot be written");
        }
    }

    /// <summary>One warning for each data folder, without the path, the id or the online id.</summary>
    private static void WarnOnce(string folder, string problem) =>
        Log.WarnOnce($"np-account-id:{folder}", $"PSN (local): the file with the console's account id {problem}; the registry's id or the one calculated from the online id is used");
}
