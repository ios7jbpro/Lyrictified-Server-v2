using System.Collections.Concurrent;

namespace Lyrictified.Server;

public sealed class LrclibSearchService
{
    private static readonly TimeSpan RecentSearchWindow = TimeSpan.FromMinutes(10);

    private readonly IEnumerable<ILyricsProvider> _providers;
    private readonly LrclibCacheStore _cacheStore;
    private readonly LyricsIndex _index;
    private readonly ILogger<LrclibSearchService> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentSearches = new();

    public LrclibSearchService(
        IEnumerable<ILyricsProvider> providers,
        LrclibCacheStore cacheStore,
        LyricsIndex index,
        ILogger<LrclibSearchService> logger)
    {
        _providers = providers;
        _cacheStore = cacheStore;
        _index = index;
        _logger = logger;
    }

    public void TriggerBackgroundSearch(SearchRequest request)
    {
        var query = BuildSearchQuery(request);
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }

        var key = LyricsIndex.Normalize(query);
        var now = DateTimeOffset.UtcNow;
        foreach (var stale in _recentSearches.Where(entry => now - entry.Value > RecentSearchWindow))
        {
            _recentSearches.TryRemove(stale.Key, out _);
        }

        if (!_recentSearches.TryAdd(key, now))
        {
            return;
        }

        foreach (var provider in _providers.Where(provider => provider.Enabled))
        {
            _ = Task.Run(async () => await SearchAndCacheAsync(provider, query, request));
        }
    }

    private static string BuildSearchQuery(SearchRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Song) && !string.IsNullOrWhiteSpace(request.Artist))
        {
            return $"{request.Artist} {request.Song}";
        }

        if (!string.IsNullOrWhiteSpace(request.Query))
        {
            return request.Query;
        }

        if (!string.IsNullOrWhiteSpace(request.Song))
        {
            return request.Song;
        }

        return "";
    }

    private async Task SearchAndCacheAsync(ILyricsProvider provider, string query, SearchRequest originalRequest)
    {
        var source = provider.Source;

        try
        {
            _logger.LogInformation("Starting {Source} background search for query: {Query}", source, query);

            var title = originalRequest.Song ?? originalRequest.Query ?? "";
            var artist = originalRequest.Artist ?? "";

            if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(artist))
            {
                if (_cacheStore.IsAlreadyCachedOrIndexed(title, artist, _index, source))
                {
                    _logger.LogInformation("{Source} search skipped for {Artist} - {Title}: already cached or indexed", source, artist, title);
                    return;
                }
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var candidate = await provider.FindAsync(title, artist, query, timeout.Token);
            if (candidate is null)
            {
                _logger.LogInformation("No {Source} synced lyrics for query: {Query}", source, query);
                return;
            }

            if (_cacheStore.IsAlreadyCachedOrIndexed(candidate.Title, candidate.Artist, _index, source))
            {
                _logger.LogInformation("{Source} search skipped for {Artist} - {Title}: already cached or indexed after search", source, candidate.Artist, candidate.Title);
                return;
            }

            var album = string.IsNullOrWhiteSpace(candidate.Album) ? "Singles" : candidate.Album;
            var cached = _cacheStore.Add(
                candidate.Title,
                candidate.Artist,
                album,
                candidate.Duration,
                candidate.Format,
                candidate.Lyrics,
                query,
                source);

            if (cached is not null)
            {
                _logger.LogInformation("{Source} cache successful: {TrackId} ({Artist} - {Title})", source, cached.Id, cached.Artist, cached.Title);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Source} background search failed for query: {Query}", source, query);
        }
    }
}
