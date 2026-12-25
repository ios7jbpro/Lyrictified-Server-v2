using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Lyrictified.Server;

public sealed record WordSyllable(int StartMs, int DurationMs, string Text);

public sealed record WordLine(int StartMs, int DurationMs, IReadOnlyList<WordSyllable> Words)
{
    public int EndMs => Math.Max(StartMs + DurationMs, Words.Count == 0 ? 0 : Words.Max(word => word.StartMs + word.DurationMs));

    public string Text => string.Concat(Words.Select(word => word.Text));
}

public static partial class WordLyrics
{
    [GeneratedRegex(@"^\[(?<start>\d+),(?<dur>\d+)\](?<body>.*)$")]
    private static partial Regex LineRegex();

    // QRC words: text(absoluteStartMs,durationMs)
    [GeneratedRegex(@"(?<text>.*?)\((?<start>\d+),(?<dur>\d+)\)")]
    private static partial Regex QrcWordRegex();

    // KRC words: <offsetFromLineStartMs,durationMs,0>text
    [GeneratedRegex(@"<(?<start>\d+),(?<dur>\d+),\d+>(?<text>[^<]*)")]
    private static partial Regex KrcWordRegex();

    public static List<WordLine>? ParseQrc(string qrc) => Parse(qrc, QrcWordRegex(), relativeToLine: false);

    public static List<WordLine>? ParseKrc(string krc) => Parse(krc, KrcWordRegex(), relativeToLine: true);

    [GeneratedRegex(@"^\s*[^\s:：]{1,24}(?:\s[^\s:：]{1,24})?\s*[:：]\s*\S")]
    private static partial Regex InfoLineRegex();

    public static string Render(List<WordLine> lines, string format, string title, string artist, string album)
    {
        lines = StripInfoLines(lines, title);
        return format == "elrc" ? ToElrc(lines, title, artist, album) : ToTtml(lines);
    }

    // Drops the credit block that Chinese platforms put at the start of a song ("Title - Artist", "词：…", "Lyrics by：…").
    // Only a contiguous prefix is removed, and never the whole song.
    private static List<WordLine> StripInfoLines(List<WordLine> lines, string title)
    {
        var normalizedTitle = LyricsIndex.Normalize(title);
        var skip = 0;
        while (skip < lines.Count && skip < 15)
        {
            var text = lines[skip].Text.Trim();
            var isTitleLine = skip == 0
                && normalizedTitle.Length > 0
                && text.Contains(" - ")
                && LyricsIndex.Normalize(text).Contains(normalizedTitle, StringComparison.Ordinal);

            if (!isTitleLine && !InfoLineRegex().IsMatch(text))
            {
                break;
            }

            skip++;
        }

        return skip == 0 || skip >= lines.Count ? lines : lines.Skip(skip).ToList();
    }

    [GeneratedRegex(@"<[^>]*>|\[[^\]]*\]")]
    private static partial Regex MarkupRegex();

    // KuGou sends this line ("instrumental, please enjoy") as the only lyric of a song without words.
    public static bool IsInstrumentalNotice(string lyrics) => MarkupRegex().Replace(lyrics, "").Trim() == "纯音乐，请欣赏";

    private static List<WordLine>? Parse(string content, Regex wordRegex, bool relativeToLine)
    {
        var lines = new List<WordLine>();

        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            var lineMatch = LineRegex().Match(rawLine.Trim());
            if (!lineMatch.Success)
            {
                continue;
            }

            var lineStart = int.Parse(lineMatch.Groups["start"].Value);
            var lineDuration = int.Parse(lineMatch.Groups["dur"].Value);

            var words = new List<WordSyllable>();
            foreach (Match wordMatch in wordRegex.Matches(lineMatch.Groups["body"].Value))
            {
                var start = int.Parse(wordMatch.Groups["start"].Value);
                var duration = int.Parse(wordMatch.Groups["dur"].Value);
                var text = wordMatch.Groups["text"].Value;
                words.Add(new WordSyllable(relativeToLine ? lineStart + start : start, duration, text));
            }

            if (words.Count > 0 && words.Any(word => word.Text.Trim().Length > 0))
            {
                lines.Add(new WordLine(lineStart, lineDuration, words));
            }
        }

