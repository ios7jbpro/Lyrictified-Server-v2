using System.Text.RegularExpressions;

namespace Lyrictified.Server;

public interface ILyricsProvider
{
    string Source { get; }

    bool Enabled { get; }

    Task<LyricsCandidate?> FindAsync(string title, string artist, string query, CancellationToken cancellationToken);
}

internal static partial class LyricsProviderHelper
{
    public const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

    public static HttpClient CreateClient(string userAgent)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Add("User-Agent", userAgent);
        return client;
    }

    [GeneratedRegex(@"\[\d{1,3}:\d{2}(?:[.:]\d{1,3})?\]")]
    private static partial Regex TimestampRegex();

    public static bool HasTimestamps(string? lyrics) =>
        !string.IsNullOrWhiteSpace(lyrics) && TimestampRegex().IsMatch(lyrics);

    public static bool Matches(string candidate, string wanted)
    {
        var normalizedCandidate = LyricsIndex.Normalize(candidate);
        var normalizedWanted = LyricsIndex.Normalize(wanted);
        if (normalizedCandidate.Length == 0 || normalizedWanted.Length == 0)
        {
            return false;
        }

        return normalizedCandidate.Contains(normalizedWanted, StringComparison.Ordinal)
            || normalizedWanted.Contains(normalizedCandidate, StringComparison.Ordinal);
    }

    // Orders search hits so that title+artist matches come first; hits whose title does not match are dropped when a title is known.
    public static IEnumerable<T> Rank<T>(IEnumerable<T> hits, Func<T, string> getTitle, Func<T, string> getArtist, string title, string artist)
    {
        var hasTitle = !string.IsNullOrWhiteSpace(title);
        var hasArtist = !string.IsNullOrWhiteSpace(artist);

        return hits
            .Select(hit => (Hit: hit,
                TitleOk: !hasTitle || Matches(getTitle(hit), title),
                ArtistOk: hasArtist && Matches(getArtist(hit), artist)))
            .Where(entry => entry.TitleOk)
            .OrderByDescending(entry => entry.ArtistOk)
            .Select(entry => entry.Hit);
    }
}
