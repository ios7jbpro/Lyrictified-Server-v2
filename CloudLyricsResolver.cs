using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;

namespace Lyrictified.Server;

internal sealed record LyricsResolution(IReadOnlyList<SearchResult> Results, bool Incomplete = false);

internal sealed class CloudLyricsResolver(
    IEnumerable<ILyricsProvider> providers,
    IMusicMetadata metadata,
    LyricsIndex index,
    CloudLyricsDownloads downloads,
    ILogger<CloudLyricsResolver> logger)
{
    private static readonly string[] Priority = ["qq", "kugou", "lrclib"];
    private static readonly TimeSpan SearchDeadline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MetadataDeadline = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DownloadDeadline = TimeSpan.FromSeconds(3);

    public async Task<LyricsResolution> ResolveAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var queries = request.Song is { } title && TrackMatcher.BilingualParts(title) is { } aliases
            ? aliases.Select(alias => request with { Song = alias.Trim() }).ToArray()
            : [request];
        var searches = await Task.WhenAll(providers.Where(provider => provider.Enabled && Priority.Contains(provider.Source))
            .OrderBy(provider => Array.IndexOf(Priority, provider.Source))
            .Select(provider => SearchProviderAsync(provider, queries, cancellationToken)));

        var recordings = await TryAsync("MusicBrainz", "search", MetadataDeadline,
            token => metadata.SearchAsync(request, token), cancellationToken);
        var anchors = FindAnchors(request, recordings ?? []);
        var peers = searches.Where(search => search.Tracks is not null)
            .SelectMany(search => search.Tracks!.Select(track => (search.Provider.Source, track.Identity))).ToArray();
        var incomplete = recordings is null || searches.Any(search => search.Incomplete);

        foreach (var (provider, tracks, _) in searches)
        {
            if (tracks is null)
            {
                continue;
            }

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(DownloadDeadline);
            var ranked = Rank(request, tracks, anchors, peers, provider.Source).ToArray();
            if (ranked.Length == 0 && CanonicalQuery(request, anchors) is { } canonical
                && !queries.Any(query => TrackMatcher.SameText(query.ProviderQuery, canonical.ProviderQuery)))
            {
                var retry = await TryAsync(provider.Source, "canonical search", token => provider.SearchAsync(canonical, token),
                    budget.Token, cancellationToken);
                incomplete |= retry is null;
                ranked = Rank(request, retry ?? [], anchors, peers, provider.Source).ToArray();
            }

            // Keep trying other matched candidates if this track has no word-synced lyric or cannot be downloaded.
            foreach (var (track, score) in ranked.Take(3))
            {
                if (budget.IsCancellationRequested)
                {
                    incomplete = true;
                    break;
                }

                var attempt = await TryAsync(provider.Source, "lyric download", async token =>
                    new DownloadAttempt(await provider.DownloadAsync(track, token)), budget.Token, cancellationToken);
                if (attempt is null)
                {
                    incomplete = true;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(attempt.Lyrics))
                {
                    continue;
                }

                var format = provider.Source == "lrclib" ? "lrc" : "ttml";
                if (downloads.Store(provider.Source, track, format, attempt.Lyrics, score) is { } result)
                {
                    logger.LogInformation("Resolved lyrics from {Source} for {Artist} - {Title}", provider.Source, result.Artist, result.Title);
                    return new LyricsResolution([result]);
                }
                incomplete = true;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var local = index.Search(request);
        return new LyricsResolution(local, local.Count == 0 && incomplete);
    }

    private async Task<ProviderSearch> SearchProviderAsync(ILyricsProvider provider, IReadOnlyList<SearchRequest> queries,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(SearchDeadline);
        var results = await Task.WhenAll(queries.Select(query => TryAsync(provider.Source, "search",
            token => provider.SearchAsync(query, token), budget.Token, cancellationToken)));
        var tracks = results.All(result => result is null) ? null : results.SelectMany(result => result ?? []).ToArray();
        return new ProviderSearch(provider, tracks, results.Any(result => result is null));
    }

    private static (TrackIdentity Track, TrackMatcher.Match Match)[] FindAnchors(SearchRequest request, IReadOnlyList<TrackIdentity> tracks)
    {
        var ranked = tracks.Select(track => (Track: track, Match: TrackMatcher.CompareRequest(request, track)))
            .Where(entry => entry.Match.Score > 0).OrderByDescending(entry => entry.Match.Score).ToArray();
        if (ranked.Length == 0)
        {
            return [];
        }

        // Give equivalent high-scoring releases a chance. The first MusicBrainz hit alone is not a reliable duration anchor.
        return ranked.Where(entry => entry.Match.Score >= ranked[0].Match.Score - 6).ToArray();
    }

    private static SearchRequest? CanonicalQuery(SearchRequest request, (TrackIdentity Track, TrackMatcher.Match Match)[] anchors)
    {
        if (anchors.Length == 0 || !(anchors[0].Match.HasArtist || anchors[0].Match.HasAlbum)
            || anchors.Any(anchor => !TrackMatcher.SameText(anchors[0].Track.Title, anchor.Track.Title)
                || !TrackMatcher.SameText(anchors[0].Track.Artist, anchor.Track.Artist)))
        {
            return null;
        }

        var track = anchors[0].Track;
        var canonical = request with { Song = track.Title, Artist = track.Artist, Query = null };
        return TrackMatcher.SameText(request.ProviderQuery, canonical.ProviderQuery) ? null : canonical;
    }

    private static IEnumerable<(ProviderTrack Track, int Score)> Rank(SearchRequest request, IReadOnlyList<ProviderTrack> tracks,
        (TrackIdentity Track, TrackMatcher.Match Match)[] anchors, (string Source, TrackIdentity Identity)[] peers, string source)
    {
        var hasFirmAnchor = anchors.Any(anchor => !anchor.Match.Fuzzy && (anchor.Match.HasArtist || anchor.Match.HasAlbum)
            && anchor.Track.Duration is > 0);
        var hasRequestedRelease = anchors.Any(anchor => !anchor.Match.Fuzzy && anchor.Match.HasAlbum && anchor.Track.Duration is > 0);
        return tracks.Where(track => TrackMatcher.MatchesConstraints(request, track.Identity))
            .Select(track =>
            {
                var direct = TrackMatcher.CompareRequest(request, track.Identity);
                var verified = anchors.FirstOrDefault(anchor => TrackMatcher.SameRecording(anchor.Track, track.Identity));
                if (verified.Track is not null)
                {
                    var timing = TrackMatcher.CloseDuration(verified.Track.Duration, track.Identity.Duration) ? 20 : 0;
                    return (Track: track, Score: Math.Max(direct.Score, verified.Match.Score - 12) + timing + 50);
                }
                if (direct.Score == 0)
                {
                    return (Track: track, Score: 0);
                }

                var corroborated = peers.Any(peer => peer.Source != source
                    && TrackMatcher.CloseDuration(peer.Identity.Duration, track.Identity.Duration)
                    && TrackMatcher.SameRecording(peer.Identity, track.Identity));
                // If MusicBrainz can't confirm a track, a strong direct hit can still work. Don't ignore a well-supported
                // canonical recording in order to return an uncorroborated alternate duration or a fuzzy title.
                var conflicts = hasFirmAnchor && track.Identity.Duration is > 0 && anchors.All(anchor =>
                    TrackMatcher.ConflictingDuration(track.Identity.Duration, anchor.Track.Duration));
                var supportedTypo = corroborated || (direct.HasAlbum && TrackMatcher.CloseDuration(request.Duration, track.Identity.Duration));
                return (Track: track, Score: (direct.Fuzzy && !supportedTypo) || (conflicts && (hasRequestedRelease || !corroborated)) ? 0 : direct.Score);
            })
            .Where(entry => entry.Score > 0)
            .OrderByDescending(entry => entry.Score)
            .DistinctBy(entry => entry.Track.Id);
    }

    private async Task<T?> TryAsync<T>(string source, string phase, TimeSpan timeout, Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken) where T : class
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout);
        return await TryAsync(source, phase, operation, budget.Token, cancellationToken);
    }

    private async Task<T?> TryAsync<T>(string source, string phase, Func<CancellationToken, Task<T>> operation,
        CancellationToken deadline, CancellationToken requestAborted) where T : class
    {
        try
        {
            return await operation(deadline);
        }
        catch (Exception exception) when (!requestAborted.IsCancellationRequested)
        {
            logger.LogWarning("{Source} {Phase} unavailable: {Message}", source, phase, exception.Message);
            return null;
        }
    }

    private sealed record DownloadAttempt(string? Lyrics);
    private sealed record ProviderSearch(ILyricsProvider Provider, IReadOnlyList<ProviderTrack>? Tracks, bool Incomplete);
}

