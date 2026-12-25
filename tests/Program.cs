using System.Net;
using System.Text.Json;
using Lyrictified.Server;
using Microsoft.Extensions.Logging.Abstractions;

var folder = Directory.CreateTempSubdirectory("lyrictified-tests-");
try
{
    var index = new LyricsIndex(new LyrictifiedSettings { LyricsDirectory = folder.FullName, CatalogPath = Path.Combine(folder.FullName, "catalog.json") },
        NullLogger<LyricsIndex>.Instance);
    var albumFolder = Directory.CreateDirectory(Path.Combine(folder.FullName, "Fleetwood Mac", "Rumours"));
    File.WriteAllText(Path.Combine(albumFolder.FullName, "The Chain.lrc"), "[00:00.00]local test lyrics");
    index.Refresh();

    var chain = new TrackIdentity("The Chain", "Fleetwood Mac", ["Rumours"], 271);
    var request = new SearchRequest(null, "The Chain", "Fleetwood Mac", "Rumours", 10);
    var qq = new FakeProvider("qq", [new("wrong", chain with { Title = "The Chain (Live)" }), new("right", chain)], "<tt>QQ</tt>");
    var kugou = new FakeProvider("kugou", [new("kg", chain)], "<tt>KuGou</tt>");
    var lrclib = new FakeProvider("lrclib", [new("lrc", chain)], "[00:00.00]LRCLIB");
    var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    qq.BeforeSearch = async _ => { began.SetResult(); await slow.Task; };
    var metadata = new FakeMetadata([chain]);
    var firstArchive = NewArchive();
    var pending = Resolver(metadata, firstArchive, lrclib, kugou, qq).ResolveAsync(request, default);
    await began.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(lrclib.Searches == 1 && kugou.Searches == 1 && metadata.Searches == 0 && !pending.IsCompleted,
        "All provider searches start before metadata, which waits for the slowest provider.");
    slow.SetResult();
    var result = (await pending).Results.Single();
    Check(IsCloudId(result) && From(result, "qq") && result.Format == "ttml" && qq.Downloads.SequenceEqual(["right"]),
        "A slow QQ match wins, but a live version is not downloaded.");
    Check(firstArchive.FindDownload(result.Id)?.Content.SequenceEqual("<tt>QQ</tt>"u8.ToArray()) == true, "Raw id serves the exact selected TTML.");

    qq.BeforeSearch = null;
    qq.Lyrics = null;
    Check(From((await Resolve(request, metadata, qq, kugou, lrclib)).Results.Single(), "kugou"), "No QQ TTML falls back to KuGou.");
    kugou.Lyrics = null;
    Check((await Resolve(request, metadata, qq, kugou, lrclib)).Results.Single().Format == "lrc", "No cloud TTML falls back to LRCLIB LRC.");
    Check((await Resolve(request, metadata, qq, kugou)).Results.Single().Id.Length == 16, "Matching local album is last resort.");

    var bilingual = new TrackIdentity("夜に駆ける (Yoru ni Kakeru)", "YOASOBI", ["THE BOOK"], 263);
    var transliterated = new SearchRequest(null, "Yoru ni Kakeru", "YOASOBI", null, 10);
    var canonicalLrc = new FakeProvider("lrclib", [], "[00:00.00]canonical")
    {
        Find = req => req.Song == bilingual.Title ? [new("canonical", bilingual with { Title = "夜に駆ける" })] : []
    };
    Check((await Resolve(transliterated, new FakeMetadata([bilingual]), canonicalLrc)).Results.Count == 1
        && canonicalLrc.Searches == 2, "Metadata alias triggers a retry using the canonical title.");
    const string rayJapanese = "ray (超かぐや姫！ Version)";
    const string rayEnglish = "ray (Cosmic Princess Kaguya! Version)";
    var rayRequest = new SearchRequest(null, $"{rayJapanese} - {rayEnglish}", null, null, 10);
    var ray = new TrackIdentity("ray (超かぐや姫! Ver.)", "夏吉ゆうこ、早見沙織", [], 301);
    Check(TrackMatcher.CompareRequest(rayRequest, ray with { Title = rayEnglish }).Score > 0,
        "A translated version label matches either side of a bilingual title.");
    var rayQueries = new List<string?>();
    var rayProvider = new FakeProvider("kugou", [], "<tt>ray</tt>")
    {
        Find = query =>
        {
            rayQueries.Add(query.Song);
            return query.Song switch
            {
                rayJapanese => [new("ordinary", ray with { Title = "ray", Artist = "BUMP OF CHICKEN" }), new("version", ray)],
                rayEnglish => throw new HttpRequestException("test alias lookup failure"),
                _ => []
            };
        }
    };
    var rayResult = await Resolve(rayRequest, new FakeMetadata([]), rayProvider);
    Check(rayQueries.SequenceEqual([rayJapanese, rayEnglish]) && rayProvider.Downloads.SequenceEqual(["version"])
        && rayResult.Results.Single().Title == ray.Title, "Look up both bilingual titles separately, tolerate Ver., retain a good hit if the other alias fails, and reject regular ray.");
    const string romanizedRayArtists = "Yuko Natsuyoshi, Saori Hayami";
    Check(rayResult.Results.Single().Artist == $"{ray.Artist} ({romanizedRayArtists})"
        && TrackMatcher.CompareRequest(rayRequest with { Artist = romanizedRayArtists }, ray).Score > 0
        && TrackMatcher.CompareRequest(rayRequest with { Artist = "Yuko Natsuyoshi, Someone Else" }, ray).Score == 0,
        "Keep the original Japanese credit, attach verified romanized names, and still reject a wrong collaborator.");
    Check(TrackMatcher.CompareRequest(new SearchRequest(null, "BÉLIEVÉ (feat. Someone)", "Florence", null, 10),
        new TrackIdentity("Believe", "Florence, Someone", [], 200)).Score > 0, "Normalize accents, featured credits and leading artist credits.");
    Check(TrackMatcher.SameRecording(chain, chain with { Title = "The Chain (2011 Remaster)", Duration = 269 })
        && !TrackMatcher.SameRecording(chain, chain with { Title = "The Chain (2011 Remaster)", Duration = 355 }),
        "A remaster label alone is harmless; a conflicting duration isn't.");
    Check(!TrackMatcher.SameRecording(chain with { Artist = "Artist, First Guest" }, chain with { Artist = "Artist, Second Guest" }),
        "Different explicit featured artists are not interchangeable.");
    Check(TrackMatcher.CompareRequest(new SearchRequest("Fleetwood Mac The Chain", null, null, null, 10), chain).Score > 0,
        "Free-text title plus artist works.");
    Check(TrackMatcher.CompareRequest(new SearchRequest("Fleetwood Mac", null, null, null, 10), chain).Score == 0,
        "Artist-only free text does not select an unrelated song.");

    var typo = new SearchRequest(null, "The Chian", "Fleetwood Mac", null, 10);
    var canonicalQq = new FakeProvider("qq", [new("chain", chain)], "<tt>QQ</tt>");
    Check((await Resolve(typo, new FakeMetadata([chain]), canonicalQq)).Results.Count == 1, "Metadata corroborates a small title typo.");
    Check((await Resolve(typo, new FakeMetadata([]), canonicalQq)).Results.Count == 0, "Uncorroborated typo is not a match.");
    Check((await Resolve(typo, new FakeMetadata([]), canonicalQq, lrclib)).Results.Count == 1, "Independent providers can corroborate a typo.");
    var alternateDuration = new FakeProvider("qq", [new("alternate", chain with { Duration = 353 })], "<tt>wrong</tt>");
    Check(From((await Resolve(request, new FakeMetadata([chain]), alternateDuration, lrclib)).Results.Single(), "lrclib"),
        "MusicBrainz duration vetoes an uncorroborated alternate recording.");
    var secondAlternate = new FakeProvider("kugou", [new("alt", chain with { Duration = 353 })], "<tt>also wrong</tt>");
    Check(From((await Resolve(request, metadata, alternateDuration, secondAlternate, lrclib)).Results.Single(), "lrclib"),
        "Alternate durations cannot override a verified duration on the requested release.");
    Check(From((await Resolve(request with { Duration = 271 }, metadata, alternateDuration, lrclib)).Results.Single(), "lrclib"),
        "An explicit duration rejects a conflicting result.");

    var missing = request with { Song = "Not a real track" };
    Check(await Resolve(missing, new FakeMetadata([]), qq, lrclib) is { Results.Count: 0, Incomplete: false }, "A confirmed miss is not an outage.");
    qq.BeforeSearch = _ => throw new HttpRequestException("test upstream error");
    Check(await Resolve(missing, new FakeMetadata([]), qq, lrclib) is { Results.Count: 0, Incomplete: true }, "An upstream failure is not a confirmed miss.");
    Check(From((await Resolve(request, new FakeMetadata([], Fail: true), qq, lrclib)).Results.Single(), "lrclib"),
        "A strong direct match works when MusicBrainz and QQ are unavailable.");

    var savedSettings = new LyrictifiedSettings { SavedLyricsDirectory = Path.Combine(folder.FullName, "durable") };
    var saved = new SavedCloudLyrics(savedSettings, NullLogger<SavedCloudLyrics>.Instance);
    var detachedProvider = new FakeProvider("kugou", [new("durable", chain)], "<tt>saved</tt>");
    var allowSearchToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var searchStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    detachedProvider.BeforeSearch = token => { searchStarted.SetResult(token); return allowSearchToFinish.Task; };
    var detachedMetadata = new FakeMetadata([chain]);
    var durableResolver = Resolver(detachedMetadata, saved, detachedProvider);
    using var disconnected = new CancellationTokenSource();
    var firstClient = durableResolver.ResolveAsync(request, disconnected.Token);
    var providerToken = await searchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    disconnected.Cancel();
    try
    {
        await firstClient;
        throw new Exception("The disconnected client must stop waiting.");
    }
    catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
    Check(!providerToken.IsCancellationRequested, "The provider keeps working after the only client disconnects.");
    var secondClient = durableResolver.ResolveAsync(request with { Limit = 5 }, default);
    allowSearchToFinish.SetResult();
    var durableHit = (await secondClient).Results.Single();
    Check(detachedProvider.Searches == 1 && detachedMetadata.Searches == 1 && detachedProvider.Downloads.Count == 1,
        "A second client joins the in-flight search rather than fetching again.");

    var reopened = new SavedCloudLyrics(savedSettings, NullLogger<SavedCloudLyrics>.Instance);
    var offlineProvider = new FakeProvider("kugou", [], null) { BeforeSearch = _ => throw new HttpRequestException("test offline") };
    var offlineMetadata = new FakeMetadata([], Fail: true);
    var restarted = Resolver(offlineMetadata, reopened, offlineProvider);
    var repeated = (await restarted.ResolveAsync(request with { Song = "THE  CHAIN", Limit = 1 }, default)).Results.Single();
    Check(repeated.Id == durableHit.Id && offlineProvider.Searches == 0 && offlineMetadata.Searches == 0
        && reopened.FindDownload(repeated.Id)?.Content.SequenceEqual("<tt>saved</tt>"u8.ToArray()) == true,
        "A new resolver serves the saved match and exact raw bytes from disk without upstream calls.");
    Check(reopened.FindMatch(SavedCloudLyrics.SearchKey(request), request with { Song = "The Chain (Live)" }) is null,
        "Saved metadata cannot satisfy a different version, even if a search key points to that record.");
    Check((await restarted.ResolveAsync(request with { Artist = "Another artist" }, default)).Results.Count == 0
        && offlineProvider.Searches == 1, "A different artist cannot reuse the saved query.");

    // A pre-upgrade archive stores provider-prefixed IDs and no artist alias fields.
    const string legacyRayId = "kugou-36dfeadb8c23d5c926d3c45b";
    const string publicRayId = "0236dfeadb8c23d5c926d3c45b";
    var legacyKey = SavedCloudLyrics.SearchKey(rayRequest);
    var archiveDirectory = savedSettings.SavedLyricsDirectory;
    var legacyResult = new SearchResult(legacyRayId, ray.Title, ray.Artist, ray.Album, "ttml", "kugou/ray.ttml",
        0, [], false, false, "", 0, 94);
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    File.WriteAllText(Path.Combine(archiveDirectory, "searches", legacyKey + ".json"), JsonSerializer.Serialize(new
    {
        result = legacyResult,
        track = new { ray.Title, ray.Artist, ray.Albums, ray.Duration },
        musicBrainzRecording = (object?)null
    }, json));
    File.WriteAllText(Path.Combine(archiveDirectory, "lyrics", legacyRayId + ".json"),
        JsonSerializer.Serialize(new CloudLyricsDownload("<tt>legacy ray</tt>"u8.ToArray(), "ttml", "ray.ttml"), json));
    var replay = (await restarted.ResolveAsync(rayRequest, default)).Results.Single();
    Check(replay.Id == publicRayId && IsCloudId(replay) && replay.Artist == $"{ray.Artist} ({romanizedRayArtists})"
        && offlineProvider.Searches == 1 && offlineMetadata.Searches == 1,
        "An existing save returns a Featherplay-compatible ID and aliases without querying upstream.");
    Check(reopened.FindDownload(publicRayId.ToUpperInvariant()) is { } hexDownload
        && reopened.FindDownload(legacyRayId) is { } legacyDownload
        && hexDownload.Content.AsSpan().SequenceEqual("<tt>legacy ray</tt>"u8)
        && hexDownload.Content.SequenceEqual(legacyDownload.Content)
        && reopened.FindDownload("ff" + publicRayId[2..]) is null
        && reopened.FindDownload(publicRayId[..^1] + "/") is null,
        "Both ID spellings serve the same saved bytes, and invalid IDs are rejected.");

    // The TTML KuGou's "no lyrics" notice becomes, one timed span per character.
    var notice = WordLyrics.Render(WordLyrics.ParseKrc("[1589,2529]<0,354,0>纯<354,505,0>音<859,406,0>乐<1265,304,0>，<1569,252,0>请<1821,405,0>欣<2226,303,0>赏")!,
        "ttml", chain.Title, chain.Artist, chain.Album);
    Check(WordLyrics.IsInstrumentalNotice(notice) && WordLyrics.IsInstrumentalNotice("[00:01.00]纯音乐，请欣赏\n"),
        "KuGou's instrumental notice is recognized in TTML and LRC.");
    Check(!WordLyrics.IsInstrumentalNotice("[00:01.00]纯音乐，请欣赏\n[00:09.00]a sung line") && !WordLyrics.IsInstrumentalNotice("<tt>QQ</tt>"),
        "Lyrics with any other line are not a notice.");
    var strobe = new TrackIdentity("Strobe", "deadmau5", ["For Lack of a Better Name"], 637);
    var strobeRequest = new SearchRequest(null, "Strobe", "deadmau5", null, 10);
    var noticeProvider = new FakeProvider("kugou", [new("notice", strobe)], notice);
    Check(await Resolve(strobeRequest, new FakeMetadata([strobe]), noticeProvider) is { Results.Count: 0, Incomplete: false },
        "A song with only an instrumental notice is a confirmed miss.");
    var strobeLrc = new FakeProvider("lrclib", [new("lrc", strobe)], "[00:00.00]LRCLIB");
    Check(From((await Resolve(strobeRequest, new FakeMetadata([strobe]), noticeProvider, strobeLrc)).Results.Single(), "lrclib"),
        "An instrumental notice falls through to the next provider.");
    var noticeArchive = NewArchive();
    noticeArchive.Save(SavedCloudLyrics.SearchKey(strobeRequest), "kugou", new("notice", strobe), "ttml", notice, 100, null);
    Check(From((await Resolver(new FakeMetadata([strobe]), noticeArchive, strobeLrc).ResolveAsync(strobeRequest, default)).Results.Single(), "lrclib"),
        "A notice saved by an earlier version is looked up again.");

    using var brainz = new MusicBrainzMetadata(new HttpClient(new JsonHandler("""
        {"recordings":[{"title":"The Chain","length":271000,"artist-credit":[{"name":"Fleetwood Mac"}],"releases":[{"title":"Rumours"}],"aliases":[{"name":"Alias"}]}]}
        """)));
    var recording = (await brainz.SearchAsync(request, default)).Single();
    Check(recording.Duration == 271 && recording.TitleAliases!.Contains("Alias") && recording.Album == "Rumours", "Parse MusicBrainz metadata.");

    using var artistMetadata = new MusicBrainzMetadata(new HttpClient(new JsonHandler("""
        {"recordings":[{"title":"One Last Kiss","length":251000,"artist-credit":[{"name":"宇多田ヒカル","artist":
          {"name":"宇多田ヒカル","sort-name":"Utada, Hikaru","aliases":[{"type":"Artist name","name":"Hikaru Utada"},
          {"type":"Search hint","name":"Not a credited name"}]}},{"name":"Guest"}]}]}
        """)));
    var utadaRequest = new SearchRequest(null, "One Last Kiss", "Hikaru Utada", null, 10);
    var utadaProvider = new FakeProvider("lrclib", [new("utada", new("One Last Kiss", "宇多田ヒカル", [], 251))], "[00:01.00]test");
    var utadaArchive = NewArchive();
    var utada = await Resolver(artistMetadata, utadaArchive, utadaProvider).ResolveAsync(utadaRequest, default);
    var utadaHit = utada.Results.Single();
    Check(utadaHit.Artist == "宇多田ヒカル (Hikaru Utada)" && IsCloudId(utadaHit)
        && utadaArchive.FindMatch(SavedCloudLyrics.SearchKey(utadaRequest), utadaRequest) is { } storedUtada
        && storedUtada.Id == utadaHit.Id && storedUtada.Artist == utadaHit.Artist,
        "A matched MusicBrainz artist supplies a romanized credit, not a search hint or uncredited guest, and is reusable from disk.");

    using var lrcClient = new HttpClient(new JsonHandler("""
        [{"id":12,"trackName":"The Chain","artistName":"Fleetwood Mac","albumName":"Rumours","duration":271,"syncedLyrics":"[00:01.00]test"},
         {"id":13,"trackName":"The Chain","plainLyrics":"not synced"}]
        """));
    var lrcProvider = new LrclibProvider(lrcClient);
    var hit = (await lrcProvider.SearchAsync(request, default)).Single();
    Check(hit.Id == "12" && await lrcProvider.DownloadAsync(hit, default) == "[00:01.00]test", "LRCLIB returns only synced LRC.");

    Console.WriteLine("Cloud lyrics regression checks passed.");

    SavedCloudLyrics NewArchive() => new(new LyrictifiedSettings { SavedLyricsDirectory = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N")) },
        NullLogger<SavedCloudLyrics>.Instance);

    CloudLyricsResolver Resolver(IMusicMetadata source, SavedCloudLyrics archive, params ILyricsProvider[] providers) =>
        new(providers, source, index, archive, NullLogger<CloudLyricsResolver>.Instance);

    Task<LyricsResolution> Resolve(SearchRequest search, FakeMetadata source, params ILyricsProvider[] providers) =>
        Resolver(source, NewArchive(), providers).ResolveAsync(search, default);
}
finally
{
    folder.Delete(recursive: true);
}

static bool IsCloudId(SearchResult result) => result.Id.Length == 26 && result.Id.All(char.IsAsciiHexDigit);

static bool From(SearchResult result, string source) => result.RelativePath.StartsWith(source + "/", StringComparison.Ordinal);

static void Check(bool condition, string message)
{
    if (!condition)
    {
        throw new Exception(message);
    }
}

sealed class FakeProvider(string source, IReadOnlyList<ProviderTrack> tracks, string? lyrics) : ILyricsProvider
{
    public string Source => source;
    public bool Enabled => true;
    public List<string> Downloads { get; } = [];
    public int Searches { get; private set; }
    public string? Lyrics { get; set; } = lyrics;
    public Func<CancellationToken, Task>? BeforeSearch { get; set; }
    public Func<SearchRequest, IReadOnlyList<ProviderTrack>>? Find { get; init; }

    public async Task<IReadOnlyList<ProviderTrack>> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        Searches++;
        if (BeforeSearch is not null)
        {
            await BeforeSearch(cancellationToken);
        }
        return Find?.Invoke(request) ?? tracks;
    }

    public Task<string?> DownloadAsync(ProviderTrack track, CancellationToken cancellationToken)
    {
        Downloads.Add(track.Id);
        return Task.FromResult(Lyrics);
    }
}

sealed record FakeMetadata(IReadOnlyList<TrackIdentity> Tracks, bool Fail = false) : IMusicMetadata
{
    public int Searches { get; private set; }

    public Task<IReadOnlyList<TrackIdentity>> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        Searches++;
        return Fail ? Task.FromException<IReadOnlyList<TrackIdentity>>(new HttpRequestException("test metadata failure")) : Task.FromResult(Tracks);
    }
}

sealed class JsonHandler(string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
}
