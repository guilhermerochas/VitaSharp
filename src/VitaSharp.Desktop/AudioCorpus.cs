using System.Globalization;
using System.IO.Hashing;
using System.Text;
using VitaSharp.Core.Io;
using VitaSharp.Core.Media;

namespace VitaSharp.Desktop;

/// <summary>What one <c>.at9</c> file gave decoded by us and by FFmpeg.</summary>
/// <param name="Title">the title folder (title ID)</param>
/// <param name="Hash">XxHash3 of the whole file (the table names files by hash only: the audio is the game's)</param>
/// <param name="Config">the 4-byte ATRAC9 configuration, hex</param>
/// <param name="Superframes">superframes in the data chunk</param>
/// <param name="Compared">superframes both decoders decoded and were compared</param>
/// <param name="Noise">superframes both decoded whose band extension fills bins with noise, or right after one or after
/// a refusal: different generators/overlap, measured but not held to the tolerance (<see cref="Atrac9Reference.Noise"/>)</param>
/// <param name="RefusedOurs">superframes our decoder threw on</param>
/// <param name="RefusedFfmpeg">superframes FFmpeg refused (ours decoded them)</param>
/// <param name="Over">compared superframes beyond the tolerance</param>
/// <param name="MaxError">largest |ours - FFmpeg| over the file, in 16-bit steps</param>
/// <param name="RmsError">largest per-superframe RMS over the file, in 16-bit steps</param>
/// <param name="WorstIndex">the superframe of <paramref name="MaxError"/></param>
public sealed record AudioCorpusEntry(string Title, ulong Hash, string Config, int Superframes, int Compared, int Noise, int RefusedOurs, int RefusedFfmpeg,
    int Over, double MaxError, double RmsError, int WorstIndex)
{
    /// <summary>"ok" (all compared within tolerance), "differs" (some beyond), "refused" (a decoder refused some), "no-ffmpeg-config".</summary>
    public string Verdict => Over > 0 ? "differs" : RefusedOurs + RefusedFfmpeg > 0 ? "refused" : Compared == 0 ? "empty" : "ok";
}

/// <summary>
/// The ATRAC9 corpus: every <c>.at9</c> of every installed title decoded by our decoder and by FFmpeg's independent
/// one (<see cref="Atrac9Reference"/>), with the error per file in a local table outside the repository (title, file
/// hash, configuration, counts, worst error, verdict; never the audio nor its path). Read only on the data folder.
/// Table: VitaSharpTools/audio-corpus/&lt;yyyyMMdd-HHmmss&gt;.tsv under the local application data.
/// </summary>
public static class AudioCorpus
{
    /// <summary>The table's header line.</summary>
    public const string Header = "title\tfile_xxh3\tconfig\tsuperframes\tcompared\tnoise\trefused_ours\trefused_ffmpeg\tover_tolerance\tmax_lsb\trms_lsb\tworst_superframe\tverdict";

    /// <summary>The default folder of the tables (Windows %LOCALAPPDATA%, Linux ~/.local/share, macOS ~/Library/Application Support).</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VitaSharpTools", "audio-corpus");

    /// <summary>Decodes one .at9 both ways; null when the bytes are not an .at9 (or encrypted) or FFmpeg refuses the configuration.</summary>
    public static AudioCorpusEntry? Evaluate(string title, byte[] file)
    {
        At9File? at9 = At9File.Parse(file);
        if (at9 == null)
        {
            return null;
        }

        using Atrac9Reference? reference = Atrac9Reference.Create(at9.Config);
        if (reference == null)
        {
            return null;
        }

        int size = reference.Config.SuperframeBytes;
        int superframes = at9.DataLength / size;
        int compared = 0;
        int noise = 0;
        int refusedOurs = 0;
        int refusedFfmpeg = 0;
        int over = 0;
        int worst = -1;
        double max = 0;
        double rms = 0;
        for (int i = 0; i < superframes; i++)
        {
            Atrac9BlockDiff diff = reference.Compare(i, file.AsSpan(at9.DataOffset + i * size, size));
            if (diff.Status.StartsWith("ours", StringComparison.Ordinal))
            {
                refusedOurs++;
                continue;
            }

            if (diff.Status is Atrac9Reference.Noise or Atrac9Reference.History)
            {
                noise++;
                continue;
            }

            if (diff.Status != "ok")
            {
                refusedFfmpeg++;
                continue;
            }

            compared++;
            if (!Atrac9Reference.WithinTolerance(diff))
            {
                over++;
            }

            if (diff.MaxError > max)
            {
                max = diff.MaxError;
                worst = i;
            }

            rms = Math.Max(rms, diff.RmsError);
        }

        return new AudioCorpusEntry(title, XxHash3.HashToUInt64(file), Convert.ToHexString(at9.Config), superframes, compared, noise, refusedOurs, refusedFfmpeg,
            over, max, rms, worst);
    }

