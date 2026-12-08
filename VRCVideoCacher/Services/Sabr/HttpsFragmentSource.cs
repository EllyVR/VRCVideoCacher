using System.Net;
using System.Net.Http.Headers;
using Serilog;

namespace VRCVideoCacher.Services.Sabr;

/// <summary>
/// Fetches individual SABR fragments over plain HTTPS instead, for when SABR stops serving.
///
/// YouTube sometimes refuses the web client's PO token part-way through a video (StreamProtectionStatus
/// ATTESTATION_REQUIRED, typically at the 60s mark) and keeps refusing every freshly minted one, so the
/// SABR fetch can never get past that point. The same itag is also offered over plain HTTPS by other
/// clients (TV), and when its <c>lmt</c> matches it is the very same file byte for byte — so every
/// fragment the index describes is just a byte range of that file. Fetching those keeps the playlist we
/// already published valid, so the player plays on as if nothing happened.
/// </summary>
internal sealed class HttpsFragmentSource : IDisposable
{
    /// <summary>A few ranges at once: enough to keep ahead of the player, few enough to look like one.</summary>
    private const int MaxConcurrent = 4;

    /// <summary>Cap on honouring <c>available_at</c>, so a bogus far-future value can't hang the session.</summary>
    private static readonly TimeSpan MaxAvailabilityWait = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(MaxConcurrent, MaxConcurrent);
    private readonly Track _video;
    private readonly Track _audio;

    private sealed record Track(string Url, SegmentIndex Index, bool IsWebm);

    private HttpsFragmentSource(HttpClient http, Track video, Track audio, ILogger log)
    {
        _http = http;
        _video = video;
        _audio = audio;
        _log = log;
    }

    /// <summary>
    /// Finds HTTPS URLs for exactly the formats SABR was serving, or returns null if there are none or the
    /// indexes carry no byte offsets (in which case there is nothing safe to fall back to).
    /// </summary>
    public static async Task<HttpsFragmentSource?> CreateAsync(string videoUrl, SabrSource source,
        SegmentIndex videoIndex, SegmentIndex audioIndex, string ytdlpPath, string? cookiesPath, ILogger log,
        CancellationToken ct)
    {
        if (videoIndex.ByteOffsets is null || audioIndex.ByteOffsets is null)
        {
            log.Warning("SABR {VideoId}: the segment index has no byte offsets; no HTTPS fallback", source.VideoId);
            return null;
        }

        var urls = await SabrExtractor.ExtractHttpsUrlsAsync(videoUrl, source.VideoFormat, source.AudioFormat,
            ytdlpPath, cookiesPath, log, ct);
        if (urls is null)
            return null;

        if (urls.Value.AvailableAt is { } availableAt)
        {
            var wait = availableAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500);
            if (wait > TimeSpan.Zero)
            {
                if (wait > MaxAvailabilityWait)
                    wait = MaxAvailabilityWait;
                log.Information("SABR {VideoId}: HTTPS URLs usable in {Seconds:0.0}s; waiting as YouTube requires",
                    source.VideoId, wait.TotalSeconds);
                await Task.Delay(wait, ct);
            }
        }

        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        foreach (var (name, value) in urls.Value.Headers)
            http.DefaultRequestHeaders.TryAddWithoutValidation(name, value);

        return new HttpsFragmentSource(http,
            new Track(urls.Value.VideoUrl, videoIndex, IsWebm(source.VideoCodec)),
            new Track(urls.Value.AudioUrl, audioIndex, IsWebm(source.AudioCodec)),
            log);
    }

    // YouTube ships VP9/AV1/Opus in WebM and H.264/AAC in MP4.
    private static bool IsWebm(string codec) =>
        codec.StartsWith("vp", StringComparison.OrdinalIgnoreCase)
        || codec.StartsWith("av01", StringComparison.OrdinalIgnoreCase)
        || codec.StartsWith("opus", StringComparison.OrdinalIgnoreCase);

    /// <summary>The start of fragment 0, which is where the init segment SABR gave us must end.</summary>
    public long InitLength(bool isVideo) => (isVideo ? _video : _audio).Index.ByteOffsets![0];

    /// <summary>
    /// Fetches one fragment's bytes, checked to really be the start of a fragment. Fragment -1 is the init
    /// segment: everything before fragment 0.
    /// </summary>
    public async Task<byte[]> FetchAsync(bool isVideo, int fragment, CancellationToken ct)
    {
        var track = isVideo ? _video : _audio;
        var range = fragment < 0
            ? (Start: 0L, End: (long?)InitLength(isVideo))
            : track.Index.ByteRangeOf(fragment)
              ?? throw new SabrException($"No byte range for {(isVideo ? "video" : "audio")} fragment {fragment}");

        await _gate.WaitAsync(ct);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, track.Url);
            request.Headers.Range = new RangeHeaderValue(range.Start, range.End - 1);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.PartialContent)
                throw new SabrException(
                    $"HTTPS fallback got {(int)response.StatusCode} for {(isVideo ? "video" : "audio")} fragment {fragment}");

            var data = await response.Content.ReadAsByteArrayAsync(ct);
            if (range.End is { } end && data.Length != end - range.Start)
                throw new SabrException(
                    $"HTTPS fallback returned {data.Length} bytes for a {end - range.Start}-byte fragment {fragment}");
            if (fragment >= 0 && !LooksLikeFragmentStart(data, track.IsWebm))
                throw new SabrException(
                    $"HTTPS fallback bytes for {(isVideo ? "video" : "audio")} fragment {fragment} are not a fragment " +
                    "(the HTTPS file differs from the SABR one)");
            return data;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A WebM fragment is one Cluster; an fMP4 one opens with moof (or styp).</summary>
    private static bool LooksLikeFragmentStart(byte[] data, bool isWebm)
    {
        if (data.Length < 8)
            return false;
        if (isWebm)
            return data[0] == 0x1F && data[1] == 0x43 && data[2] == 0xB6 && data[3] == 0x75;
        var type = System.Text.Encoding.ASCII.GetString(data, 4, 4);
        return type is "moof" or "styp";
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
