using System.Net;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lyrictified.Server;

public sealed partial class QqMusicProvider(HttpClient httpClient, LyrictifiedSettings settings) : ILyricsProvider
{
    public string Source => "qq";

    public bool Enabled => settings.EnableQqMusicSearch;

    public async Task<IReadOnlyList<ProviderTrack>> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var url = $"https://c.y.qq.com/soso/fcgi-bin/client_search_cp?format=json&p=1&n=15&w={Uri.EscapeDataString(request.ProviderQuery)}";
        using var document = await GetJsonAsync(url, cancellationToken);

        var root = document.RootElement;
        if (root.TryGetProperty("code", out var code) && code.ToString() != "0")
        {
            throw new JsonException($"QQ Music search reported code {code}.");
        }

        var hits = new List<ProviderTrack>();
        if (!root.TryGetProperty("data", out var data)
            || !data.TryGetProperty("song", out var song)
            || !song.TryGetProperty("list", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("QQ Music returned an unexpected search result.");
        }

        foreach (var item in list.EnumerateArray())
        {
            var name = WebUtility.HtmlDecode(GetString(item, "songname"));
            if (name.Length == 0 || !item.TryGetProperty("songid", out var idElement)
                || !idElement.TryGetInt64(out var songId) || songId <= 0)
            {
                continue;
            }

            var artists = item.TryGetProperty("singer", out var singers) && singers.ValueKind == JsonValueKind.Array
                ? string.Join(", ", singers.EnumerateArray().Select(s => GetString(s, "name")).Where(n => n.Length > 0))
                : "";
            double? duration = item.TryGetProperty("interval", out var interval) && interval.TryGetDouble(out var seconds) ? seconds : null;

            hits.Add(new ProviderTrack(songId.ToString(CultureInfo.InvariantCulture), new TrackIdentity(name,
                WebUtility.HtmlDecode(artists), [WebUtility.HtmlDecode(GetString(item, "albumname"))], duration,
                [WebUtility.HtmlDecode(GetString(item, "songorig"))])));
        }

        return hits;
    }

    [GeneratedRegex(@"<content\b[^>]*>\s*<!\[CDATA\[(?<hex>[0-9A-Fa-f]+)\]\]>\s*</content>")]
    private static partial Regex ContentRegex();

    [GeneratedRegex("LyricContent=\"(?<content>.*?)\"\\s*/>", RegexOptions.Singleline)]
    private static partial Regex LyricContentRegex();

    public async Task<string?> DownloadAsync(ProviderTrack track, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://c.y.qq.com/qqmusic/fcgi-bin/lyric_download.fcg")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["version"] = "15",
                ["miniversion"] = "82",
                ["lrctype"] = "4",
                ["musicid"] = track.Id
            })
        };
        request.Headers.Referrer = new Uri("https://c.y.qq.com/");

        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        // QQ's envelope is not always well-formed XML.
        var contentMatch = ContentRegex().Match(body);
        if (!contentMatch.Success)
        {
            return null;
        }

        var decrypted = QrcCrypto.DecryptQrc(contentMatch.Groups["hex"].Value);
        var lyricMatch = LyricContentRegex().Match(decrypted);
        var qrc = WebUtility.HtmlDecode(lyricMatch.Success ? lyricMatch.Groups["content"].Value : decrypted);
        var lines = WordLyrics.ParseQrc(qrc);
        var identity = track.Identity;
        return lines is null ? null : WordLyrics.Render(lines, "ttml", identity.Title, identity.Artist, identity.Album);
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
