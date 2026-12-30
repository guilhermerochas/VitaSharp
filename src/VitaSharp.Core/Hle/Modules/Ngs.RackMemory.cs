using VitaSharp.Core.Hle.Audio;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// How much of the game's memory a rack takes, as SceNgs 3.74 counts it (os0 bootimage SceNgs, export
/// sceNgsRackGetRequiredMemorySize 0x477318C0; the internal measure runs the rack init code with null buffers).
/// The firmware splits a rack over four areas and only the first one is the game's buffer; the codec engine memory, the
/// kernel block and the per-process pool are the firmware's own. The game's area is
/// 0x360 (rack) + 4 + per voice (0x30 bookkeeping + parameter blocks + module work buffers + 0x1C per source module +
/// outputs * patches per output * (8 * channels + 0x18)) + 0x1C, rounded up to 256 bytes. The HLE keeps everything it
/// needs beyond that (voice handles, parameter blocks, patches) outside the game's memory.
/// </summary>
public sealed partial class Ngs
{
    const int OUT_OF_VOICES = unchecked((int)0x804A0006), MEMORY_TOO_SMALL = unchecked((int)0x804A000D);
    const uint DefinitionModuleLimit = 0x20, RackVoiceLimit = 0x100, PatchLimit = 0x100;

    /// <summary>The module classes of SceNgs by id, with what their size callback (class record +0x18) reports:
    /// the parameter block (word 3) and the work buffer in the game's area (word 0), for a voice of
    /// <paramref name="channels"/> channels in a system of <paramref name="granularity"/> samples per update.</summary>
    internal static (uint ParamBytes, uint WorkBytes, bool Source) FirmwareModuleSizes(uint moduleId, uint channels, uint granularity)
    {
        return moduleId switch
        {
            0x5CE0 => (0, 0, false), // input mixer
            0x5CE1 => (0x28, 0x10, false), // compressor
            0x5CE2 => (0x20, 0, false), // distortion
            0x5CE3 => (0x48, 0x14, false), // envelope
            0x5CE4 => (28 * channels, 0, false), // filter
            0x5CE5 => (0x10, 0, false), // pauser
            0x5CE6 => (0x54, 0x18, true), // PCM/VAG player
            0x5CE7 => (0x4C, 0, false), // reverb
            0x5CE8 => (0x20, 0, false), // generator
            0x5CE9 => (0x18, 0, false), // mixer
            0x5CEA => (0x0C, 0, false), // pitch shift
            0x5CEB => (128 * channels, 0, false), // delay
            0x5CEC => (88 * channels, 0, false), // equalizer
            0x5CED => (0, 2 * granularity * channels, false), // master output
            0x5CAA => (0x60, 0x18, true), // ATRAC9 player
            _ => (0, 0, false),
        };
    }

