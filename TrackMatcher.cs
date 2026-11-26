using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lyrictified.Server;

internal static partial class TrackMatcher
{
    internal readonly record struct Match(int Score, bool Fuzzy, bool HasArtist, bool HasAlbum);

    [GeneratedRegex(@"[\[(（【]?\s*\b(?:feat\.?|ft\.?|featuring)\s+.+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FeaturedCredit();

    [GeneratedRegex(@"\s+[-–—/]\s+|\s*[|｜]\s*")]
    private static partial Regex TitleSeparator();

    [GeneratedRegex(@"^(?<title>.+?)[\[(（【](?<suffix>[^\])）】]+)[\])）】]\s*$")]
    private static partial Regex BracketSuffix();

    [GeneratedRegex(@"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}]")]
    private static partial Regex EastAsianScript();

    [GeneratedRegex(@"\b(?:live|acoustic|remix|mix|edit|instrumental|karaoke|demo|cover|remaster(?:ed)?|mono|stereo|clean|explicit|sped up|slowed|radio|version|ver)\b|ライブ|现场|現場|伴奏|纯音乐|純音樂|版$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionLabel();

    [GeneratedRegex(@"(?<title>.+?)\s+(?<suffix>live(?: (?:at|in|from|on) .+)?|acoustic|instrumental|karaoke|demo|remix|radio edit|sped up|slowed|remaster(?:ed)?(?: \d{4})?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareVersionSuffix();

    [GeneratedRegex(@"\s*[,，;、]\s*|\s+(?:with|x|feat\.?|ft\.?)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtistSeparator();

    public static Match CompareRequest(SearchRequest request, TrackIdentity track)
    {
        var title = request.Song;
        var artist = request.Artist;
        if (string.IsNullOrWhiteSpace(title))
        {
            title = ExtractQueryTitle(request.Query ?? "", track.Artist, out var inferredArtist);
            artist = string.IsNullOrWhiteSpace(artist) ? inferredArtist : artist;
        }

        var hasArtist = !string.IsNullOrWhiteSpace(artist);
        var hasAlbum = !string.IsNullOrWhiteSpace(request.Album) && track.Albums.Any(album => SameText(album, request.Album));
        if (!MatchesConstraints(request, track, title) || (hasArtist && !SameArtist(artist!, track.Artist)))
        {
            return default;
        }

        var titleScore = TitleScore([title], Titles(track), hasArtist || (hasAlbum && request.Duration is not null));
        if (titleScore == 0)
        {
            return default;
        }

        // When q and song are both sent, q still has to describe this track rather than an unrelated one.
        if (!string.IsNullOrWhiteSpace(request.Song) && !string.IsNullOrWhiteSpace(request.Query)
            && TitleScore([ExtractQueryTitle(request.Query, track.Artist, out _)], Titles(track), hasArtist) == 0)
        {
            return default;
        }

        return new Match(titleScore + (hasArtist ? 25 : 0) + (hasAlbum ? 20 : 0)
            + (CloseDuration(request.Duration, track.Duration) ? 10 : 0), titleScore < 90, hasArtist, hasAlbum);
    }

    public static bool MatchesConstraints(SearchRequest request, TrackIdentity track)
    {
        var title = request.Song ?? ExtractQueryTitle(request.Query ?? "", track.Artist, out _);
        return MatchesConstraints(request, track, title);
    }

    private static bool MatchesConstraints(SearchRequest request, TrackIdentity track, string title) =>
        (string.IsNullOrWhiteSpace(request.Artist) || SameArtist(request.Artist, track.Artist))
        && !ConflictingDuration(request.Duration, track.Duration)
        && VersionsOf(title).Any(version => VersionsOf(track).Any(other => SameVersion(version, other)));

    public static bool SameRecording(TrackIdentity left, TrackIdentity right) =>
        SameArtist(left.Artist, right.Artist)
        && !ConflictingDuration(left.Duration, right.Duration)
        && VersionsOf(left).Any(version => VersionsOf(right).Any(other => SameVersion(version, other)))
        && TitleScore(Titles(left), Titles(right), CloseDuration(left.Duration, right.Duration)) > 0;

    public static bool CloseDuration(double? left, double? right) =>
        left is > 0 && right is > 0 && !ConflictingDuration(left, right);

    public static bool ConflictingDuration(double? left, double? right) => left is > 0 && right is > 0
        && Math.Abs(left.Value - right.Value) > Math.Clamp(Math.Min(left.Value, right.Value) * 0.02, 4, 9);

    public static IEnumerable<string> TitleVariants(string title)
    {
        yield return title;

        var featured = FeaturedCredit().Replace(title, "").Trim();
        if (featured != title)
        {
            yield return featured;
        }

        if (BilingualParts(featured) is { } parts)
        {
            foreach (var part in parts)
            {
                yield return part;
                yield return SplitVersion(part).Base;
            }
            yield break;
        }

        var (baseTitle, version) = SplitVersion(featured);
        if (version.Length > 0)
        {
            yield return baseTitle;
        }

        var bracket = BracketSuffix().Match(baseTitle);
        if (bracket.Success && IsBilingualPair(bracket.Groups["title"].Value, bracket.Groups["suffix"].Value))
        {
            yield return bracket.Groups["title"].Value;
            yield return bracket.Groups["suffix"].Value;
        }
    }

    public static bool SameText(string? left, string? right)
    {
        var lhs = Key(left);
        return lhs.Length > 0 && lhs == Key(right);
    }

    private static int TitleScore(IEnumerable<string> left, IEnumerable<string> right, bool allowFuzzy)
    {
        var lhs = left.SelectMany(TitleVariants).Select(Key).Where(key => key.Length > 0).Distinct().ToArray();
        var rhs = right.SelectMany(TitleVariants).Select(Key).Where(key => key.Length > 0).Distinct().ToArray();
        if (lhs.Length == 0 || rhs.Length == 0)
        {
            return 0;
        }

        if (lhs[0] == rhs[0])
        {
            return 100;
        }

        if (lhs.Intersect(rhs).Any())
        {
            return 94;
        }

        return allowFuzzy && lhs.Any(a => rhs.Any(b => SmallTypo(a, b))) ? 72 : 0;
    }

    private static IEnumerable<string> Titles(TrackIdentity track) =>
        (track.TitleAliases ?? []).Where(title => !string.IsNullOrWhiteSpace(title)).Prepend(track.Title);

    private static bool IsBilingualPair(string first, string second) => first.Any(char.IsLetter) && second.Any(char.IsLetter)
        && EastAsianScript().IsMatch(first) != EastAsianScript().IsMatch(second);

    public static string[]? BilingualParts(string title)
    {
        var parts = TitleSeparator().Split(title, 3);
        return parts.Length == 2 && IsBilingualPair(parts[0], parts[1])
            && (SplitVersion(parts[0]).Version.Length == 0) == (SplitVersion(parts[1]).Version.Length == 0) ? parts : null;
    }

    private static IEnumerable<string> VersionsOf(TrackIdentity track)
    {
        var disambiguation = Words(track.Disambiguation);
        return VersionsOf(track.Title).Select(version => version.Length == 0 && VersionLabel().IsMatch(disambiguation)
            && !disambiguation.StartsWith("original studio mix", StringComparison.Ordinal) ? disambiguation : version);
    }

    private static IEnumerable<string> VersionsOf(string title)
    {
        var cleaned = FeaturedCredit().Replace(title, "");
        return (BilingualParts(cleaned) ?? [cleaned]).Select(part => SplitVersion(part).Version);
    }

    private static (string Base, string Version) SplitVersion(string title)
    {
        var bracket = BracketSuffix().Match(title);
        if (bracket.Success && VersionLabel().IsMatch(Words(bracket.Groups["suffix"].Value)))
        {
            return (bracket.Groups["title"].Value, Words(bracket.Groups["suffix"].Value));
        }

        var parts = TitleSeparator().Split(title, 3);
        if (parts.Length == 2 && !IsBilingualPair(parts[0], parts[1]) && VersionLabel().IsMatch(Words(parts[1])))
        {
            return (parts[0], Words(parts[1]));
        }

        var bare = BareVersionSuffix().Match(title.Trim());
        return bare.Success ? (bare.Groups["title"].Value, Words(bare.Groups["suffix"].Value)) : (title, "");
    }

    private static bool SameVersion(string left, string right)
    {
        // A remaster or album-version label alone doesn't indicate a different performance.
        static string TimingVersion(string version) => version is "album version" or "original version" or "studio version"
            || VersionLabel().Match(version).Value is "remaster" or "remastered" ? "" : version;

        left = TimingVersion(left);
        right = TimingVersion(right);
        if (left == right)
        {
            return true;
        }
        if (left.Length == 0 || right.Length == 0)
        {
            return false;
        }

        static (string Kind, string Detail) Describe(string version)
        {
            var label = VersionLabel().Match(version).Value;
            var kind = label switch
            {
                "ライブ" or "现场" or "現場" => "live",
                "伴奏" or "纯音乐" or "純音樂" => "instrumental",
                "版" or "ver" => "version",
                _ => label
            };
            var detail = version.Replace(label, "", StringComparison.Ordinal).Trim();
            return (kind, detail == "version" ? "" : detail);
        }

        var lhs = Describe(left);
        var rhs = Describe(right);
        return lhs.Kind == rhs.Kind && (lhs.Detail == rhs.Detail || (lhs.Kind != "version"
            && (lhs.Detail.Length == 0 || rhs.Detail.Length == 0)));
    }

    private static bool SameArtist(string first, string second)
    {
        if (SameText(first, second))
        {
            return true;
        }

        var lhs = ArtistSeparator().Split(first).Select(Key).Where(key => key.Length > 0).ToArray();
        var rhs = ArtistSeparator().Split(second).Select(Key).Where(key => key.Length > 0).ToArray();
        return lhs.Length > 0 && rhs.Length > 0 && (lhs.Length == 1 || rhs.Length == 1 ? lhs[0] == rhs[0]
            : lhs.ToHashSet().SetEquals(rhs));
    }

    private static string ExtractQueryTitle(string query, string artist, out string? inferredArtist)
    {
        inferredArtist = null;
        var words = Words(query);
        foreach (var credit in new[] { artist, ArtistSeparator().Split(artist, 2)[0] })
        {
            var artistWords = Words(credit);
            if (artistWords.Length == 0)
            {
                continue;
            }
            if (words.StartsWith(artistWords + " ", StringComparison.Ordinal))
            {
                inferredArtist = credit;
                return words[(artistWords.Length + 1)..];
            }
            if (words.EndsWith(" " + artistWords, StringComparison.Ordinal))
            {
                inferredArtist = credit;
                return words[..^(artistWords.Length + 1)];
            }
        }
        return query;
    }

    private static string Key(string? text) => Words(text).Replace(" ", "", StringComparison.Ordinal);

    private static string Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                builder.Append(Rune.ToLowerInvariant(rune));
            }
            else if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                && rune.Value is not ('\'' or '’') && builder.Length > 0 && builder[^1] != ' ')
            {
                builder.Append(' ');
            }
        }
        return builder.ToString().TrimEnd();
    }

    private static bool SmallTypo(string first, string second)
    {
        if (first.Length > second.Length)
        {
            (first, second) = (second, first);
        }
        if (first.Length < 5 || second.Length - first.Length > 1 || first.Any(c => !char.IsAsciiLetter(c))
            || second.Any(c => !char.IsAsciiLetter(c)))
        {
            return false;
        }

        var i = 0;
        while (i < first.Length && first[i] == second[i])
        {
            i++;
        }
        return first.Length != second.Length ? first.AsSpan(i).SequenceEqual(second.AsSpan(i + 1))
            : i == first.Length || first.AsSpan(i + 1).SequenceEqual(second.AsSpan(i + 1))
            || (i + 1 < first.Length && first[i] == second[i + 1] && first[i + 1] == second[i]
                && first.AsSpan(i + 2).SequenceEqual(second.AsSpan(i + 2)));
    }
}
