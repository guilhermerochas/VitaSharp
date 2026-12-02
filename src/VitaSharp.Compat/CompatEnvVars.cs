namespace VitaSharp.Core.Compat;

/// <summary>
/// The environment variables the compat core reads. The registry of every variable stays
/// VitaSharp.Core.Util.EnvVars (src/VitaSharp.Core/Util/EnvVars.cs), whose entries for these take their value from
/// here: this project cannot reference VitaSharp.Core.
/// </summary>
public static class CompatEnvVars
{
    public const string KirkKeys = "VITASHARP_KIRK_KEYS";
}
