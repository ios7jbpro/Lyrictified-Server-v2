using System.Text;
using System.Text.Json;

namespace Lyrictified.Server;

public sealed class KuGouProvider(HttpClient httpClient, LyrictifiedSettings settings, ILogger<KuGouProvider> logger) : ILyricsProvider
{
    private sealed record LyricsRef(string Id, string AccessKey);

    private sealed record Hit(string Hash, string Title, string Artist, string Album, double? Duration);

    public string Source => "kugou";

    public bool Enabled => settings.EnableKuGouSearch;

    public async Task<LyricsCandidate?> FindAsync(string title, string artist, string query, CancellationToken cancellationToken)
    {
        var hits = await SearchAsync(query, cancellationToken);
        foreach (var hit in LyricsProviderHelper.Rank(hits, h => h.Title, h => h.Artist, title, artist).Take(3))
        {
            var lyricsRef = await FindLyricsRefAsync(hit, cancellationToken);
            if (lyricsRef is null)
            {
                continue;
            }

            var wordSynced = await TryGetWordSyncedAsync(hit, lyricsRef, cancellationToken);
            if (wordSynced is not null)
            {
                return wordSynced;
            }

            var lyrics = await DownloadAsync(lyricsRef, "lrc", cancellationToken);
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

    private async Task<LyricsRef?> FindLyricsRefAsync(Hit hit, CancellationToken cancellationToken)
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
        return id.Length == 0 || accessKey.Length == 0 ? null : new LyricsRef(id, accessKey);
    }

    private async Task<LyricsCandidate?> TryGetWordSyncedAsync(Hit hit, LyricsRef lyricsRef, CancellationToken cancellationToken)
    {
        var format = settings.WordSyncedFormat.ToLowerInvariant();
        if (format is not ("ttml" or "elrc"))
        {
            return null;
        }

        try
        {
            var krc = await DownloadAsync(lyricsRef, "krc", cancellationToken);
            var lines = krc is null ? null : WordLyrics.ParseKrc(krc);
            if (lines is null)
            {
                return null;
            }

            return new LyricsCandidate(hit.Title, hit.Artist, hit.Album, hit.Duration,
                WordLyrics.Render(lines, format, hit.Title, hit.Artist, hit.Album), format);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("KuGou word-synced lyrics unavailable for {Title}, falling back to LRC: {Message}", hit.Title, ex.Message);
            return null;
        }
    }

    private async Task<string?> DownloadAsync(LyricsRef lyricsRef, string fmt, CancellationToken cancellationToken)
    {
        var downloadUrl = $"https://lyrics.kugou.com/download?ver=1&client=pc&fmt={fmt}&charset=utf8&id={Uri.EscapeDataString(lyricsRef.Id)}&accesskey={Uri.EscapeDataString(lyricsRef.AccessKey)}";
        using var download = await GetJsonAsync(downloadUrl, cancellationToken);

        var content = GetString(download.RootElement, "content");
        if (content.Length == 0)
        {
            return null;
        }

        try
        {
            return fmt == "krc"
                ? QrcCrypto.DecryptKrc(content)
                : Encoding.UTF8.GetString(Convert.FromBase64String(content)).TrimStart('\uFEFF').Replace("\r\n", "\n").Trim();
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
