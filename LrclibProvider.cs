using System.Text.Json;

namespace Lyrictified.Server;

public sealed class LrclibProvider(HttpClient httpClient) : ILyricsProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public string Source => "lrclib";

    public bool Enabled => true;

    public async Task<LyricsCandidate?> FindAsync(string title, string artist, string query, CancellationToken cancellationToken)
    {
        var response = await httpClient.GetAsync($"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"LRCLIB search failed with status {response.StatusCode}");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        var tracks = JsonSerializer.Deserialize<List<LrclibApiTrack>>(json, JsonOptions);
        var best = tracks?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.SyncedLyrics));
        if (best is null)
        {
            return null;
        }

        return new LyricsCandidate(best.Name, best.ArtistName, best.AlbumName, best.Duration, best.SyncedLyrics!);
    }
}
