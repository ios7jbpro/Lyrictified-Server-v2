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

    public async Task<IReadOnlyList<ProviderTrack>> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var query = !string.IsNullOrWhiteSpace(request.Song)
            ? $"track_name={Uri.EscapeDataString(request.Song)}&artist_name={Uri.EscapeDataString(request.Artist ?? "")}"
            : $"q={Uri.EscapeDataString(request.ProviderQuery)}";
        var tracks = await SearchAsync(query, cancellationToken);
        if (tracks.Count == 0 && !string.IsNullOrWhiteSpace(request.Song))
        {
            tracks = await SearchAsync($"q={Uri.EscapeDataString(request.ProviderQuery)}", cancellationToken);
        }

        return tracks;
    }

    public Task<string?> DownloadAsync(ProviderTrack track, CancellationToken cancellationToken) => Task.FromResult(track.Lyrics);

    private async Task<IReadOnlyList<ProviderTrack>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"https://lrclib.net/api/search?{query}", cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var tracks = await JsonSerializer.DeserializeAsync<List<LrclibApiTrack>>(stream, JsonOptions, cancellationToken)
            ?? throw new JsonException("LRCLIB returned no search result list.");
        return tracks.Where(track => track.Id > 0 && !track.Instrumental && LyricsProviderHelper.HasTimestamps(track.SyncedLyrics))
            .Select(track => new ProviderTrack(track.Id.ToString(),
                new TrackIdentity(string.IsNullOrWhiteSpace(track.TrackName) ? track.Name : track.TrackName,
                    track.ArtistName, [track.AlbumName], track.Duration), Lyrics: track.SyncedLyrics))
            .ToArray();
    }
}
