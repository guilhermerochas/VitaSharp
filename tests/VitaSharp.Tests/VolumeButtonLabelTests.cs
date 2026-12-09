using VitaSharp.Core.Input;
using VitaSharp.Core.Localization;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Tests;

/// <summary>The names of the volume controls in the controls screen.</summary>
[Collection("launcher")]
public sealed class VolumeButtonLabelTests
{
    [Theory]
    [InlineData(Loc.English)]
    [InlineData(Loc.Portuguese)]
    public void BothVolumeControlsHaveTheirOwnLabel(string language)
    {
        using var scope = new LanguageScope(language);
        string up = ControlNames.Label(ParseControl("VolumeUp"));
        string down = ControlNames.Label(ParseControl("VolumeDown"));
        Assert.NotEqual(up, down);
        Assert.Contains("+", up);
        Assert.Contains("-", down);
    }

    private static VitaControl ParseControl(string name)
    {
        Assert.True(Enum.TryParse(name, out VitaControl control), $"VitaControl.{name} does not exist");
        return control;
    }
}
