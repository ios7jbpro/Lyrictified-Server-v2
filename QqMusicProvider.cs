using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lyrictified.Server;

public sealed partial class QqMusicProvider(HttpClient httpClient, LyrictifiedSettings settings, ILogger<QqMusicProvider> logger) : ILyricsProvider
{
    private sealed record Hit(string Mid, long Id, string Title, string Artist, string Album, double? Duration);

    public string Source => "qq";

    public bool Enabled => settings.EnableQqMusicSearch;

    public async Task<LyricsCandidate?> FindAsync(string title, string artist, string query, CancellationToken cancellationToken)
    {
        var hits = await SearchAsync(query, cancellationToken);
        foreach (var hit in LyricsProviderHelper.Rank(hits, h => h.Title, h => h.Artist, title, artist).Take(3))
        {
            var wordSynced = await TryGetWordSyncedAsync(hit, cancellationToken);
            if (wordSynced is not null)
            {
                return wordSynced;
            }

            var lyrics = await GetLyricsAsync(hit.Mid, cancellationToken);
            if (LyricsProviderHelper.HasTimestamps(lyrics))
            {
                return new LyricsCandidate(hit.Title, hit.Artist, hit.Album, hit.Duration, lyrics!);
            }
        }

        return null;
    }

    private async Task<List<Hit>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var url = $"https://c.y.qq.com/soso/fcgi-bin/client_search_cp?format=json&p=1&n=10&w={Uri.EscapeDataString(query)}";
        using var document = await GetJsonAsync(url, cancellationToken);

        var hits = new List<Hit>();
        if (!document.RootElement.TryGetProperty("data", out var data)
            || !data.TryGetProperty("song", out var song)
            || !song.TryGetProperty("list", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            return hits;
        }

        foreach (var item in list.EnumerateArray())
        {
            var mid = GetString(item, "songmid");
            var name = GetString(item, "songname");
            if (mid.Length == 0 || name.Length == 0)
            {
                continue;
            }

            var artists = item.TryGetProperty("singer", out var singers) && singers.ValueKind == JsonValueKind.Array
                ? string.Join(", ", singers.EnumerateArray().Select(s => GetString(s, "name")).Where(n => n.Length > 0))
                : "";
            double? duration = item.TryGetProperty("interval", out var interval) && interval.TryGetDouble(out var seconds) ? seconds : null;

            long songId = item.TryGetProperty("songid", out var idElement) && idElement.TryGetInt64(out var parsedId) ? parsedId : 0;

            hits.Add(new Hit(mid, songId, name, artists.Length == 0 ? "Unknown" : artists, GetString(item, "albumname"), duration));
        }

        return hits;
    }

    [GeneratedRegex(@"<content\b[^>]*>\s*<!\[CDATA\[(?<hex>[0-9A-Fa-f]+)\]\]>\s*</content>")]
    private static partial Regex ContentRegex();

    [GeneratedRegex("LyricContent=\"(?<content>.*?)\"\\s*/>", RegexOptions.Singleline)]
    private static partial Regex LyricContentRegex();

    private async Task<LyricsCandidate?> TryGetWordSyncedAsync(Hit hit, CancellationToken cancellationToken)
    {
        var format = settings.WordSyncedFormat.ToLowerInvariant();
        if (hit.Id == 0 || format is not ("ttml" or "elrc"))
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://c.y.qq.com/qqmusic/fcgi-bin/lyric_download.fcg")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["version"] = "15",
                    ["miniversion"] = "82",
                    ["lrctype"] = "4",
                    ["musicid"] = hit.Id.ToString()
                })
            };
            request.Headers.Referrer = new Uri("https://c.y.qq.com/");

            using var response = await httpClient.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            // The XML envelope is not well-formed, so the original-lyrics block is pulled out with a regex.
            var contentMatch = ContentRegex().Match(body);
            if (!contentMatch.Success)
            {
                return null;
            }

            var decrypted = QrcCrypto.DecryptQrc(contentMatch.Groups["hex"].Value);
            var lyricMatch = LyricContentRegex().Match(decrypted);
            var qrc = WebUtility.HtmlDecode(lyricMatch.Success ? lyricMatch.Groups["content"].Value : decrypted);

            var lines = WordLyrics.ParseQrc(qrc);
            if (lines is null)
            {
                return null;
            }

            return new LyricsCandidate(hit.Title, hit.Artist, hit.Album, hit.Duration,
                WordLyrics.Render(lines, format, hit.Title, hit.Artist, hit.Album), format);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("QQ Music word-synced lyrics unavailable for {Title}, falling back to LRC: {Message}", hit.Title, ex.Message);
            return null;
        }
    }

    private async Task<string?> GetLyricsAsync(string mid, CancellationToken cancellationToken)
    {
        var url = $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?format=json&nobase64=1&songmid={Uri.EscapeDataString(mid)}";
        using var document = await GetJsonAsync(url, cancellationToken);

        var lyric = GetString(document.RootElement, "lyric");
        if (lyric.Length == 0)
        {
            return null;
        }

        if (!lyric.Contains('['))
        {
            try
            {
                lyric = Encoding.UTF8.GetString(Convert.FromBase64String(lyric));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        return WebUtility.HtmlDecode(lyric).Replace("\r\n", "\n").Trim();
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Referrer = new Uri("https://y.qq.com/");
        request.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");

        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();

        // Some QQ endpoints answer with JSONP like callback({...}) even when format=json is requested.
        var start = body.IndexOf('{');
        var end = body.LastIndexOf('}');
        if (start < 0 || end < start)
        {
            throw new JsonException("QQ Music returned a non-JSON response.");
        }

        return JsonDocument.Parse(body[start..(end + 1)]);
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
