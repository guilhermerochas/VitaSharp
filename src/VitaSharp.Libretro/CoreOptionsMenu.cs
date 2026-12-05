using System.Globalization;
using System.Runtime.InteropServices;
using VitaSharp.Core.Localization;

namespace VitaSharp.Libretro;

/// <summary>One option of the core.</summary>
/// <param name="Key">What the frontend saves the choice under: it never changes.</param>
/// <param name="Name">Its name in <see cref="Loc"/>'s texts.</param>
/// <param name="Description">Its description there.</param>
/// <param name="NextStart">A change counts when a game is opened.</param>
/// <param name="Values">The values, which never change either, with their names in the texts (null: the value itself). The
/// first one is the default.</param>
internal sealed record CoreOption(string Key, string Name, string Description, bool NextStart, params (string Value, string? Name)[] Values);

/// <summary>The core's options in the structures of each version of libretro.h's interface, in one language. A frontend may keep
/// the pointers: the memory lives as long as the library.</summary>
internal sealed unsafe class CoreOptionsMenu
{
    private static readonly RetroOptionsIntl* s_languages = Allocate<RetroOptionsIntl>(1);

    private readonly CultureInfo _culture;
    private readonly RetroOptionsV2* _version2;
    private readonly RetroOptionDefinition* _version1;

    private CoreOptionsMenu(CoreOption[] options, CultureInfo culture)
    {
        _culture = culture;
        // each list ends at an empty entry
        _version1 = Allocate<RetroOptionDefinition>(options.Length + 1);
        _version2 = Allocate<RetroOptionsV2>(1);
        _version2->Definitions = Allocate<RetroOptionDefinitionV2>(options.Length + 1);
        Variables = Allocate<RetroVariable>(options.Length + 1);
        for (int i = 0; i < options.Length; i++)
        {
            CoreOption option = options[i];
            string name = NameOf(option);
            RetroOptionDefinitionV2* definition = _version2->Definitions + i;
            definition->Key = Utf8(option.Key);
            definition->Name = Utf8(name);
            definition->Description = Utf8(Text(option.Description));
            for (int value = 0; value < option.Values.Length; value++)
            {
                definition->Values[value].Value = Utf8(option.Values[value].Value);
                definition->Values[value].Label = option.Values[value].Name is { } label ? Utf8(Text(label)) : null;
            }

            definition->DefaultValue = definition->Values[0].Value;
            _version1[i] = new RetroOptionDefinition
            {
                Key = definition->Key,
                Name = definition->Name,
                Description = definition->Description,
                Values = definition->Values,
                DefaultValue = definition->DefaultValue,
            };
            Variables[i] = new RetroVariable
            {
                Key = definition->Key,
                Value = Utf8($"{name}; {string.Join('|', option.Values.Select(static value => value.Value))}"),
            };
        }
    }

    /// <summary>The options for a frontend without the interface.</summary>
    public RetroVariable* Variables { get; }

    /// <summary>The options in English.</summary>
    public static CoreOptionsMenu InEnglish(CoreOption[] options) => new(options, CultureInfo.GetCultureInfo(Loc.English));

    /// <summary>The options in Brazilian Portuguese.</summary>
    public static CoreOptionsMenu InPortuguese(CoreOption[] options) => new(options, CultureInfo.GetCultureInfo(Loc.Portuguese));

    /// <summary>Puts the options in the frontend's menu with the newest call it has.</summary>
    /// <param name="english">The options in English.</param>
    /// <param name="local">The options in the player's language; null: English.</param>
    public static void Declare(CoreOptionsMenu english, CoreOptionsMenu? local)
    {
        uint version = 0;
        if (RetroCore.Environment(RetroOptionsApi.EnvironmentGetCoreOptionsVersion, &version) == 0)
        {
            version = 0;
        }

        CoreOptionsMenu players = local ?? english;
        if (version >= 2)
        {
            s_languages->English = english._version2;
            s_languages->Local = local == null ? null : local._version2;
            // "no" is a frontend without the call, or one that took the options and shows no categories: the same texts again
            if (RetroCore.Environment(RetroOptionsApi.EnvironmentSetCoreOptionsV2Intl, s_languages) == 0)
            {
                RetroCore.Environment(RetroOptionsApi.EnvironmentSetCoreOptionsV2, players._version2);
            }
        }
        else if (version == 1)
        {
            s_languages->English = english._version1;
            s_languages->Local = local == null ? null : local._version1;
            if (RetroCore.Environment(RetroOptionsApi.EnvironmentSetCoreOptionsIntl, s_languages) == 0)
            {
                RetroCore.Environment(RetroOptionsApi.EnvironmentSetCoreOptions, players._version1);
            }
        }
        else
        {
            RetroCore.Environment(RetroDeviceApi.EnvironmentSetVariables, english.Variables);
        }
    }

    private string NameOf(CoreOption option)
    {
        string name = Text(option.Name);
        return option.NextStart ? string.Format(_culture, Text("CoreOptionNextStart"), name) : name;
    }

    private string Text(string key) => Loc.Get(key, _culture);

    private static T* Allocate<T>(int count)
        where T : unmanaged
        => (T*)NativeMemory.AllocZeroed((nuint)count, (nuint)sizeof(T));

    private static byte* Utf8(string text) => (byte*)Marshal.StringToCoTaskMemUTF8(text);
}
