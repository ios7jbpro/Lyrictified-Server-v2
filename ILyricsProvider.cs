using System.Text.RegularExpressions;

namespace Lyrictified.Server;

public interface ILyricsProvider
{
    string Source { get; }

    bool Enabled { get; }

    Task<IReadOnlyList<ProviderTrack>> SearchAsync(SearchRequest request, CancellationToken cancellationToken);
    Task<string?> DownloadAsync(ProviderTrack track, CancellationToken cancellationToken);
}

internal static partial class LyricsProviderHelper
{
    public const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

    public static HttpClient CreateClient(string userAgent)
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 8 * 1024 * 1024
        };
        client.DefaultRequestHeaders.Add("User-Agent", userAgent);
        return client;
    }

    [GeneratedRegex(@"\[\d{1,3}:\d{2}(?:[.:]\d{1,3})?\]")]
    private static partial Regex TimestampRegex();

    public static bool HasTimestamps(string? lyrics) =>
        !string.IsNullOrWhiteSpace(lyrics) && TimestampRegex().IsMatch(lyrics);
}
