using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lyrictified.Server;

internal sealed record CloudLyricsDownload(byte[] Content, string Format, string FileName);

internal sealed class SavedCloudLyrics(LyrictifiedSettings settings, ILogger<SavedCloudLyrics> logger)
{
    // Positions 1–3 are permanent public ID prefixes 01–03, not provider priority.
    // Keep the legacy storage filenames and the 16-digit local ID namespace unchanged.
    private static readonly string[] Sources = ["qq", "kugou", "lrclib"];
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static string SearchKey(SearchRequest request)
    {
        // Match equivalent requests without conflating different versions, constraints, or free-text vs fielded searches.
        static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null
            : string.Join(' ', value.Normalize(NormalizationForm.FormKC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

        return Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            query = Normalize(request.Query),
            song = Normalize(request.Song),
            artist = Normalize(request.Artist),
            album = Normalize(request.Album),
            duration = request.Duration
        }));
    }

    public SearchResult? FindMatch(string key, SearchRequest request)
    {
        var entry = Read<SavedMatch>(MatchPath(key));
        var recording = entry?.MusicBrainzRecording;
        // Instrumental notices saved by earlier versions are not lyrics, so look those songs up again.
        if (entry?.Result is null || entry.Track is null || FindDownload(entry.Result.Id) is not { } download
            || WordLyrics.IsInstrumentalNotice(Encoding.UTF8.GetString(download.Content))
            || !TrackMatcher.MatchesConstraints(request, entry.Track, recording))
        {
            return null;
        }

        // Recheck the request against the saved recording evidence instead of repeating the network lookups.
        var matches = recording is not null
            ? TrackMatcher.CompareRequest(request, recording).Score > 0 && TrackMatcher.SameRecording(recording, entry.Track)
            : TrackMatcher.CompareRequest(request, entry.Track).Score > 0;
        return matches ? ForClient(entry) : null;
    }

    public SearchResult? Save(string key, string source, ProviderTrack track, string format, string lyrics, int score, TrackIdentity? recording)
    {
        var content = Encoding.UTF8.GetBytes(lyrics);
        if (content.Length > 1024 * 1024)
        {
            logger.LogWarning("Refusing to save oversized lyrics from {Source}", source);
            return null;
        }

        var id = $"{source}-{Hash(Encoding.UTF8.GetBytes($"{track.Id}:{Convert.ToHexString(SHA256.HashData(content))}"))[..24]}";
        var identity = track.Identity;
        var fileName = SafeName($"{identity.Artist} - {identity.Title}") + $".{format}";
        var result = new SearchResult(id, identity.Title, identity.Artist, identity.Album, format, $"{source}/{fileName}", 0, [], false, false, "", 0, score);
        var path = DownloadPath(id);
        if (path is null)
        {
            return null;
        }

        var entry = new SavedMatch(result, identity, recording);
        try
        {
            // Publish the lyric first so an observable match always has a download.
            if (!File.Exists(path))
            {
                WriteAtomic(path, new CloudLyricsDownload(content, format, fileName));
            }
            WriteAtomic(MatchPath(key), entry);
            return ForClient(entry);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Unable to save cloud lyrics {Id} in {Directory}", id, settings.SavedLyricsDirectory);
            return null;
        }
    }

    public CloudLyricsDownload? FindDownload(string id) => DownloadPath(id) is { } path
        && Read<CloudLyricsDownload>(path) is { Content.Length: > 0, Format: "ttml" or "lrc" } download ? download : null;

    private string MatchPath(string key) => Path.Combine(settings.SavedLyricsDirectory, "searches", key + ".json");

    private static SearchResult ForClient(SavedMatch entry)
    {
        var id = entry.Result.Id;
        var separator = id.IndexOf('-');
        if (separator > 0)
        {
            var source = Array.IndexOf(Sources, id[..separator].ToLowerInvariant());
            id = $"{source + 1:x2}{id[(separator + 1)..].ToLowerInvariant()}";
        }
        return entry.Result with { Id = id, Artist = ArtistNames.ForDisplay(entry.Track, entry.MusicBrainzRecording) };
    }

    private string? DownloadPath(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        id = id.ToLowerInvariant();
        if (id.Length == 26 && id[0] == '0' && id[1] >= '1' && id[1] < '1' + Sources.Length)
        {
            id = $"{Sources[id[1] - '1']}-{id[2..]}";
        }

        var separator = id.IndexOf('-');
        return separator > 0 && Sources.Contains(id[..separator], StringComparer.Ordinal) && id.Length == separator + 25
            && id.AsSpan(separator + 1).IndexOfAnyExcept("0123456789abcdef") < 0
            ? Path.Combine(settings.SavedLyricsDirectory, "lyrics", id + ".json") : null;
    }

    private T? Read<T>(string path) where T : class
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, JsonOptions);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(exception, "Unable to read saved cloud lyric file {Path}", path);
            return null;
        }
    }

    private static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = File.Create(temporaryPath))
            {
                JsonSerializer.Serialize(stream, value, JsonOptions);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string SafeName(string name)
    {
        var safe = string.Concat(name.EnumerateRunes().Take(100).Select(rune =>
            Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                || (rune.IsAscii && "<>:\"/\\|?*".Contains((char)rune.Value)) ? "_" : rune.ToString()));
        return safe.Trim(' ', '.');
    }

    private sealed record SavedMatch(SearchResult Result, TrackIdentity Track, TrackIdentity? MusicBrainzRecording);
}
