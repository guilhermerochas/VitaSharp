namespace VitaSharp.Core.Gpu;

/// <summary>The lowest and highest index of the draw as the kick of its held scene found them
/// (GeometrySnapshot.IndexRange.cs).</summary>
public sealed partial class DrawCommand
{
    private GeometrySnapshot? _indexRangeOf;
    private uint _lowestIndex, _highestIndex;

    /// <summary>The kick's search: not to be used yet (<see cref="KeepIndexRange"/>).</summary>
    internal void FoundIndexRange(uint lowest, uint highest)
    {
        _indexRangeOf = null;
        _lowestIndex = lowest;
        _highestIndex = highest;
    }

    /// <summary>The range found is the one of the indices in <paramref name="snapshot"/>.</summary>
    internal void KeepIndexRange(GeometrySnapshot snapshot) => _indexRangeOf = snapshot;

    private void ForgetIndexRange() => _indexRangeOf = null;

    /// <summary>The lowest and highest index, when they are known to be the ones of the indices this thread reads for the
    /// draw: its geometry is the copy they were found for, and reads are served from it. False: the indices have to be
    /// read; also while a GPU dump records, because it stores the memory the backend reads.</summary>
    public bool TryGetIndexRange(out uint lowest, out uint highest)
    {
        lowest = _lowestIndex;
        highest = _highestIndex;
        return _indexRangeOf is { } snapshot && ReferenceEquals(snapshot, Geometry) && ReferenceEquals(snapshot, GeometrySnapshot.Current)
            && !GpuDumpRecorder.TapEnabled;
    }
}
