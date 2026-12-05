using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

// The part of libretro.h (see RetroApi.cs) about the core's options in the frontend's menu.

/// <summary>libretro.h's constants of the core's options.</summary>
internal static class RetroOptionsApi
{
    // RETRO_ENVIRONMENT_*
    public const uint EnvironmentGetLanguage = 39;
    public const uint EnvironmentGetCoreOptionsVersion = 52;
    public const uint EnvironmentSetCoreOptions = 53;
    public const uint EnvironmentSetCoreOptionsIntl = 54;
    public const uint EnvironmentSetCoreOptionsV2 = 67;
    public const uint EnvironmentSetCoreOptionsV2Intl = 68;

    // enum retro_language
    public const uint LanguagePortugueseBrazil = 7;
    public const uint LanguagePortuguesePortugal = 8;
}

/// <summary>struct retro_core_option_value.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroOptionValue
{
    public byte* Value;
    public byte* Label;
}

/// <summary>The values of an option, which end at an empty one.</summary>
[InlineArray(128)] // RETRO_NUM_CORE_OPTION_VALUES_MAX
internal struct RetroOptionValues
{
    private RetroOptionValue _first;
}

/// <summary>struct retro_core_option_definition.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroOptionDefinition
{
    public byte* Key;
    public byte* Name;
    public byte* Description;
    public RetroOptionValues Values;
    public byte* DefaultValue;
}

/// <summary>struct retro_core_option_v2_definition.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroOptionDefinitionV2
{
    public byte* Key;
    public byte* Name;
    public byte* NameInCategory;
    public byte* Description;
    public byte* DescriptionInCategory;
    public byte* Category;
    public RetroOptionValues Values;
    public byte* DefaultValue;
}

/// <summary>struct retro_core_options_v2.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroOptionsV2
{
    public void* Categories;
    public RetroOptionDefinitionV2* Definitions;
}

/// <summary>struct retro_core_options_intl and struct retro_core_options_v2_intl: the same options in English and in the
/// player's language (null: English).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroOptionsIntl
{
    public void* English;
    public void* Local;
}
