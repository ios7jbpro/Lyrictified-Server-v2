using System.Net;
using System.Text.Json;

namespace Lyrictified.Server;

public sealed class KuGouProvider(HttpClient httpClient, LyrictifiedSettings settings) : ILyricsProvider
{
    private sealed record LyricsRef(string Id, string AccessKey);

    public string Source => "kugou";

    public bool Enabled => settings.EnableKuGouSearch;

    public async Task<string?> DownloadAsync(ProviderTrack track, CancellationToken cancellationToken)
    {
        var lyricsRef = await FindLyricsRefAsync(track, cancellationToken);
        if (lyricsRef is null)
        {
            return null;
        }

        var downloadUrl = $"https://lyrics.kugou.com/download?ver=1&client=pc&fmt=krc&charset=utf8&id={Uri.EscapeDataString(lyricsRef.Id)}&accesskey={Uri.EscapeDataString(lyricsRef.AccessKey)}";
        using var download = await GetJsonAsync(downloadUrl, cancellationToken);
        var content = GetString(download.RootElement, "content");
        var lines = content.Length == 0 ? null : WordLyrics.ParseKrc(QrcCrypto.DecryptKrc(content));
        var identity = track.Identity;
        return lines is null ? null : WordLyrics.Render(lines, "ttml", identity.Title, identity.Artist, identity.Album);
    }

    public async Task<IReadOnlyList<ProviderTrack>> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        // mobilecdn.kugou.com serves a certificate for a different host name, so its API is only reachable over plain HTTP.
        var url = $"http://mobilecdn.kugou.com/api/v3/search/song?format=json&page=1&pagesize=15&showtype=1&keyword={Uri.EscapeDataString(request.ProviderQuery)}";
        using var document = await GetJsonAsync(url, cancellationToken);

        var root = document.RootElement;
        if (root.TryGetProperty("status", out var status) && status.ToString() != "1")
        {
            throw new JsonException($"KuGou search reported status {status}.");
        }

        var hits = new List<ProviderTrack>();
        if (!root.TryGetProperty("data", out var data)
            || !data.TryGetProperty("info", out var info)
            || info.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("KuGou returned an unexpected search result.");
        }

        foreach (var item in info.EnumerateArray())
        {
            var hash = GetString(item, "hash");
            var name = WebUtility.HtmlDecode(GetString(item, "songname"));
            if (hash.Length == 0 || name.Length == 0)
            {
                continue;
            }

            var artist = GetString(item, "singername");
            double? duration = item.TryGetProperty("duration", out var d) && d.TryGetDouble(out var seconds) ? seconds : null;
            hits.Add(new ProviderTrack(hash, new TrackIdentity(name, WebUtility.HtmlDecode(artist),
                [WebUtility.HtmlDecode(GetString(item, "album_name"))], duration)));
        }

        return hits;
    }

    private async Task<LyricsRef?> FindLyricsRefAsync(ProviderTrack track, CancellationToken cancellationToken)
    {
        var identity = track.Identity;
        var durationMs = identity.Duration is { } seconds ? (long)(seconds * 1000) : 0;
        var searchUrl = $"https://lyrics.kugou.com/search?ver=1&man=yes&client=pc&keyword={Uri.EscapeDataString($"{identity.Artist} - {identity.Title}")}&duration={durationMs}&hash={Uri.EscapeDataString(track.Id)}";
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
        return id.Length == 0 || accessKey.Length == 0 ? null : new LyricsRef(id, accessKey);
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
