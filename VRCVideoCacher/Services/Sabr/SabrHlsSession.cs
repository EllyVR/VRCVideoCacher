using System.Collections.Concurrent;
using System.Diagnostics;
using Serilog;

namespace VRCVideoCacher.Services.Sabr;

/// <summary>
/// One video, served to AVPro as a seekable HLS VOD while it is still being fetched.
///
/// Two layers:
///   * SABR fetches YouTube's own fragments and caches them raw — no ffmpeg, so segment boundaries are
///     exact by construction.
///   * A requested HLS segment is muxed on demand from exactly the fragments covering it (see
///     <see cref="SabrSegmentMuxer"/>), so it always matches the playlist.
///
/// The playlist goes out complete, with ENDLIST, after ONE round-trip — the segment index rides at the
/// head of each track. That matters: AVPro will not seek a playlist without ENDLIST, it treats it as a
/// livestream and shows no scrub bar. Waiting for the whole fetch would mean minutes of startup.
///
/// Seeking past the fetched region restarts the SABR fetch at the target rather than waiting for the
/// sequential fill to crawl there.
/// </summary>
internal sealed class SabrHlsSession : ISabrSession
{
    private const string RawVideoDir = "raw_v";
    private const string RawAudioDir = "raw_a";

    /// <summary>How far ahead of the fill a request may be before it counts as a seek rather than buffering.</summary>
    private const int SeekThresholdSegments = 4;

    /// <summary>
    /// How many segments to mux ahead of the one being served. A cold 4K build costs 0.25-1.6s (two
    /// ffmpeg passes over ~20MB of fragments) versus ~2ms for one already on disk, and a spike is enough
    /// to underrun the player's buffer.
    /// </summary>
    private const int PrebuildAhead = 3;

    /// <summary>
    /// How many segments the post-fetch sweep muxes at once. Two keeps the build ahead of any player
    /// without turning the sweep into the stall it exists to prevent: an on-demand build racing it still
    /// needs a core, and every ffmpeg pass is two processes over tens of megabytes.
    /// </summary>
    private const int SweepConcurrency = 2;

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FragmentWaitTimeout = TimeSpan.FromSeconds(30);

    private readonly string _videoId;
    private readonly string _dir;
    private readonly SegmentIndex _videoIndex;
    private readonly SegmentIndex _audioIndex;
    private readonly SabrSource _source;
    private readonly Func<CancellationToken, Task<SabrSource>> _reload;
    private readonly SabrSegmentMuxer _muxer;
    private readonly ILogger _log;

    private readonly SemaphoreSlim _fillLock = new(1, 1);
    private readonly ConcurrentDictionary<int, Lazy<Task>> _building = new();

    /// <summary>
    /// Session lifetime, as opposed to <see cref="_fillCts"/> which a seek replaces. The post-fetch sweep
    /// outlives any single fill but must stop when the session's directory goes away.
    /// </summary>
    private readonly CancellationTokenSource _disposeCts = new();

    private int _sweepStarted;

    private CancellationTokenSource _fillCts = new();
    private volatile int _videoFillStart;

    /// <summary>
    /// How far the CURRENT fill has actually got. Deliberately NOT "the highest fragment on disk": after
    /// a few seeks the fetched fragments are scattered (0-40, 296-314, 500-530…), so the maximum index on
    /// disk says nothing about where the running fetch is. Using it made the seek detector believe every
    /// segment was about to arrive, so it never seeked — it waited for the fill to crawl there and timed out.
    /// </summary>
    private volatile int _fillHead;

    private DateTime _lastAccess = DateTime.UtcNow;

    // True while a fill task is actively pulling fragments over SABR. Assumed true until the first fill
    // finishes, so a freshly-created session reads as "streaming". A seek starts a new fill (true again).
    private volatile bool _isFetching = true;
    private int _fillGeneration;

    /// <summary>
    /// Fills that failed in a row (a superseded fill doesn't count; a fill that completes resets it).
    /// One failure may be a network blip, and the next seek retries; two in a row is not.
    /// </summary>
    private int _consecutiveFillFailures;
    private const int MaxConsecutiveFillFailures = 2;

    /// <summary>Why the session gave up, or null while it can still fetch. Terminal once set.</summary>
    private volatile string? _failure;