    /// <summary>Every .at9 of every title under <paramref name="fsRoot"/>, once per distinct file.</summary>
    public static List<AudioCorpusEntry> Scan(string fsRoot, Action<string> log)
    {
        var entries = new List<AudioCorpusEntry>();
        var seen = new HashSet<ulong>();
        foreach (FirmwareFolder source in ShaderCorpus.Sources)
        {
            string folder = source.Host(fsRoot);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            string[] titles = Directory.GetDirectories(folder);
            Array.Sort(titles, StringComparer.Ordinal);
            foreach (string titleDir in titles)
            {
                string title = Path.GetFileName(titleDir);
                string[] files = Directory.GetFiles(titleDir, "*.at9", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive });
                Array.Sort(files, StringComparer.Ordinal);
                int skipped = 0;
                foreach (string path in files)
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    if (!seen.Add(XxHash3.HashToUInt64(bytes)))
                    {
                        continue;
                    }

                    AudioCorpusEntry? entry = Evaluate(title, bytes);
                    if (entry == null)
                    {
                        skipped++;
                        continue;
                    }

                    entries.Add(entry);
                }

                if (files.Length > 0)
                {
                    log($"{source.Guest(title)}: {files.Length} .at9 files, {skipped} not readable as ATRAC9 (encrypted or other format)");
                }
            }
        }

        return entries;
    }

    /// <summary>The table: the header, then one line per file.</summary>
    public static void Write(string path, IEnumerable<AudioCorpusEntry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var sb = new StringBuilder();
        sb.Append(Header).Append('\n');
        foreach (AudioCorpusEntry e in entries)
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"{e.Title}\t{e.Hash:x16}\t{e.Config}\t{e.Superframes}\t{e.Compared}\t{e.Noise}\t{e.RefusedOurs}\t{e.RefusedFfmpeg}\t{e.Over}\t{e.MaxError:F3}\t{e.RmsError:F4}\t{e.WorstIndex}\t{e.Verdict}"))
                .Append('\n');
        }

        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>
    /// The command: <c>audiocorpus [--out=&lt;table.tsv&gt;]</c> scans the installed titles of the data folder
    /// (--data / VITASHARP_DATA, read only), writes the table and prints the totals; exit 1 when a file differs beyond
    /// the tolerance, 2 when FFmpeg's ATRAC9 decoder is missing.
    /// </summary>
    public static int Run(string[] args)
    {
        if (!Atrac9Reference.Available)
        {
            Console.Error.WriteLine("audiocorpus: FFmpeg with its atrac9 decoder is not available (build/FFmpeg.targets downloads it; VITASHARP_FFMPEG points elsewhere)");
            return 2;
        }

        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string table = args.FirstOrDefault(a => a.StartsWith("--out=", StringComparison.Ordinal))?["--out=".Length..]
            ?? Path.Combine(DefaultFolder, stamp + ".tsv");
        List<AudioCorpusEntry> entries = Scan(Program.FsRoot, Console.WriteLine);
        Write(table, entries);
        int superframes = entries.Sum(e => e.Superframes);
        int compared = entries.Sum(e => e.Compared);
        double max = entries.Count == 0 ? 0 : entries.Max(e => e.MaxError);
        double rms = entries.Count == 0 ? 0 : entries.Max(e => e.RmsError);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"files {entries.Count}: ok {entries.Count(e => e.Verdict == "ok")}, differs {entries.Count(e => e.Verdict == "differs")}, refused {entries.Count(e => e.Verdict == "refused")}; superframes {superframes}, compared {compared}, noise-filled or after one {entries.Sum(e => e.Noise)}, refused by ours {entries.Sum(e => e.RefusedOurs)}, by FFmpeg {entries.Sum(e => e.RefusedFfmpeg)}; worst max {max:F3} LSB, worst rms {rms:F4} LSB (tolerance {Atrac9Reference.MaxAbsError} / {Atrac9Reference.MaxRmsError})"));
        Console.WriteLine($"table: {table}");
        return entries.Any(e => e.Verdict == "differs") ? 1 : 0;
    }
}