    /// <summary>The voice definitions of SceNgs: the module ids in order and the output count (header +0x14), read
    /// from the definition builders of the firmware module.</summary>
    internal static (uint[] Modules, uint Outputs) FirmwareDefinition(NgsBuss type)
    {
        return type switch
        {
            NgsBuss.Master => ([0x5CE0, 0x5CED], 0),
            NgsBuss.Compressor => ([0x5CE0, 0x5CE1], 1),
            NgsBuss.SideChainCompressor => ([0x5CE0, 0x5CE0, 0x5CE1], 1),
            NgsBuss.Delay => ([0x5CE0, 0x5CEB], 1),
            NgsBuss.Distortion => ([0x5CE0, 0x5CE2], 1),
            NgsBuss.Envelope => ([0x5CE0, 0x5CE3], 1),
            NgsBuss.Equalization => ([0x5CE0, 0x5CEC], 1),
            NgsBuss.Mixer => ([0x5CE0], 1),
            NgsBuss.Pauser => ([0x5CE0, 0x5CE5], 1),
            NgsBuss.PitchShift => ([0x5CE0, 0x5CEA], 1),
            NgsBuss.Reverb => ([0x5CE0, 0x5CE7], 1),
            NgsBuss.SasEmulation => ([0x5CE6, 0x5CE3], 2),
            NgsBuss.Simple => ([0x5CE6, 0x5CEC, 0x5CE3, 0x5CE5, 0x5CE4, 0x5CE4], 2),
            NgsBuss.Atrac9 => ([0x5CAA, 0x5CE8, 0x5CE9, 0x5CEC, 0x5CE3, 0x5CE2, 0x5CEC, 0x5CEC, 0x5CEC, 0x5CEC], 4),
            NgsBuss.SimpleAtrac9 => ([0x5CAA, 0x5CEC, 0x5CE3, 0x5CE5, 0x5CE4, 0x5CE4], 2),
            NgsBuss.Scream => ([0x5CE6, 0x5CE3, 0x5CE2, 0x5CEC, 0x5CE4, 0x5CE5], 2),
            NgsBuss.ScreamAtrac9 => ([0x5CAA, 0x5CE3, 0x5CE2, 0x5CEC, 0x5CE4, 0x5CE5], 2),
            NgsBuss.NormalPlayer => ([0x5CE6, 0x5CE8, 0x5CE9, 0x5CEC, 0x5CE3, 0x5CE2, 0x5CEC, 0x5CEC, 0x5CEC, 0x5CEC], 4),
            _ => ([], 0),
        };
    }

    /// <summary>The bytes of the game's buffer a rack uses: the firmware's measure of its first area, rounded up to
    /// 256 like sceNgsRackGetRequiredMemorySize does.</summary>
    internal static uint FirmwareRackBytes(NgsBuss type, uint voices, uint channels, uint patchesPerOutput, uint granularity)
    {
        (uint[] modules, uint outputs) = FirmwareDefinition(type);
        uint paramBytes = 0;
        uint workBytes = 0;
        uint sources = 0;
        foreach (uint moduleId in modules)
        {
            (uint moduleParams, uint moduleWork, bool source) = FirmwareModuleSizes(moduleId, channels, granularity);
            paramBytes += moduleParams;
            if (moduleId != 0x5CE0)
            {
                workBytes += moduleWork;
            }

            if (source)
            {
                sources++;
            }
        }

        uint perVoice = 0x30 + paramBytes + workBytes + sources * 0x1C + outputs * patchesPerOutput * (8 * channels + 0x18);
        uint bytes = 0x360 + 4 + voices * perVoice + 0x1C;
        return (bytes + 0xFF) & ~0xFFu;
    }

    /// <summary>The argument checks the firmware's rack measure does before counting (the same for the size query and
    /// for the init): definition, 1 or 2 channels, at least one voice, non-negative patch counts, at most 0x100
    /// output patches, and the system's voice budget across its racks.</summary>
    int CheckRackDescription(NgsSystem system, NgsBuss type, int voices, int channels, int maxPatchesPerInput, int patchesPerOutput)
    {
        if (type >= NgsBuss.Max || voices <= 0 || channels < 1 || channels > 2 || maxPatchesPerInput < 0 || patchesPerOutput < 0)
        {
            return INVALID_ARG;
        }

        (uint[] modules, uint outputs) = FirmwareDefinition(type);
        if (modules.Length > DefinitionModuleLimit || outputs * (uint)patchesPerOutput > PatchLimit)
        {
            return INVALID_ARG;
        }

        uint used = 0;
        lock (system.Lock)
        {
            foreach (NgsRack rack in system.Racks)
            {
                used += (uint)rack.Voices.Count;
                if (used > RackVoiceLimit)
                {
                    return ERROR;
                }
            }
        }

        if (system.MaxVoices > 0 && (uint)system.MaxVoices < (uint)voices + used)
        {
            return OUT_OF_VOICES;
        }

        return OK;
    }
}
