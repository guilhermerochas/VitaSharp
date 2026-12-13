namespace VitaSharp.Mobile.Core.Settings;

/// <summary>"Resolucao interna" changed in the pause menu while the game runs.</summary>
public sealed class LiveResScale(string applied, Func<string, string, string?> swap, Action<string> save, Action<string?> refused)
{
    public string Value { get; private set; } = applied;

    public Task Set(string value)
    {
        Value = value;
        _ = (swap, save, refused);
        return Task.CompletedTask;
    }
}
