using System.Text;
using System.Text.Json;

namespace Lyrictified.Server;

public sealed class KuGouProvider(HttpClient httpClient, LyrictifiedSettings settings) : ILyricsProvider
{
    private sealed record Hit(string Hash, string Title, string Artist, string Album, double? Duration);

    public string Source => "kugou";

    public bool Enabled => settings.EnableKuGouSearch;

    public async Task<LyricsCandidate?> FindAsync(string title, string artist, string query, CancellationToken cancellationToken)
    {
        var hits = await SearchAsync(query, cancellationToken);
        foreach (var hit in LyricsProviderHelper.Rank(hits, h => h.Title, h => h.Artist, title, artist).Take(3))
        {
            var lyrics = await GetLyricsAsync(hit, cancellationToken);
            if (LyricsProviderHelper.HasTimestamps(lyrics))
            {
                return new LyricsCandidate(hit.Title, hit.Artist, hit.Album, hit.Duration, lyrics!);
            }
        }

        return null;
    }

    private async Task<List<Hit>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        // mobilecdn.kugou.com serves a certificate for a different host name, so its API is only reachable over plain HTTP.
        var url = $"http://mobilecdn.kugou.com/api/v3/search/song?format=json&page=1&pagesize=10&showtype=1&keyword={Uri.EscapeDataString(query)}";
        using var document = await GetJsonAsync(url, cancellationToken);

        var hits = new List<Hit>();
        if (!document.RootElement.TryGetProperty("data", out var data)
            || !data.TryGetProperty("info", out var info)
            || info.ValueKind != JsonValueKind.Array)
        {
            return hits;
        }

        foreach (var item in info.EnumerateArray())
        {
            var hash = GetString(item, "hash");
            var name = GetString(item, "songname");
            if (hash.Length == 0 || name.Length == 0)
            {
                continue;
            }

            var artist = GetString(item, "singername");
            double? duration = item.TryGetProperty("duration", out var d) && d.TryGetDouble(out var seconds) ? seconds : null;
            hits.Add(new Hit(hash, name, artist.Length == 0 ? "Unknown" : artist, GetString(item, "album_name"), duration));
        }

        return hits;
    }

    private async Task<string?> GetLyricsAsync(Hit hit, CancellationToken cancellationToken)
    {
        var durationMs = hit.Duration is { } seconds ? (long)(seconds * 1000) : 0;
        var searchUrl = $"https://lyrics.kugou.com/search?ver=1&man=yes&client=pc&keyword={Uri.EscapeDataString($"{hit.Artist} - {hit.Title}")}&duration={durationMs}&hash={Uri.EscapeDataString(hit.Hash)}";
        using var search = await GetJsonAsync(searchUrl, cancellationToken);

        if (!search.RootElement.TryGetProperty("candidates", out var candidates)
            || candidates.ValueKind != JsonValueKind.Array
            || candidates.GetArrayLength() == 0)
        {
            return null;
        }

        var first = candidates[0];
        var id = first.TryGetProperty("id", out var idElement) ? idElement.ToString() : "";
        var accessKey = GetString(first, "accesskey");
        if (id.Length == 0 || accessKey.Length == 0)
        {
            return null;
        }

        var downloadUrl = $"https://lyrics.kugou.com/download?ver=1&client=pc&fmt=lrc&charset=utf8&id={Uri.EscapeDataString(id)}&accesskey={Uri.EscapeDataString(accessKey)}";
        using var download = await GetJsonAsync(downloadUrl, cancellationToken);

        var content = GetString(download.RootElement, "content");
        if (content.Length == 0)
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(content)).TrimStart('\uFEFF').Replace("\r\n", "\n").Trim();
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = (await response.Content.ReadAsStringAsync(cancellationToken)).TrimStart('\uFEFF');
        return JsonDocument.Parse(body);
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