internal sealed record CloudLyricsDownload(byte[] Content, string Format, string FileName);

internal sealed class CloudLyricsDownloads : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 64 * 1024 * 1024 });

    public SearchResult? Store(string source, ProviderTrack track, string format, string lyrics, int score)
    {
        var content = Encoding.UTF8.GetBytes(lyrics);
        if (content.Length > 1024 * 1024)
        {
            return null;
        }

        var identity = track.Identity;
        var fingerprint = Convert.ToHexString(SHA256.HashData(content));
        var id = $"{source}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{track.Id}:{fingerprint}")))[..24]}";
        var fileName = SafeName($"{identity.Artist} - {identity.Title}") + $".{format}";
        _cache.Set(id, new CloudLyricsDownload(content, format, fileName),
            new MemoryCacheEntryOptions().SetSize(content.Length + 512).SetAbsoluteExpiration(TimeSpan.FromMinutes(30)));
        return Find(id) is null ? null : new SearchResult(id, identity.Title, identity.Artist, identity.Album, format,
            $"{source}/{fileName}", 0, [], false, false, "", 0, score);
    }

    public CloudLyricsDownload? Find(string id) => _cache.Get<CloudLyricsDownload>(id.ToLowerInvariant());

    private static string SafeName(string name)
    {
        var safe = string.Concat(name.EnumerateRunes().Take(100).Select(rune =>
            Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                || (rune.IsAscii && "<>:\"/\\|?*".Contains((char)rune.Value)) ? "_" : rune.ToString()));
        return safe.Trim(' ', '.');
    }

    public void Dispose() => _cache.Dispose();
}
