using System.Globalization;
using System.Text.RegularExpressions;

namespace TidalManager.Local;

public sealed record LyricLine(TimeSpan? Time, string Text);

// Lyrics saved beside a track (".lrc", written by tiddl) or inside it (a LYRICS tag). Both may be
// synced LRC ("[01:02.34] words") or plain text.
public static partial class Lyrics
{
    [GeneratedRegex(@"^\s*((?:\[\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?\])+)(.*)$")]
    private static partial Regex TimedLine();

    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]")]
    private static partial Regex Stamp();

    public static IReadOnlyList<LyricLine> Read(string audioPath)
    {
        try
        {
            var sidecar = Path.ChangeExtension(audioPath, ".lrc");
            string? text = File.Exists(sidecar) ? File.ReadAllText(sidecar) : null;
            if (string.IsNullOrWhiteSpace(text) && audioPath.EndsWith(".flac", StringComparison.OrdinalIgnoreCase))
                text = FlacTagReader.TryRead(audioPath)?.Lyrics;
            if (string.IsNullOrWhiteSpace(text))
            {
                using var file = TagLib.File.Create(audioPath);
                text = file.Tag.Lyrics;
            }
            return string.IsNullOrWhiteSpace(text) ? [] : Parse(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
            return [];
        }
    }

    public static IReadOnlyList<LyricLine> Parse(string text)
    {
        var lines = new List<LyricLine>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var match = TimedLine().Match(raw);
            if (!match.Success)
            {
                // Skip LRC headers such as [ar:…]; keep plain lines.
                if (raw.TrimStart().StartsWith('[') && raw.TrimEnd().EndsWith(']')) continue;
                lines.Add(new(null, raw.Trim()));
                continue;
            }
            var words = match.Groups[2].Value.Trim();
            foreach (Match stamp in Stamp().Matches(match.Groups[1].Value))
            {
                var fraction = stamp.Groups[3].Success ? stamp.Groups[3].Value : "0";
                var milliseconds = int.Parse(fraction.PadRight(3, '0')[..3], CultureInfo.InvariantCulture);
                lines.Add(new(new TimeSpan(0, 0, int.Parse(stamp.Groups[1].Value, CultureInfo.InvariantCulture),
                    int.Parse(stamp.Groups[2].Value, CultureInfo.InvariantCulture), milliseconds), words));
            }
        }
        if (lines.Any(line => line.Time is not null))
            return lines.Where(line => line.Time is not null).OrderBy(line => line.Time).ToArray();
        // Plain lyrics: trim leading and trailing blank lines.
        var start = lines.FindIndex(line => line.Text.Length > 0);
        var end = lines.FindLastIndex(line => line.Text.Length > 0);
        return start < 0 ? [] : lines.GetRange(start, end - start + 1);
    }
}
