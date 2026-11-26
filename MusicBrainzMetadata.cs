using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Lyrictified.Server;

internal interface IMusicMetadata
{
    Task<IReadOnlyList<TrackIdentity>> SearchAsync(SearchRequest request, CancellationToken cancellationToken);
}

internal sealed class MusicBrainzMetadata(HttpClient httpClient) : IMusicMetadata, IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 1_000 });
    private readonly SemaphoreSlim _rateGate = new(1);
    private long? _lastRequest;

    public async Task<IReadOnlyList<TrackIdentity>> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var query = BuildQuery(request);
        if (_cache.TryGetValue(query, out IReadOnlyList<TrackIdentity>? tracks))
        {
            return tracks!;
        }

        // The public MusicBrainz service requests at most one call per second per application.
        await _rateGate.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue(query, out tracks))
            {
                return tracks!;
            }

            if (_lastRequest is { } last)
            {
                var wait = TimeSpan.FromMilliseconds(1050) - Stopwatch.GetElapsedTime(last);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken);
                }
            }

            _lastRequest = Stopwatch.GetTimestamp();
            using var response = await httpClient.GetAsync(
                $"https://musicbrainz.org/ws/2/recording/?query={Uri.EscapeDataString(query)}&fmt=json&limit=25", cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("recordings", out var recordings) || recordings.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("MusicBrainz returned an unexpected recording result.");
            }

            tracks = recordings.EnumerateArray().Select(ReadRecording)
                .Where(track => track.Title.Length > 0 && track.Artist.Length > 0).ToArray();
            _cache.Set(query, tracks, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(
                tracks.Count == 0 ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(1)));
            return tracks;
        }
        finally
        {
            _rateGate.Release();
        }
    }

    private static string BuildQuery(SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Song))
        {
            var terms = (request.Query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(20).Select(Escape);
            var query = string.Join(" AND ", terms.Select(term => $"(recording:\"{term}\" OR artist:\"{term}\" OR alias:\"{term}\")"));
            return string.IsNullOrWhiteSpace(request.Artist) ? query : $"{query} AND artist:\"{Escape(request.Artist)}\"";
        }

        var titles = TrackMatcher.TitleVariants(request.Song).Select(title => title.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var clauses = string.Join(" OR ", titles.Select(title => $"recording:\"{Escape(title)}\" OR alias:\"{Escape(title)}\""));
        var artist = string.IsNullOrWhiteSpace(request.Artist) ? "" : $" AND artist:\"{Escape(request.Artist.Trim())}\"";
        var words = titles.Last().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (artist.Length > 0 && words.Length is > 0 and <= 8 && words.Any(CanFuzz))
        {
            var fuzzy = string.Join(" AND ", words.Select(word => CanFuzz(word)
                ? $"recording:{Escape(word)}~1" : $"recording:\"{Escape(word)}\""));
            clauses = $"({clauses})^4 OR ({fuzzy})";
        }
        // Prefer the supplied release without excluding the same recording on another release.
        var album = string.IsNullOrWhiteSpace(request.Album) ? "" : $" OR (({clauses}) AND release:\"{Escape(request.Album.Trim())}\")^3";
        return $"(({clauses}){album}){artist}";
    }

    private static bool CanFuzz(string word) => word.Length is >= 5 and <= 40 && word.All(char.IsAsciiLetter);

    private static string Escape(string value) => string.Concat(value.Select(character =>
        "+-&|!(){}[]^\"~*?:\\/".Contains(character) ? $"\\{character}" : character.ToString()));

    private static TrackIdentity ReadRecording(JsonElement recording)
    {
        var artists = Array(recording, "artist-credit").Select(ReadArtist).Where(credit => credit.Name.Length > 0).ToArray();
        var releases = Array(recording, "releases").ToArray();
        var albums = releases.Select(release => Text(release, "title")).Where(title => title.Length > 0).Distinct().ToArray();
        var aliases = Array(recording, "aliases").Select(alias => Text(alias, "name"))
            .Concat(releases.SelectMany(release => Array(release, "media"))
                .SelectMany(medium => Array(medium, "track")).Select(track => Text(track, "title")))
            .Where(title => title.Length > 0).Distinct().ToArray();
        double? duration = recording.TryGetProperty("length", out var length) && length.ValueKind == JsonValueKind.Number
            && length.TryGetInt32(out var milliseconds) && milliseconds > 0 ? milliseconds / 1000.0 : null;
        return new TrackIdentity(Text(recording, "title"), string.Join(", ", artists.Select(credit => credit.Name)), albums, duration,
            aliases, Text(recording, "disambiguation"), artists);
    }

    private static ArtistCredit ReadArtist(JsonElement credit)
    {
        var name = Text(credit, "name");
        if (!credit.TryGetProperty("artist", out var artist) || artist.ValueKind != JsonValueKind.Object)
        {
            return new ArtistCredit(name, []);
        }

        var canonical = Text(artist, "name");
        var sorted = Text(artist, "sort-name");
        var comma = sorted.IndexOf(", ", StringComparison.Ordinal);
        if (comma > 0 && sorted.LastIndexOf(',') == comma)
        {
            sorted = $"{sorted[(comma + 2)..]} {sorted[..comma]}";
        }
        var names = Array(artist, "aliases").Where(alias => Text(alias, "type") == "Artist name")
            .Select(alias => Text(alias, "name")).Prepend(sorted).Prepend(canonical)
            .Where(alias => alias.Any(char.IsLetter) && alias != name).Distinct().ToArray();
        return new ArtistCredit(name.Length > 0 ? name : canonical, names);
    }

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    public void Dispose()
    {
        _cache.Dispose();
        _rateGate.Dispose();
        httpClient.Dispose();
    }
}
