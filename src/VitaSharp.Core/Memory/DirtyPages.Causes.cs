namespace VitaSharp.Core.Memory;

/// <summary>Why a range counts as written, for the counters of who makes the renderer read memory again
/// (<see cref="Gpu.TextureCheckStats"/>). Only reads the versions <see cref="WrittenSince"/> reads.</summary>
public static unsafe partial class DirtyPages
{
    /// <summary>The pages of a range against a stamp: how many it has, how many have a version after the stamp, how many have
    /// the stamp's own (the one sweep of grace: written before the sweep the stamp was taken from, so a consumer that
    /// read the range at the stamp has seen them), and whether a page with a later version lies inside the range and
    /// not only at its first or last page, where other data may share it.</summary>
    public readonly record struct Writes(int Pages, int Later, int Grace, bool Inside);

    public static Writes Describe(uint addr, uint length, uint stamp)
    {
        if (length == 0)
        {
            return default;
        }

        ulong last = Math.Min((ulong)addr + length - 1, uint.MaxValue);
        int first = (int)(addr >> PageShift);
        ReadOnlySpan<uint> versions = s_version.AsSpan(first, (int)(last >> PageShift) - first + 1);
        int later = 0;
        int grace = 0;
        bool inside = false;
        for (int i = 0; i < versions.Length; i++)
        {
            if (versions[i] > stamp)
            {
                later++;
                inside |= i > 0 && i < versions.Length - 1;
            }
            else if (versions[i] == stamp)
            {
                grace++;
            }
        }

        return new Writes(versions.Length, later, grace, inside);
    }
}
