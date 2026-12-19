using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VitaSharp.Tests;

/// <summary>The core's options in each kind of frontend of libretro.h: version 2, 1 or none of its options interface, with or
/// without the call that takes translations. The structures are read here as C lays them out, not with the core's types.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private const uint SetVariables = 16, GetLanguage = 39, GetVersion = 52;
    private const uint SetOptions1 = 53, SetOptions1Translated = 54, SetOptions2 = 67, SetOptions2Translated = 68;
    private const uint English = 0, Spanish = 3, Brazilian = 7, Portuguese = 8;

    /// <summary>Saved choices are these keys and values, and the first value is the default: they never change.</summary>
    private static readonly (string Key, string Values, string English, string Portuguese)[] s_menu =
    [
        ("vitasharp_console", "vita|pstv", "Console (next start)", "Console (ao reabrir o jogo)"),
        ("vitasharp_internal_resolution", "1x|2x|3x|4x", "Internal resolution", "Resolução interna"),
        ("vitasharp_camera_front", "default|none", "Front camera (next start)", "Câmera frontal (ao reabrir o jogo)"),
        ("vitasharp_camera_back", "default|none", "Back camera (next start)", "Câmera traseira (ao reabrir o jogo)"),
        ("vitasharp_microphone", "default|computer|none|tone", "Microphone (next start)", "Microfone (ao reabrir o jogo)"),
        ("vitasharp_ar_cards", "off|on", "Enable VR cards", "Ativar cartas VR"),
        ("vitasharp_location", "none|system", "Location (next start)", "Localização (ao reabrir o jogo)"),
        ("vitasharp_adhoc_lan", "off|on", "Ad hoc over the local network (next start)", "Ad hoc pela rede local (ao reabrir o jogo)"),
        ("vitasharp_pointer", "on|off", "Mouse pointer over the picture in full screen", "Ponteiro do mouse na tela cheia"),
        ("vitasharp_touchpad", "on|off", "Controller's touchpad as the Vita's screen", "Touchpad do controle como tela do Vita"),
        ("vitasharp_keyboard_mouse", "off|on", "Bluetooth keyboard and mouse (next start)", "Teclado e mouse Bluetooth (ao reabrir o jogo)"),
        ("vitasharp_mouse_stick", "off|right|left", "Mouse as a stick", "Mouse como analógico"),
        ("vitasharp_capture", "off|on", "Record everything (F12)", "Gravar tudo (F12)"),
        ("vitasharp_capture_preroll", "off|on", "Pre-recording", "Pré-gravação"),
    ];

    // the frontend, and what it keeps: the pointer, read only after retro_init
    private static uint s_optionsVersion, s_frontendLanguage, s_taken;
    private static bool s_takesTranslations;
    private static nint s_optionsData;

    [Theory]
    [InlineData(2, true, Brazilian, SetOptions2Translated)]
    [InlineData(2, true, Portuguese, SetOptions2Translated)]
    [InlineData(2, true, English, SetOptions2Translated)]
    [InlineData(2, true, Spanish, SetOptions2Translated)]
    [InlineData(2, false, Brazilian, SetOptions2)]
    [InlineData(2, false, English, SetOptions2)]
    [InlineData(1, true, Brazilian, SetOptions1Translated)]
    [InlineData(1, true, English, SetOptions1Translated)]
    [InlineData(1, false, Brazilian, SetOptions1)]
    [InlineData(1, false, English, SetOptions1)]
    [InlineData(0, false, Brazilian, SetVariables)] // a plain list, in English
    public void TheOptionsAreInTheFrontendsLanguage(uint version, bool takesTranslations, uint language, uint call)
    {
        List<MenuOption> menu = Menu(version, takesTranslations, language);
        Assert.Equal(call, s_taken);
        bool portuguese = version > 0 && language is Brazilian or Portuguese;
        Assert.Equal(s_menu.Select(option => (option.Key, option.Values, portuguese ? option.Portuguese : option.English)),
            menu.Select(option => (option.Key, string.Join('|', option.Values), option.Name)));
        Assert.All(menu, option => Assert.Equal(option.Values[0], option.Default));
    }

    /// <summary>Each option has a description, and each choice a name, in both languages.</summary>
    [Fact]
    public void EveryOptionHasItsTextInBothLanguages()
    {
        List<MenuOption> english = Menu(2, true, English), portuguese = Menu(2, true, Brazilian);
        Assert.Equal(s_menu.Length, english.Count);
        foreach ((MenuOption one, MenuOption other) in english.Zip(portuguese))
        {
            Assert.True(one.Description.Contains(' ') && other.Description.Contains(' '), one.Key);
            Assert.NotEqual(one.Description, other.Description);
            // "2x" is its own name
            Assert.All(one.Labels.Concat(other.Labels), label => Assert.Equal(one.Key == "vitasharp_internal_resolution", label.Length == 0));
        }
    }

    private static List<MenuOption> Menu(uint version, bool takesTranslations, uint language)
    {
        (s_optionsVersion, s_takesTranslations, s_frontendLanguage, s_taken, s_optionsData) = (version, takesTranslations, language, 0, 0);
        Set("retro_set_environment", (nint)(delegate* unmanaged[Cdecl]<uint, void*, byte>)&OptionsFrontend);
        Call("retro_init");
        Call("retro_deinit");
        nint* data = (nint*)s_optionsData;
        return s_taken switch
        {
            SetOptions2Translated => Translated(Definitions2(((nint**)data[0])[1]), data[1] == 0 ? [] : Definitions2(((nint**)data[1])[1])),
            SetOptions2 => Definitions2((nint*)data[1]),
            SetOptions1Translated => Translated(Definitions((nint*)data[0], 2, 3), data[1] == 0 ? [] : Definitions((nint*)data[1], 2, 3)),
            SetOptions1 => Definitions(data, 2, 3),
            SetVariables => Variables(data),
            _ => [],
        };
    }

    /// <summary>libretro.h: values and defaults are the English ones, and a missing text is the English one.</summary>
    private static List<MenuOption> Translated(List<MenuOption> english, List<MenuOption> local)
    {
        return [.. english.Select(option => local.Find(other => other.Key == option.Key) is { } translation
            ? option with { Name = translation.Name, Description = translation.Description, Labels = translation.Labels }
            : option)];
    }

    /// <summary>retro_core_option_v2_definition.</summary>
    private static List<MenuOption> Definitions2(nint* definition) => Definitions(definition, 3, 6);

    /// <summary>Definitions end at one without a key. Each has its texts, 128 values with their labels, and the default.</summary>
    private static List<MenuOption> Definitions(nint* definition, int description, int firstValue)
    {
        var menu = new List<MenuOption>();
        for (; definition[0] != 0; definition += firstValue + 2 * 128 + 1)
        {
            List<string> values = [], labels = [];
            for (nint* value = definition + firstValue; value[0] != 0; value += 2)
            {
                values.Add(Text(value[0]));
                labels.Add(Text(value[1]));
            }

            menu.Add(new MenuOption(Text(definition[0]), Text(definition[1]), Text(definition[description]), values, labels,
                Text(definition[firstValue + 2 * 128])));
        }

        return menu;
    }

    /// <summary>retro_variable: "name; default|value|value".</summary>
    private static List<MenuOption> Variables(nint* variable)
    {
        var menu = new List<MenuOption>();
        for (; variable[0] != 0; variable += 2)
        {
            string[] parts = Text(variable[1]).Split("; ");
            List<string> values = [.. parts[1].Split('|')];
            menu.Add(new MenuOption(Text(variable[0]), parts[0], "", values, [], values[0]));
        }

        return menu;
    }

    private static string Text(nint text) => Marshal.PtrToStringUTF8(text) ?? "";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte OptionsFrontend(uint command, void* data)
    {
        switch (command)
        {
            case GetVersion when s_optionsVersion > 0:
                *(uint*)data = s_optionsVersion;
                return 1;
            case GetLanguage:
                *(uint*)data = s_frontendLanguage;
                return 1;
            case SetVariables:
            case SetOptions1 when s_optionsVersion >= 1:
            case SetOptions1Translated when s_optionsVersion >= 1 && s_takesTranslations:
            case SetOptions2 when s_optionsVersion >= 2:
            case SetOptions2Translated when s_optionsVersion >= 2 && s_takesTranslations:
                (s_taken, s_optionsData) = (command, (nint)data);
                return 1;
            default:
                return 0;
        }
    }

    private sealed record MenuOption(string Key, string Name, string Description, List<string> Values, List<string> Labels, string Default);
}
