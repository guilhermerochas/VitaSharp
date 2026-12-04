namespace VitaSharp.Core.RetroArch;

/// <summary>Something the person can put right; the message is in their language and says how.</summary>
public sealed class SetupException(string message) : Exception(message);
