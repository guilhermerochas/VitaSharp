using System.Globalization;

namespace VitaSharp.Core.SaveState;

/// <summary>
/// Which save state a session's memory comes from, in words for the log and the F8 capture: the slot, the build and the
/// moment that saved it. A picture that only a loaded state shows wrong (Killzone: Mercenary's HUD without its texts)
/// is otherwise taken for a bug of the running build.
/// </summary>
public static class StateOrigin
{
    /// <summary>What <see cref="Emulator.StateOrigin"/> stands for when it is null.</summary>
    public const string None = "none (no save state loaded in this session)";

    /// <summary>
    /// When the renderer began to store U4U4U4U4 surfaces in the component order of their format (commit 7de661f50).
    /// Before it, GPUs that render 4-bit formats (Intel) stored the four orders as RGBA, and a state keeps that memory.
    /// </summary>
    public static readonly DateTime FourBitOrderFixedUtc = new(2026, 12, 3, 22, 54, 11, DateTimeKind.Utc);

    /// <summary>The warning of a state for which <see cref="MayHoldOldFourBitOrder"/> is true.</summary>
    public const string FourBitOrderWarning = "saved before 2026-12-03 22:54 UTC (7de661f50): its 4-bit (U4U4U4U4) surfaces may be in the old component order, "
        + "so texts or pictures the game drew once may be missing until it draws them again";

    /// <summary>
    /// Whether the state was certainly saved by a build from before <see cref="FourBitOrderFixedUtc"/>: by its date,
    /// because the build's version is "1.0.0+commit", and two commits have no order without the repository. A state
    /// an older build saved after that date is not recognised (its commit is in <see cref="Describe"/>).
    /// </summary>
    public static bool MayHoldOldFourBitOrder(SaveStateHeader header) => header.CreatedUtc < FourBitOrderFixedUtc;

    /// <summary>When the renderer began to store the U5U6U5 and U1U5U5U5 surfaces in the order of their format (commit
    /// 59d658b57): before it every GPU stored them as RGB and ARGB. The date is the release's, whose last version
    /// before still saved the old order.</summary>
    public static readonly DateTime FiveBitOrderFixedUtc = new(2026, 12, 17, 14, 38, 0, DateTimeKind.Utc);

    /// <summary>The warning of a state for which <see cref="MayHoldOldFiveBitOrder"/> is true.</summary>
    public static string FiveBitOrderWarning { get; } = string.Create(CultureInfo.InvariantCulture,
        $"saved before {FiveBitOrderFixedUtc:yyyy-MM-dd HH:mm} UTC: its U5U6U5 and U1U5U5U5 surfaces other than RGB and ARGB may be in the old component order, ")
        + "so pictures the game drew once may have red and blue swapped until it draws them again";

    /// <summary>The same as <see cref="MayHoldOldFourBitOrder"/> for <see cref="FiveBitOrderFixedUtc"/>.</summary>
    public static bool MayHoldOldFiveBitOrder(SaveStateHeader header) => header.CreatedUtc < FiveBitOrderFixedUtc;

    /// <summary>"slot 2, saved by VitaSharp 1.0.0+60d6517 on 2026-12-01 18:20 UTC", and the warning when it applies.
    /// Never the path: a file that is no slot is "a file outside the slots".</summary>
    /// <param name="path">the state's file; null when it came from memory (a front-end's own states)</param>
    public static string Describe(SaveStateHeader header, string? path)
    {
        string text = string.Create(CultureInfo.InvariantCulture,
            $"{SlotName(path)}, saved by VitaSharp {SaveStateFile.ShortVersion(header.EmulatorVersion)} on {header.CreatedUtc:yyyy-MM-dd HH:mm} UTC");
        if (MayHoldOldFourBitOrder(header))
        {
            text += $"; WARNING: {FourBitOrderWarning}";
        }

        if (MayHoldOldFiveBitOrder(header))
        {
            text += $"; WARNING: {FiveBitOrderWarning}";
        }

        return text;
    }

    private static string SlotName(string? path)
    {
        if (path == null)
        {
            return "a state kept by the front-end";
        }

        return SaveStates.SlotOf(path) switch
        {
            0 => "the quick save slot",
            int slot => string.Create(CultureInfo.InvariantCulture, $"slot {slot}"),
            null => "a file outside the slots",
        };
    }
}