    // Where to re-extract from when SABR stops serving and we fall back to HTTPS byte ranges.
    private readonly string _videoUrl;
    private readonly string _ytdlpPath;
    private readonly string? _cookiesPath;

    /// <summary>Set once SABR has given up and the HTTPS fallback is ready; from then on media comes from it.</summary>
    private volatile HttpsFragmentSource? _https;

    /// <summary>The fallback being set up (single-flight), or null if SABR has not given up.</summary>
    private volatile Task<HttpsFragmentSource?>? _httpsStart;
    private readonly object _httpsLock = new();

    /// <summary>One HTTPS fetch per fragment, shared by the background fill and on-demand requests.</summary>
    private readonly ConcurrentDictionary<(bool IsVideo, int Index), Lazy<Task>> _httpsFetches = new();

    public string VideoId => _videoId;
    public TimeSpan IdleFor => DateTime.UtcNow - _lastAccess;
    public long DurationMs => _videoIndex.TotalDurationMs;

    /// <summary>Whether we are currently fetching this video over SABR (drives the "Streaming" status).</summary>
    public bool IsFetching => _isFetching;

    /// <inheritdoc />
    public bool Failed => _failure != null;

    /// <summary>
    /// Raised once the session holds every fragment of the video, so the fetched media can be turned into
    /// the cached copy instead of downloading the whole thing a second time.
    /// </summary>
    public Func<SabrHlsSession, Task>? OnFullyFetched;

    public void Touch() => _lastAccess = DateTime.UtcNow;

    private SabrHlsSession(string videoId, string dir, SegmentIndex videoIndex,
        SegmentIndex audioIndex, SabrSource source, Func<CancellationToken, Task<SabrSource>> reload,
        SabrSegmentMuxer muxer, ILogger log, string videoUrl, string ytdlpPath, string? cookiesPath)
    {
        _videoUrl = videoUrl;
        _ytdlpPath = ytdlpPath;
        _cookiesPath = cookiesPath;
        _videoId = videoId;
        _dir = dir;
        _videoIndex = videoIndex;
        _audioIndex = audioIndex;
        _source = source;
        _reload = reload;
        _muxer = muxer;
        _log = log;
    }

    public static async Task<SabrHlsSession> StartAsync(string videoId, string videoUrl, int maxHeight,
        string rootDir, string ytdlpPath, string ffmpegPath, string? cookiesPath, ILogger log,
        SabrSource? preExtracted = null)
    {
        var dir = Path.Combine(rootDir, videoId);
        if (Directory.Exists(dir))
            TryDelete(dir);
        Directory.CreateDirectory(Path.Combine(dir, RawVideoDir));
        Directory.CreateDirectory(Path.Combine(dir, RawAudioDir));

        var sw = Stopwatch.StartNew();

        Task<SabrSource> Extract(CancellationToken ct) =>
            SabrExtractor.ExtractAsync(videoUrl, maxHeight, ytdlpPath, cookiesPath, log, ct);

        // The caller may already have extracted (it has to, to tell live from VOD) — reuse it rather
        // than paying for a second yt-dlp run on every play.
        var source = preExtracted ?? await Extract(CancellationToken.None);

        // One round-trip: both tracks' indexes ride at the head of their streams, so the whole timeline
        // is known before any media is fetched.
        var (videoIndex, audioIndex) = await ProbeIndexesAsync(source, Extract, log);

        var session = new SabrHlsSession(videoId, dir, videoIndex, audioIndex, source, Extract,
            new SabrSegmentMuxer(ffmpegPath, log), log, videoUrl, ytdlpPath, cookiesPath);

        await File.WriteAllTextAsync(Path.Combine(dir, HlsPlaylist.PlaylistName), HlsPlaylist.Build(videoIndex));
        log.Information("SABR HLS ready for {VideoId} in {Elapsed:0.0}s: {Count} segments, {Duration:0.0}s",
            videoId, sw.Elapsed.TotalSeconds, videoIndex.Count, videoIndex.TotalDurationMs / 1000.0);

        await session.StartFillAsync(0);
        return session;
    }

    /// <summary>One SABR request, just far enough to read both tracks' indexes off the head of the stream.</summary>
    private static async Task<(SegmentIndex Video, SegmentIndex Audio)> ProbeIndexesAsync(SabrSource source,
        Func<CancellationToken, Task<SabrSource>> reload, ILogger log)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        using var cts = new CancellationTokenSource(StartTimeout);
        var probe = new SabrClient(http, source, log, reload);