        return lines.Count == 0 ? null : lines;
    }

    private static string ToElrc(List<WordLine> lines, string title, string artist, string album)
    {
        var builder = new StringBuilder();
        builder.Append("[ti:").Append(title).Append("]\n");
        builder.Append("[ar:").Append(artist).Append("]\n");
        if (!string.IsNullOrWhiteSpace(album))
        {
            builder.Append("[al:").Append(album).Append("]\n");
        }

        foreach (var line in lines)
        {
            builder.Append(LrcTime(line.StartMs));
            foreach (var word in line.Words)
            {
                builder.Append('<').Append(LrcTimeInner(word.StartMs)).Append('>').Append(word.Text);
            }

            builder.Append('<').Append(LrcTimeInner(line.EndMs)).Append(">\n");
        }

        return builder.ToString();
    }

    private static string LrcTime(int ms) => $"[{LrcTimeInner(ms)}]";

    private static string LrcTimeInner(int ms)
    {
        var centiseconds = (int)Math.Round(ms / 10.0);
        return $"{centiseconds / 6000:D2}:{centiseconds / 100 % 60:D2}.{centiseconds % 100:D2}";
    }

    private static string ToTtml(List<WordLine> lines)
    {
        const string Ttml = "http://www.w3.org/ns/ttml";
        const string Itunes = "http://music.apple.com/lyric-ttml-internal";
        const string Ttm = "http://www.w3.org/ns/ttml#metadata";

        var end = lines.Max(line => line.EndMs);
        var builder = new StringBuilder();
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            Indent = false,
            ConformanceLevel = ConformanceLevel.Document
        };

        using (var writer = XmlWriter.Create(builder, settings))
        {
            writer.WriteStartElement("tt", Ttml);
            writer.WriteAttributeString("xmlns", "itunes", null, Itunes);
            writer.WriteAttributeString("xmlns", "ttm", null, Ttm);
            writer.WriteAttributeString("itunes", "timing", Itunes, "Word");

            writer.WriteStartElement("head", Ttml);
            writer.WriteStartElement("metadata", Ttml);
            writer.WriteStartElement("agent", Ttm);
            writer.WriteAttributeString("type", "person");
            writer.WriteAttributeString("xml", "id", null, "v1");
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();

            writer.WriteStartElement("body", Ttml);
            writer.WriteAttributeString("dur", TtmlTime(end));
            writer.WriteWhitespace("\n");

            writer.WriteStartElement("div", Ttml);
            writer.WriteAttributeString("begin", TtmlTime(lines[0].StartMs));
            writer.WriteAttributeString("end", TtmlTime(end));
            writer.WriteWhitespace("\n");

            for (var index = 0; index < lines.Count; index++)
            {
                var line = lines[index];
                writer.WriteStartElement("p", Ttml);
                writer.WriteAttributeString("begin", TtmlTime(line.StartMs));
                writer.WriteAttributeString("end", TtmlTime(line.EndMs));
                writer.WriteAttributeString("agent", Ttm, "v1");
                writer.WriteAttributeString("key", Itunes, $"L{index + 1}");

                foreach (var word in line.Words)
                {
                    var trimmed = word.Text.Trim();
                    if (trimmed.Length == 0)
                    {
                        writer.WriteString(" ");
                        continue;
                    }

                    if (char.IsWhiteSpace(word.Text[0]))
                    {
                        writer.WriteString(" ");
                    }

                    writer.WriteStartElement("span", Ttml);
                    writer.WriteAttributeString("begin", TtmlTime(word.StartMs));
                    writer.WriteAttributeString("end", TtmlTime(word.StartMs + word.DurationMs));
                    writer.WriteString(trimmed);
                    writer.WriteEndElement();

                    if (char.IsWhiteSpace(word.Text[^1]))
                    {
                        writer.WriteString(" ");
                    }
                }

                writer.WriteEndElement();
                writer.WriteWhitespace("\n");
            }

            writer.WriteEndElement();
            writer.WriteWhitespace("\n");
            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + builder + "\n";
    }

    private static string TtmlTime(int ms)
    {
        var time = TimeSpan.FromMilliseconds(ms);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}.{time.Milliseconds:D3}"
            : $"{time.Minutes}:{time.Seconds:D2}.{time.Milliseconds:D3}";
    }
}
