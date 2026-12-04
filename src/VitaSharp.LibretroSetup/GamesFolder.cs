using VitaSharp.Core.Storage;

namespace VitaSharp.LibretroSetup;

/// <summary>The folder the person chose for the games, kept for the next time.</summary>
/// <param name="file">Null keeps nothing.</param>
internal sealed class GamesFolder(string? file)
{
    /// <summary>Null when none was chosen, or it is not there now.</summary>
    public string? Load()
    {
        return DataFolder.ReadPointer(file, out _) is { } folder && Directory.Exists(folder) ? folder : null;
    }

    public void Save(string folder)
    {
        if (file != null)
        {
            DataFolder.WritePointer(file, folder);
        }
    }
}