        var fetch = probe.DownloadAsync(Stream.Null, Stream.Null, 0, ct: cts.Token);
        try
        {
            var video = await probe.SegmentIndexAsync.WaitAsync(cts.Token);
            var audio = await probe.AudioSegmentIndexAsync.WaitAsync(cts.Token);
            await cts.CancelAsync();
            return (video, audio);
        }
        finally
        {
            try { await fetch; } catch { /* cancelled, as intended */ }
        }
    }

    // region: fetching raw fragments

    /// <summary>
    /// Restarts the SABR fetch at <paramref name="fromMs"/>, abandoning the previous fill. That is what a
    /// seek costs: one round-trip. Fragments already on disk are kept, so seeking back into fetched
    /// territory is free.
    /// </summary>
    private async Task StartFillAsync(long fromMs)
    {
        await _fillLock.WaitAsync();
        try
        {
            await _fillCts.CancelAsync();
            _fillCts = new CancellationTokenSource();
            var ct = _fillCts.Token;

            // This fill is now the active one; only its own completion may clear the fetching flag (a later
            // fill bumps the generation, so a superseded fill's finally is ignored).
            var fillGeneration = ++_fillGeneration;
            _isFetching = true;

            _videoFillStart = _videoIndex.IndexAt(fromMs);
            _fillHead = _videoFillStart - 1;

            _log.Debug("SABR {VideoId}: filling from {Start:0.0}s (video fragment {Fragment})",
                _videoId, fromMs / 1000.0, _videoFillStart);

            var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
            // One reload on a PO-token rejection, then hand over to the HTTPS fallback: reloads rarely help
            // once YouTube starts refusing tokens, and each costs the player seconds of stall.
            var client = new SabrClient(http, _source, _log, _reload)
            {
                OnFragment = WriteFragmentAsync,
                MaxAttestationReloads = 1,
            };

            _ = Task.Run(async () =>
            {
                try
                {
                    await client.DownloadAsync(Stream.Null, Stream.Null, fromMs, ct: ct);
                    _log.Debug("SABR {VideoId}: fill complete", _videoId);
                    Interlocked.Exchange(ref _consecutiveFillFailures, 0);

                    // A fill that ran to the end may have completed the set — but only if it started at
                    // the beginning, or an earlier fill already covered the gap. HasAllFragments checks.
                    if (HasAllFragments())
                    {
                        if (OnFullyFetched is { } onFullyFetched)
                            await onFullyFetched(this);

                        // Every fragment is on disk, so nothing is left to wait for: mux the rest now
                        // rather than leaving cold segments in the player's path. Started after the
                        // cache write above so the two never contend for the same cores.
                        StartFullSweep();
                    }
                }
                catch (OperationCanceledException) { /* superseded by a seek */ }
                catch (Exception ex)
                {
                    _log.Error(ex, "SABR {VideoId}: fill from {Start:0.0}s failed", _videoId, fromMs / 1000.0);
                    if (fillGeneration == _fillGeneration)
                        OnFillFailed(client.AttestationRejected, ex.Message);
                }
                finally
                {
                    http.Dispose();
                    // Only the latest fill clears the flag; a fill cancelled by a newer one leaves it set.
                    if (fillGeneration == _fillGeneration)
                        _isFetching = false;
                }
            }, ct);
        }
        finally
        {
            _fillLock.Release();
        }
    }

    /// <summary>
    /// Decides whether a failed fill ends SABR for this session. A PO-token rejection does at once: YouTube
    /// tends to refuse every freshly minted token for a while (seen as fetches stopping at exactly 60s), so
    /// a seek would only restart the same failure. Any other failure gets one retry via the next seek.
    /// Either way the media then comes from the HTTPS fallback.
    /// </summary>
    private void OnFillFailed(bool attestationRejected, string message)
    {
        var failures = Interlocked.Increment(ref _consecutiveFillFailures);
        if (!attestationRejected && failures < MaxConsecutiveFillFailures)
            return;

        var reason = attestationRejected ? $"YouTube rejected the PO token ({message})" : message;
        _log.Warning("SABR {VideoId}: giving up on SABR, switching to HTTPS: {Reason}", _videoId, reason);
        StartHttpsFallback(reason);
    }

    /// <summary>
    /// Sets up the HTTPS fallback once, then fills every missing fragment from it in the background —
    /// from where the fill stopped to the end, then any gaps before it, so the video still completes (and
    /// can still become the cached copy). If no fallback can be had, the session fails for good.
    /// </summary>
    private Task<HttpsFragmentSource?> StartHttpsFallback(string reason)
    {
        lock (_httpsLock)
        {
            if (_httpsStart is { } existing)
                return existing;

            var resumeAt = Math.Max(_fillHead + 1, _videoFillStart);
            var start = Task.Run(async () =>
            {
                HttpsFragmentSource? https = null;
                try
                {
                    https = await HttpsFragmentSource.CreateAsync(_videoUrl, _source, _videoIndex, _audioIndex,
                        _ytdlpPath, _cookiesPath, _log, _disposeCts.Token);
                    if (https != null && !InitMatches(https))
                    {
                        https.Dispose();
                        https = null;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.Warning(ex, "SABR {VideoId}: could not set up the HTTPS fallback", _videoId);
                }

                if (https == null)
                {
                    _isFetching = false;
                    _failure = reason;
                    _log.Warning("SABR {VideoId}: no HTTPS fallback; giving up on this video: {Reason}", _videoId, reason);
                    return null;
                }

                _https = https;
                _log.Information("SABR {VideoId}: continuing over HTTPS from segment {Segment}", _videoId, resumeAt);
                _ = Task.Run(() => RunHttpsFillAsync(https, resumeAt));
                return https;
            });
            _httpsStart = start;
            return start;
        }
    }

    /// <summary>
    /// The offsets only hold if the init segment SABR gave us ends exactly where the HTTPS file's first
    /// fragment begins — i.e. it really is the same file. Anything else would splice mismatched bytes.
    /// </summary>
    private bool InitMatches(HttpsFragmentSource https)
    {
        foreach (var isVideo in new[] { true, false })
        {
            var init = new FileInfo(RawPath(isVideo, -1));
            if (init.Exists && init.Length != https.InitLength(isVideo))
            {
                _log.Warning("SABR {VideoId}: {Track} init is {Have} bytes but the HTTPS file's first fragment " +
                             "starts at {Want}; not the same file, no HTTPS fallback",
                    _videoId, isVideo ? "video" : "audio", init.Length, https.InitLength(isVideo));
                return false;
            }
        }
        return true;
    }

    private async Task RunHttpsFillAsync(HttpsFragmentSource https, int resumeAt)
    {
        var ct = _disposeCts.Token;
        _isFetching = true; // the failed SABR fill cleared it on its way out
        try
        {
            var audioResume = _audioIndex.IndexAt(_videoIndex.StartMsOf(resumeAt));
            await Task.WhenAll(FetchViaHttpsAsync(https, true, -1), FetchViaHttpsAsync(https, false, -1));
            await Task.WhenAll(
                FillTrackAsync(true, _videoIndex.Count, resumeAt),
                FillTrackAsync(false, _audioIndex.Count, audioResume));

            _log.Information("SABR {VideoId}: HTTPS fill complete", _videoId);
            if (HasAllFragments())
            {
                if (OnFullyFetched is { } onFullyFetched)
                    await onFullyFetched(this);
                StartFullSweep();
            }
        }
        catch (OperationCanceledException) { /* session torn down */ }
        catch (Exception ex)
        {
            _log.Error(ex, "SABR {VideoId}: HTTPS fill failed", _videoId);
            _failure = $"HTTPS fallback failed: {ex.Message}";
        }
        finally
        {
            _isFetching = false;
        }

        async Task FillTrackAsync(bool isVideo, int count, int from)
        {
            // From the resume point to the end first (that is where the player is heading), then the gaps.
            for (var n = 0; n < count; n++)
            {
                ct.ThrowIfCancellationRequested();
                await FetchViaHttpsAsync(https, isVideo, (from + n) % count);
            }
        }
    }

    /// <summary>Fetches one fragment (-1 = init) over HTTPS unless it is already on disk. Single-flight per fragment.</summary>
    private async Task FetchViaHttpsAsync(HttpsFragmentSource https, bool isVideo, int index)
    {
        if (File.Exists(RawPath(isVideo, index)))
            return;

        var fetch = _httpsFetches.GetOrAdd((isVideo, index), key => new Lazy<Task>(async () =>
        {
            var data = await https.FetchAsync(key.IsVideo, key.Index, _disposeCts.Token);
            await WriteRawAsync(RawPath(key.IsVideo, key.Index), data);
        }, LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            await fetch.Value;
        }
        catch
        {
            _httpsFetches.TryRemove((isVideo, index), out _); // let a later request retry it
            throw;
        }
    }

    /// <summary>Caches a fragment exactly as YouTube sent it. SABR sequence numbers are 1-based.</summary>
    private async Task WriteFragmentAsync(SabrSegment segment, byte[] data)
    {
        var index = segment.IsInit ? -1 : (int)segment.SequenceNumber - 1;
        await WriteRawAsync(RawPath(segment.IsVideo, index), data);

        // Track the running fill's real progress. SABR delivers forward-contiguously from the seek point,
        // so this is monotonic within a fill, and it is reset when a seek starts a new one.
        if (segment.IsVideo && index > _fillHead)
            _fillHead = index;
    }

    private static async Task WriteRawAsync(string path, byte[] data)
    {
        if (File.Exists(path))
            return;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        await File.WriteAllBytesAsync(temp, data);
        try { File.Move(temp, path, overwrite: false); }
        catch (IOException) { try { File.Delete(temp); } catch { /* raced */ } }
    }

    private string RawPath(bool isVideo, int fragment) =>
        Path.Combine(_dir, isVideo ? RawVideoDir : RawAudioDir, fragment < 0 ? "init.bin" : $"{fragment:D5}.bin");

    // endregion

    /// <summary>Serves a request, building the segment (and fetching what it needs) if necessary.</summary>
    public async Task EnsureAsync(string fileName)
    {
        Touch();

        if (fileName == HlsPlaylist.PlaylistName)
            return; // we wrote it ourselves

        if (fileName == HlsPlaylist.InitName)
        {
            // The init segment is a by-product of muxing, so make sure at least one segment exists.
            await BuildSegmentAsync(0);
            return;
        }

        if (!TryParseSegment(fileName, out var segment))
            return;

        await BuildSegmentAsync(segment);
        StartPrebuild(segment);
    }

    private void StartPrebuild(int from)
    {
        for (var i = from + 1; i <= from + PrebuildAhead && i < _videoIndex.Count; i++)
        {
            // A prebuild must NEVER move the fetch: it is speculative, so if the fragments aren't there
            // yet, skip it rather than yanking the SABR stream away from the playhead.
            var segment = i;
            _ = Task.Run(() => BuildSegmentAsync(segment, allowSeek: false));
        }
    }

    /// <summary>
    /// Muxes every segment the playhead has not reached yet, once the fetch holds all the fragments.
    ///
    /// <see cref="PrebuildAhead"/> only looks three segments past the one being served, which a player
    /// that requests in bursts outruns — so segments keep getting built cold (0.25-1.6s) in the middle of
    /// playback instead of being served from disk (~2ms). Those stalls are what starve the video pipeline
    /// while the audio clock keeps running, which is how a single hitch turns into audio that stays ahead
    /// of the picture for the rest of the video.
    ///
    /// Nothing here can move the fetch — every fragment is already on disk by the time this runs — and
    /// single-flight stays with <see cref="BuildSegmentAsync"/>, so an on-demand request that races the
    /// sweep joins the same build rather than starting a second one.
    /// </summary>
    private void StartFullSweep()
    {
        if (Interlocked.Exchange(ref _sweepStarted, 1) != 0)
            return;

        var ct = _disposeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var next = -1;
                var workers = new Task[Math.Min(SweepConcurrency, Math.Max(_videoIndex.Count, 1))];
                for (var w = 0; w < workers.Length; w++)
                {
                    workers[w] = Task.Run(async () =>
                    {
                        int segment;
                        while ((segment = Interlocked.Increment(ref next)) < _videoIndex.Count)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (File.Exists(Path.Combine(_dir, HlsPlaylist.SegmentName(segment))))
                                continue;
                            await BuildSegmentAsync(segment, allowSeek: false);
                        }
                    }, ct);
                }

                await Task.WhenAll(workers);
                _log.Debug("SABR {VideoId}: pre-mux sweep complete ({Count} segments)",
                    _videoId, _videoIndex.Count);
            }
            catch (OperationCanceledException) { /* session torn down */ }
            catch (Exception ex)
            {
                // Nothing here is required for playback: a failed sweep just means the old cold-build
                // path handles whatever it did not get to.
                _log.Debug(ex, "SABR {VideoId}: pre-mux sweep failed", _videoId);
            }
        }, ct);
    }

    private async Task BuildSegmentAsync(int segment, bool allowSeek = true)
    {
        var path = Path.Combine(_dir, HlsPlaylist.SegmentName(segment));

        // Twice at most: a speculative prebuild may have run first and skipped because the fragments
        // weren't fetched yet. Its no-op result must NOT be what a real request gets — drop the
        // single-flight entry and build again, this time allowed to move the fetch.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (File.Exists(path))
                return;

            var building = _building.GetOrAdd(segment, s => new Lazy<Task>(
                () => BuildSegmentCoreAsync(s, allowSeek), LazyThreadSafetyMode.ExecutionAndPublication));

            try
            {
                await building.Value;
            }
            finally
            {
                // Never cache a build that produced nothing (skipped prebuild, or a failure).
                if (!File.Exists(path))
                    _building.TryRemove(segment, out _);
            }

            if (File.Exists(path) || !allowSeek)
                return;
        }
    }

    private async Task BuildSegmentCoreAsync(int segment, bool allowSeek)
    {
        var startMs = _videoIndex.StartMsOf(segment);
        var endMs = startMs + _videoIndex.DurationsMs[segment];

        // Audio fragments are longer than the video ones and straddle the segment, so take every one that
        // overlaps it; the muxer trims them to the exact span.
        var firstAudio = _audioIndex.IndexAt(startMs);
        var lastAudio = _audioIndex.IndexAt(Math.Max(startMs, endMs - 1));

        if (!await EnsureFetchedAsync(segment, startMs, firstAudio, lastAudio, allowSeek))
            return; // speculative prebuild and the media isn't here yet; the real request will do it

        var videoInit = await File.ReadAllBytesAsync(RawPath(true, -1));
        var audioInit = await File.ReadAllBytesAsync(RawPath(false, -1));
        var videoFragment = await File.ReadAllBytesAsync(RawPath(true, segment));

        var audioFragments = new List<byte[]>();
        for (var i = firstAudio; i <= lastAudio; i++)
            audioFragments.Add(await File.ReadAllBytesAsync(RawPath(false, i)));

        // mfhd sequence numbers are 1-based and must increase across the movie's fragments.
        await _muxer.MuxAsync(videoInit, videoFragment, audioInit, audioFragments, startMs, endMs, segment + 1,
            Path.Combine(_dir, HlsPlaylist.SegmentName(segment)),
            Path.Combine(_dir, HlsPlaylist.InitName));
    }

    /// <summary>
    /// Makes sure the raw fragments this segment needs are on disk, seeking the fetch if not. Returns
    /// false when a speculative prebuild found the media missing (it never seeks).
    /// </summary>
    private async Task<bool> EnsureFetchedAsync(int segment, long startMs, int firstAudio, int lastAudio,
        bool allowSeek)
    {
        bool Have()
        {
            if (!File.Exists(RawPath(true, -1)) || !File.Exists(RawPath(false, -1))) return false;
            if (!File.Exists(RawPath(true, segment))) return false;
            for (var i = firstAudio; i <= lastAudio; i++)
                if (!File.Exists(RawPath(false, i)))
                    return false;
            return true;
        }

        if (Have())
            return true;
        if (!allowSeek)
            return false;

        // Nothing will ever arrive: fail now rather than hold the request for the full wait.
        if (_failure is { } failure)
            throw new SabrException($"SABR session for {_videoId} has failed: {failure}");

        // SABR has given up: take exactly what this segment needs over HTTPS, right now.
        if (await HttpsFallbackAsync() is { } https)
        {
            await FetchSegmentViaHttpsAsync(https, segment, firstAudio, lastAudio);
            return true;
        }

        // Behind the current fill, or too far ahead of it to arrive soon: that is a seek, so move the
        // fetch rather than making the player wait for the sequential fill to reach it.
        if (segment < _videoFillStart || segment > _fillHead + SeekThresholdSegments)
        {
            _log.Information("SABR {VideoId}: seek to segment {Segment} ({Start:0.0}s), fill at {Head}",
                _videoId, segment, startMs / 1000.0, _fillHead);
            await StartFillAsync(startMs);
        }

        var deadline = DateTime.UtcNow + FragmentWaitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Have())
                return true;
            if (_failure is { } failed)
                throw new SabrException($"SABR session for {_videoId} has failed: {failed}");
            // The fill gave up while we waited: switch to HTTPS instead of sitting out the timeout.
            if (_httpsStart != null && await HttpsFallbackAsync() is { } late)
            {
                await FetchSegmentViaHttpsAsync(late, segment, firstAudio, lastAudio);
                return true;
            }
            await Task.Delay(100);
        }

        throw new SabrException($"Timed out fetching the fragments for segment {segment}");
    }

    /// <summary>The HTTPS fallback if SABR has given up (waiting for it to be set up), else null.</summary>
    private async Task<HttpsFragmentSource?> HttpsFallbackAsync()
    {
        if (_https is { } ready)
            return ready;
        if (_httpsStart is not { } starting)
            return null;
        var https = await starting.WaitAsync(StartTimeout);
        return https ?? throw new SabrException($"SABR session for {_videoId} has failed: {_failure}");
    }

    private Task FetchSegmentViaHttpsAsync(HttpsFragmentSource https, int segment, int firstAudio, int lastAudio)
    {
        var fetches = new List<Task>
        {
            // SABR normally delivered the inits already; not if it was refused before its first media.
            FetchViaHttpsAsync(https, true, -1),
            FetchViaHttpsAsync(https, false, -1),
            FetchViaHttpsAsync(https, true, segment),
        };
        for (var i = firstAudio; i <= lastAudio; i++)
            fetches.Add(FetchViaHttpsAsync(https, false, i));
        return Task.WhenAll(fetches);
    }

    /// <summary>True once every fragment of both tracks is on disk. Seeks leave gaps, so this is not implied
    /// by a fill reaching the end.</summary>
    private bool HasAllFragments()
    {
        if (!File.Exists(RawPath(true, -1)) || !File.Exists(RawPath(false, -1)))
            return false;
        for (var i = 0; i < _videoIndex.Count; i++)
            if (!File.Exists(RawPath(true, i)))
                return false;
        for (var i = 0; i < _audioIndex.Count; i++)
            if (!File.Exists(RawPath(false, i)))
                return false;
        return true;
    }

    /// <summary>
    /// Writes the fully-fetched video out as a single playable file. This is the cached copy, built from
    /// the fragments we already streamed — so the video is fetched once, not twice.
    /// </summary>
    public async Task WriteCompleteFileAsync(string outputPath, CancellationToken ct = default)
    {
        var videoTrack = Path.Combine(_dir, "complete_v.tmp");
        var audioTrack = Path.Combine(_dir, "complete_a.tmp");
        try
        {
            await ConcatTrackAsync(videoTrack, isVideo: true, _videoIndex.Count, ct);
            await ConcatTrackAsync(audioTrack, isVideo: false, _audioIndex.Count, ct);
            await _muxer.MuxCompleteAsync(videoTrack, audioTrack, outputPath, ct);
        }
        finally
        {
            foreach (var path in new[] { videoTrack, audioTrack })
                try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    /// <summary>init + every fragment in order is a complete, playable stream — exactly how yt-dlp builds one.</summary>
    private async Task ConcatTrackAsync(string path, bool isVideo, int count, CancellationToken ct)
    {
        await using var output = File.Create(path);
        await using (var init = File.OpenRead(RawPath(isVideo, -1)))
            await init.CopyToAsync(output, ct);

        for (var i = 0; i < count; i++)
        {
            await using var fragment = File.OpenRead(RawPath(isVideo, i));
            await fragment.CopyToAsync(output, ct);
        }
    }

    private static bool TryParseSegment(string fileName, out int index)
    {
        index = -1;
        return fileName.StartsWith("seg_", StringComparison.Ordinal)
               && fileName.EndsWith(".m4s", StringComparison.Ordinal)
               && int.TryParse(fileName.AsSpan(4, fileName.Length - 8), out index);
    }

    public void Dispose()
    {
        try { _disposeCts.Cancel(); } catch { /* already gone */ }
        try { _fillCts.Cancel(); } catch { /* already gone */ }
        _https?.Dispose();
        TryDelete(_dir);
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }
}
