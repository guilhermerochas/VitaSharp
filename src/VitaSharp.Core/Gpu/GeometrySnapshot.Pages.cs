namespace VitaSharp.Core.Gpu;

public sealed partial class GeometrySnapshot
{
    /// <summary>A held scene copies only the pages written since an earlier copy (no effect yet).</summary>
    public static bool PageCopies { get; set; }
}
