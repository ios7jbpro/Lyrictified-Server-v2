using System.Net;
using System.Text;
using System.Text.Json;

namespace Lyrictified.Server;

public sealed class QqMusicProvider(HttpClient httpClient, LyrictifiedSettings settings) : ILyricsProvider
{
    private sealed record Hit(string Mid, string Title, string Artist, string Album, double? Duration);

    public string Source => "qq";

    public bool Enabled => settings.EnableQqMusicSearch;

    public async Task<LyricsCandidate?> FindAsync(string title, string artist, string query, CancellationToken cancellationToken)
    {
        var hits = await SearchAsync(query, cancellationToken);
        foreach (var hit in LyricsProviderHelper.Rank(hits, h => h.Title, h => h.Artist, title, artist).Take(3))
        {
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

            hits.Add(new Hit(mid, name, artists.Length == 0 ? "Unknown" : artists, GetString(item, "albumname"), duration));
        }

        return hits;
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
