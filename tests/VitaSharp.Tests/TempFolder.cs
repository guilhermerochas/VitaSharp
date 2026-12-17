namespace VitaSharp.Tests;

/// <summary>Removes the temporary folders the tests made, for the end of a test (a <c>Dispose</c>).</summary>
public static class TempFolder
{
    /// <summary>Deletes <paramref name="path"/> with everything in it; a file another process still holds, or one the
    /// system refuses to remove, is left behind without failing the test.</summary>
    public static void DeleteQuietly(string path)
    {
        try
        {
            Directory.Delete(path, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Deletes <paramref name="path"/> with everything in it; an <see cref="IOException"/> (a file still held)
    /// is ignored, a refused access still fails.</summary>
    public static void DeleteIgnoringIoErrors(string path)
    {
        try
        {
            Directory.Delete(path, true);
        }
        catch (IOException)
        {
        }
    }
}
