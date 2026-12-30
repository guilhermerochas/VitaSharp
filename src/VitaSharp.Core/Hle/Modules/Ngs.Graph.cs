using System.Globalization;
using VitaSharp.Core.Hle.Audio;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// "Gravar tudo" (F8): the NGS graph of a system in the capture's context.txt, so a voice that plays but is not heard
/// can be explained without the game: one line per rack (definition, voices, channels, outputs) and one per voice that
/// is playing or routed (state, updates rendered and delivered, source position) with each routing (output, sub
/// index, destination, its state, volume matrix) and why it carries nothing when it does not.
/// </summary>
public sealed partial class Ngs
{
    /// <summary>The voices of one rack listed at most (the rest are counted).</summary>
    const int GraphVoicesPerRack = 48;

    static IEnumerable<string> DescribeGraph(NgsSystem system)
    {
        var lines = new List<string>();
        lock (system.Lock)
        {
            foreach (NgsRack rack in system.Racks)
            {
                DescribeRack(rack, lines);
            }
        }

        return lines;
    }

    static void DescribeRack(NgsRack rack, List<string> lines)
    {
        int playing = 0;
        foreach (NgsVoice voice in rack.Voices)
        {
            if (voice.State is NgsVoiceState.Active or NgsVoiceState.Finalizing)
            {
                playing++;
            }
        }

        lines.Add(FormattableString.Invariant(
            $"rack 0x{rack.Handle:X8} {rack.Type}: {rack.Voices.Count} voices ({playing} playing), {rack.ChannelsPerVoice} ch, {rack.OutputCount} outputs x {rack.PatchesPerOutput} routings; game memory 0x{rack.Handle:X8}+0x{rack.GameBytes:X} (firmware size, HLE writes nothing past it), HLE state 0x{rack.StateBlock:X8}"));
        int listed = 0;
        int skipped = 0;
        foreach (NgsVoice voice in rack.Voices)
        {
            bool routed = HasRouting(voice);
            if (voice.State == NgsVoiceState.Available && !routed && voice.ProducedTicks == 0)
            {
                continue;
            }

            if (listed == GraphVoicesPerRack)
            {
                skipped++;
                continue;
            }

            listed++;
            lines.Add("  " + DescribeVoice(voice, routed));
        }

        if (skipped > 0)
        {
            lines.Add(FormattableString.Invariant($"  ... {skipped} more voices"));
        }
    }

    static bool HasRouting(NgsVoice voice)
    {
        foreach (NgsPatch?[] row in voice.Patches)
        {
            foreach (NgsPatch? patch in row)
            {
                if (patch is { Active: true })
                {
                    return true;
                }
            }
        }

        return false;
    }

    static bool IsPlaying(NgsVoice voice) => voice.State is NgsVoiceState.Active or NgsVoiceState.Finalizing && !voice.Paused;

    static string DescribeVoice(NgsVoice voice, bool routed)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"voice 0x{voice.Handle:X8} {voice.State}{(voice.Paused ? " paused" : "")}");
        sb.Append(CultureInfo.InvariantCulture, $", updates {voice.FrameCount}, rendered {voice.ProducedTicks}, delivered {voice.DeliveredTicks}");
        if (SourceModule(voice) is { } source && source.GuestState.Length >= 24)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $", {source.Kind} buffer {GetState(source, 4)} at {GetState(source, 0)}, total {GetState(source, 20)} bytes {GetState(source, 16)} samples");
            // a voice the game ended keeps its last counts until it plays again
            if (voice.State is NgsVoiceState.Active or NgsVoiceState.Finalizing && source.Source is { RingLaps.Stuck: > 0 } stuck)
            {
                sb.Append(CultureInfo.InvariantCulture, $", maybe STUCK on its ring for {stuck.RingLaps.Stuck} laps ({stuck.RingLaps.LastBad} invalid superframes in the last), the first invalid at {stuck.RingLaps.FirstBad:HH:mm:ss.fff}");
            }
        }

        if (!routed)
        {
            sb.Append("; no routing");
            return sb.ToString();
        }

        for (int output = 0; output < voice.Patches.Length; output++)
        {
            foreach (NgsPatch? patch in voice.Patches[output])
            {
                if (patch is not { Active: true })
                {
                    continue;
                }

                NgsVoice dest = patch.Dest;
                sb.Append(CultureInfo.InvariantCulture,
                    $"; out {output}.{patch.SubIndex} -> 0x{dest.Handle:X8} {dest.Rack.Type} in {patch.DestIndex} vol {patch.Volume[0, 0]:0.###} {patch.Volume[0, 1]:0.###} {patch.Volume[1, 0]:0.###} {patch.Volume[1, 1]:0.###}");
                string? silent = SilentRoutingReason(voice, output, patch);
                if (silent != null)
                {
                    sb.Append(" (").Append(silent).Append(')');
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>Why a routing carries nothing to its destination now, or null when it carries the voice's sound.</summary>
    static string? SilentRoutingReason(NgsVoice voice, int output, NgsPatch patch)
    {
        if (output >= Math.Max(voice.Rack.OutputCount, 1u))
        {
            return FormattableString.Invariant($"silent: the definition has {voice.Rack.OutputCount} outputs");
        }

        if (!IsPlaying(patch.Dest))
        {
            return "silent: destination not playing";
        }

        if (patch.Volume[0, 0] == 0 && patch.Volume[0, 1] == 0 && patch.Volume[1, 0] == 0 && patch.Volume[1, 1] == 0)
        {
            return "silent: volume 0";
        }

        return null;
    }
}
