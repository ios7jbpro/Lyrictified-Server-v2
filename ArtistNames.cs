using System.Text.RegularExpressions;

namespace Lyrictified.Server;

internal static partial class ArtistNames
{
    // Official Japanese and English cast credits: netflix.com/jp/title/81756595 and netflix.com/title/81756595.
    // Keep these available for saved tracks without MusicBrainz evidence. Don't guess readings of names.
    private static readonly ArtistCredit[] KnownNames =
    [
        new("夏吉ゆうこ", ["Yuko Natsuyoshi"]),
        new("早見沙織", ["Saori Hayami"])
    ];

    [GeneratedRegex(@"\s*[,，;、]\s*|\s+(?:with|x|feat\.?|ft\.?)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Separator();

    public static string LeadCredit(string artist) => Separator().Split(artist, 2)[0];

    public static bool Matches(string artist, TrackIdentity track, TrackIdentity? evidence = null) =>
        TrackMatcher.SameText(artist, track.Artist) || SameCredits(Split(artist), Read(track, evidence));

    public static bool Same(TrackIdentity first, TrackIdentity second) =>
        TrackMatcher.SameText(first.Artist, second.Artist) || SameCredits(Read(first), Read(second));

    public static string ForDisplay(TrackIdentity track, TrackIdentity? evidence)
    {
        var credits = Read(track, evidence);
        var aliases = new List<string>();
        foreach (var credit in credits)
        {
            foreach (var alias in credit.Aliases.Where(alias => IsLatin(credit.Name) != IsLatin(alias)))
            {
                if (!credits.Any(other => TrackMatcher.SameText(other.Name, alias))
                    && !aliases.Any(other => TrackMatcher.SameText(other, alias)))
                {
                    aliases.Add(alias);
                }
            }
        }
        return aliases.Count == 0 ? track.Artist : $"{track.Artist} ({string.Join(", ", aliases)})";
    }

    private static ArtistCredit[] Read(TrackIdentity track, TrackIdentity? evidence = null)
    {
        var credits = track.ArtistCredits?.Select(WithKnownNames).ToArray() ?? Split(track.Artist);
        if (evidence is null)
        {
            return credits;
        }

        // Carry over aliases only for artists actually credited by the lyric provider, not additional guests.
        var verified = Read(evidence);
        return credits.Select(credit =>
        {
            var matches = verified.Where(other => SameName(credit, other)).Take(2).ToArray();
            return matches.Length == 1
                ? credit with { Aliases = [.. credit.Aliases, matches[0].Name, .. matches[0].Aliases] }
                : credit;
        }).ToArray();
    }

    private static ArtistCredit[] Split(string artist) => Separator().Split(artist)
        .Where(name => name.Any(char.IsLetterOrDigit)).Select(name => WithKnownNames(new ArtistCredit(name, []))).ToArray();

    private static ArtistCredit WithKnownNames(ArtistCredit credit) => credit with
    {
        Aliases = credit.Aliases.Concat(KnownNames.Where(known => SameName(credit, known))
            .SelectMany(known => known.Aliases.Prepend(known.Name))).ToArray()
    };

    private static bool SameName(ArtistCredit first, ArtistCredit second) => TrackMatcher.SameText(first.Name, second.Name)
        || first.Aliases.Any(alias => TrackMatcher.SameText(alias, second.Name))
        || second.Aliases.Any(alias => TrackMatcher.SameText(alias, first.Name));

    private static bool SameCredits(ArtistCredit[] first, ArtistCredit[] second) => first.Length > 0 && second.Length > 0
        && (first.Length == 1 || second.Length == 1 ? SameName(first[0], second[0])
            : first.All(name => second.Any(other => SameName(name, other))) && second.All(name => first.Any(other => SameName(name, other))));

    private static bool IsLatin(string name) => name.Any(char.IsLetter) && name.Where(char.IsLetter)
        .All(letter => char.IsAsciiLetter(letter) || letter is >= '\u00c0' and <= '\u024f' or >= '\u1e00' and <= '\u1eff');
}
