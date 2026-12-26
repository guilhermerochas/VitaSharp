namespace VitaSharp.Core.Gpu;

public sealed partial class GeometrySnapshot
{
    /// <summary>PERF managed heap: the bytes of the copy arrays the pool holds now. The ones of the scenes in flight are
    /// not counted.</summary>
    public static long IdlePoolBytes
    {
        get
        {
            long bytes = 0;
            lock (s_free)
            {
                foreach (GeometrySnapshot snapshot in s_free)
                {
                    bytes += snapshot._data.Length;
                }
            }

            return bytes;
        }
    }
}
