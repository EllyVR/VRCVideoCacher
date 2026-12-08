using System.Collections.Concurrent;
using Jeek.Avalonia.Localization;
using Serilog;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services.Sabr;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Services;

/// <summary>
/// Serves uncached YouTube videos to AVPro as a <b>seekable</b> HLS VOD, fetched live over SABR.
///
/// YouTube is moving to SABR delivery, which is not a plain URL AVPro can play. We speak the protocol
/// ourselves (<see cref="SabrClient"/>; yt-dlp is only a link extractor) and republish it as HLS.
///
/// The playlist is published complete, with ENDLIST, after one round-trip — the exact per-fragment
/// timeline rides at the head of each track (sidx for fMP4, Matroska Cues for WebM). That is what gives
/// AVPro a scrub bar, a correct duration, and working <c>SetTime()</c> — so VRChat's late-join/resync
/// works too. Media fills in behind the playlist, and seeking past the fetched region restarts the SABR
/// fetch at the target instead of waiting.
///
/// Superseded the earlier RTSP/MediaMTX design, which could never seek: a live RTSP stream has no
/// duration, so AVPro shows no scrub bar and <c>SetTime()</c> is a no-op.
/// </summary>
public static class SabrRestreamService
{
    private static readonly ILogger Log = Program.Logger.ForContext(typeof(SabrRestreamService));

    /// <summary>
    /// Sessions are reaped after this long with nobody watching. "Watching" cannot be inferred from
    /// getvideo requests: VRChat asks us for a URL exactly once and then pulls the media directly, so a
    /// happily-playing stream would look idle forever. Liveness comes from the transport — the HLS
    /// requests themselves (<see cref="EnsureAsync"/> touches the session).
    /// </summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Live sessions are reaped far sooner, because silence means much more here and costs much more.
    ///
    /// A live player MUST re-fetch the playlist every segment (~2s) to discover new ones, so a gap of
    /// this length is unambiguous — whereas a VOD player legitimately goes quiet for minutes once it has
    /// buffered ahead, which is why that timeout stays long. And the cost of guessing wrong is
    /// asymmetric: an unwatched live fetch keeps pulling the broadcast at full bitrate forever, and
    /// unlike VOD none of it is cached, so every byte is wasted.
    ///
    /// Coming back is cheap and correct: a new session starts at the live edge, which is where a
    /// returning viewer wants to be anyway.
    /// </summary>
    private static readonly TimeSpan LiveIdleTimeout = TimeSpan.FromSeconds(20);

    private static readonly ConcurrentDictionary<string, ISabrSession> Sessions = new();

    /// <summary>
    /// Videos whose SABR session failed for good, and when. Asking again within
    /// <see cref="FailedRetryAfter"/> skips SABR so getvideo goes straight to the legacy path, instead of
    /// starting another session that YouTube will cut off at the same point.
    /// </summary>
    private static readonly ConcurrentDictionary<string, DateTime> FailedVideos = new();
    private static readonly TimeSpan FailedRetryAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// What each live session was started for, so a session that ends WITHOUT having produced the cache
    /// file can fall back to a normal download. See <see cref="EnsureCachedAsync"/>.
    /// </summary>
    private static readonly ConcurrentDictionary<string, VideoInfo> SessionVideos = new();

    /// <summary>
    /// The status-bar activity for each live session, created when the session is published and disposed on
    /// teardown, so "Streaming …" shows for exactly the session's lifetime.
    /// </summary>
    private static readonly ConcurrentDictionary<string, StatusActivity> StreamActivities = new();

    /// <summary>
    /// Starts in flight. VRChat fires several getvideo requests for the same video within a second, and a
    /// session is only published at the end of a multi-second start — without this they each spawn a
    /// pipeline and fight over the same directory.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task<ISabrSession?>>> Starting = new();

    /// <summary>Directory HLS sessions are written to; served by EmbedIO at <c>/hls</c>.</summary>
    public static string HlsRootPath { get; } = Path.Join(Program.DataPath, "hls");

    /// <summary>
    /// Whether the streamed media doubles as the cached copy, so the video is fetched once instead of twice.
    /// </summary>
    public static bool CacheConverges =>
        ConfigManager.Config is
        {
            SabrRestreamEnabled: true,
            CacheYouTube: true,
        };

    static SabrRestreamService()
    {
        Directory.CreateDirectory(HlsRootPath);
        CleanOrphanedSessions();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownAll();
        Task.Run(ReaperLoop);
    }

    /// <summary>
    /// Sessions are ephemeral — the raw fragments and muxed segments are a cache of one playback, not
    /// data worth keeping. A session directory holds the ENTIRE video (an hour of 4K is several GB), so
    /// anything left behind by a crash or a hard kill would sit there forever: the reaper only ever sees
    /// sessions this process started.
    /// </summary>
    private static void CleanOrphanedSessions()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(HlsRootPath))
            {
                try { Directory.Delete(dir, true); }
                catch (Exception ex) { Log.Debug(ex, "Could not remove orphaned SABR session {Dir}", dir); }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to clean orphaned SABR sessions in {Path}", HlsRootPath);
        }
    }

    /// <summary>
    /// Start (or reuse) a session for an uncached YouTube video and return the URL AVPro should play, or
    /// null if restreaming is disabled or unavailable.
    /// </summary>
    public static async Task<string?> TryGetRestreamUrlAsync(VideoInfo videoInfo)
    {
        if (!ConfigManager.Config.SabrRestreamEnabled)
            return null;
        if (videoInfo.UrlType != UrlType.YouTube || string.IsNullOrEmpty(videoInfo.VideoId))
            return null;

        var videoId = videoInfo.VideoId;

        if (FailedVideos.TryGetValue(videoId, out var failedAt))
        {
            if (DateTime.UtcNow - failedAt < FailedRetryAfter)
            {
                Log.Information("SABR failed for {VideoId} recently; not restreaming it", videoId);
                return null;
            }
            FailedVideos.TryRemove(videoId, out _);
        }

        if (Sessions.TryGetValue(videoId, out var existing))
        {
            if (existing.Failed)
            {
                TearDown(videoId, existing, "failed");
                return null;
            }
            existing.Touch();
            return PlaybackUrlFor(videoId);
        }

        var starter = Starting.GetOrAdd(videoId, _ => new Lazy<Task<ISabrSession?>>(
            () => StartSessionAsync(videoInfo), LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            var session = await starter.Value;
            if (session == null)
                return null;

            Sessions[videoId] = session;
            SessionVideos[videoId] = videoInfo;
            // Several getvideo requests can land for the same video; only the first should create the
            // status activity (the losers dispose their own so nothing leaks).
            if (!StreamActivities.ContainsKey(videoId))
            {
                var activity = StatusService.Begin(StatusCategory.Streaming,
                    string.Format(Localizer.Get("StatusStreaming"), videoId));
                if (!StreamActivities.TryAdd(videoId, activity))
                    activity.Dispose();
            }
            return PlaybackUrlFor(videoId);
        }
        catch (Exception ex)
        {
            // A video YouTube reports as gone (deleted/private/removed) is an expected outcome, not a
            // fault — remember it so the caller can refuse the next request without another YouTube hit,
            // and log it quietly. Firing Log.Error here would pop an error dialog for a perfectly normal
            // "that video doesn't exist". Genuine failures (PO token, no formats, muxer) still error out.
            if (UnavailableVideoCache.IsUnavailabilityError(ex.Message))
            {
                UnavailableVideoCache.Mark(videoId);
                Log.Information("SABR: YouTube video {VideoId} is unavailable; not restreaming it", videoId);
            }
            else
            {
                Log.Error(ex, "Failed to start SABR HLS session for {VideoId}", videoId);
            }
            return null;
        }
        finally
        {
            Starting.TryRemove(videoId, out _);
        }
    }

    /// <summary>
    /// Whether the running session for this video is a live broadcast. Callers use it to skip anything
    /// that only makes sense for a finite video — above all queueing a cache download, which for a
    /// livestream would never finish.
    /// </summary>
    public static bool IsLiveSession(string videoId) =>
        Sessions.TryGetValue(videoId, out var session) && session is SabrLiveSession;

    private static string PlaybackUrlFor(string videoId) =>
        $"{ConfigManager.Config.YtdlpWebServerUrl.TrimEnd('/')}/hls/{videoId}/{HlsPlaylist.PlaylistName}";

    private static async Task<ISabrSession?> StartSessionAsync(VideoInfo videoInfo)
    {
        var videoId = videoInfo.VideoId;

        var maxHeight = ConfigManager.Config.YouTubeMaxResolution;

        var cookies = Program.IsCookiesEnabledAndValid() ? YtdlManager.CookiesPath : null;

        // Extract once, here, because liveness is only knowable from the extraction — and a live
        // broadcast needs an entirely different session. The result is handed to whichever session we
        // build, so this costs no extra yt-dlp run.
        // The one yt-dlp we ship is the SABR-capable build, used here purely as a link extractor (-J).
        var source = await SabrExtractor.ExtractAsync(videoInfo.VideoUrl, maxHeight, YtdlManager.YtdlPath,
            cookies, Log);

        if (source.IsLive)
        {
            if (!ConfigManager.Config.SabrLiveEnabled)
            {
                Log.Information("{VideoId} is a livestream and SabrLiveEnabled is off; using the normal path",
                    videoId);
                return null;
            }

            return await SabrLiveSession.StartAsync(videoId, source, HlsRootPath,
                YtdlManager.FfmpegPath, Log);
        }

        var session = await SabrHlsSession.StartAsync(videoId, videoInfo.VideoUrl, maxHeight, HlsRootPath,
            YtdlManager.YtdlPath, YtdlManager.FfmpegPath, cookies, Log, source);

        if (CacheConverges)
            session.OnFullyFetched = WriteCacheFileAsync;

        return session;
    }

    /// <summary>
    /// Turns the fully-fetched session into the cached file, so the video is fetched once rather than
    /// streamed and then downloaded all over again.
    /// </summary>
    private static async Task WriteCacheFileAsync(SabrHlsSession session)
    {
        var videoId = session.VideoId;

        var maxLengthMinutes = ConfigManager.Config.CacheYouTubeMaxLength;
        if (maxLengthMinutes > 0 && session.DurationMs > maxLengthMinutes * 60_000L)
        {
            Log.Information("Not caching {VideoId}: {Duration:0} min exceeds the {Max} min cache limit",
                videoId, session.DurationMs / 60_000.0, maxLengthMinutes);
            return;
        }

        // H.264/VP9 + Opus in MP4 — the same combination AVPro already plays in our HLS segments, so no
        // separate AAC fetch is needed. GetCachedFile falls back to .mp4 for the avpro=true case too.
        var fileName = $"{videoId}.mp4";
        var filePath = Path.Join(CacheManager.CachePath, fileName);
        if (File.Exists(filePath))
            return;

        try
        {
            var temp = filePath + ".part";
            await session.WriteCompleteFileAsync(temp);
            File.Move(temp, filePath, overwrite: true);

            CacheManager.AddToCache(fileName);
            Log.Information("Cached {VideoId} from the streamed fragments (no second download)", videoId);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to write the cache file for {VideoId}", videoId);
        }
    }

    /// <summary>
    /// Serves an <c>/hls</c> request: builds the segment (fetching or seeking as needed) so it exists
    /// before the static file module tries to send it. Also the session's only liveness signal.
    /// </summary>
    public static async Task EnsureAsync(string requestedPath)
    {
        // requestedPath is relative to the /hls base route, e.g. "/<videoId>/seg_00042.m4s".
        var parts = requestedPath.Trim('/').Split('/');
        if (parts.Length != 2)
            return;

        if (!Sessions.TryGetValue(parts[0], out var session))
            return;

        try
        {
            await session.EnsureAsync(parts[1]);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "SABR HLS request failed: {Path}", requestedPath);
        }

        // A dead session must not linger: the player keeps requesting segments, which keeps it from ever
        // going idle, so without this it would answer every request with a slow 404 indefinitely.
        if (session.Failed)
            TearDown(parts[0], session, "failed");
    }

    /// <summary>
    /// The current live playlist, or null when this is not a live session's playlist request.
    ///
    /// Live playlists are served by us rather than by EmbedIO's static file module, because that module
    /// emits <c>ETag</c>/<c>Last-Modified</c> and honours <c>If-None-Match</c>. A live playlist is
    /// rewritten every couple of seconds, and two rewrites inside one filesystem timestamp tick would
    /// let it answer <c>304 Not Modified</c> with a stale playlist — which stalls playback with no error
    /// anywhere. A finite VOD playlist never changes, so it is happily left to the file module.
    /// </summary>
    public static async Task<string?> TryGetLivePlaylistAsync(string requestedPath)
    {
        var parts = requestedPath.Trim('/').Split('/');
        if (parts.Length != 2 || parts[1] != HlsPlaylist.PlaylistName)
            return null;
        if (!Sessions.TryGetValue(parts[0], out var session) || session is not SabrLiveSession live)
            return null;

        try
        {
            await live.EnsureAsync(HlsPlaylist.PlaylistName);
            return await File.ReadAllTextAsync(Path.Combine(HlsRootPath, parts[0], HlsPlaylist.PlaylistName));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to serve live playlist: {Path}", requestedPath);
            return null;
        }
    }

    /// <summary>
    /// Guarantees the video ends up cached even when the streamed fetch could not supply it.
    ///
    /// A session only writes the cache file if it holds EVERY fragment — and seeking cancels the fill, so
    /// after someone scrubs around, the fetched fragments are scattered (0-40, 296-314, 500-530…) and
    /// there is no complete copy to save. That is correct (we must never write a truncated file), but on
    /// its own it would mean a seeked video is silently never cached at all, since convergence stops
    /// APIController from queueing the usual download. So on teardown, if the cache file isn't there,
    /// fall back to a normal download — a second fetch, but only in the case where we genuinely can't
    /// avoid it.
    /// </summary>
    private static void EnsureCached(VideoInfo videoInfo)
    {
        if (!CacheConverges)
            return; // APIController already queued the download

        var fileName = $"{videoInfo.VideoId}.mp4";
        if (File.Exists(Path.Join(CacheManager.CachePath, fileName)))
            return; // the session produced it from the streamed fragments

        Log.Information("SABR session for {VideoId} ended without a complete copy (seeking leaves gaps); " +
                        "queueing a normal download so it still gets cached", videoInfo.VideoId);
        VideoDownloader.QueueDownload(videoInfo);
    }

    private static async Task ReaperLoop()
    {
        while (true)
        {
            // Polled often, because the live timeout is short and every extra second of an unwatched
            // live session is bandwidth spent on nothing.
            await Task.Delay(TimeSpan.FromSeconds(5));
            foreach (var (id, session) in Sessions)
            {
                var isLive = session is SabrLiveSession;

                // A finished broadcast has nothing left to serve, so it need not wait out the idle
                // timeout — but give it a grace period so the player can drain what it already has.
                var ended = session is SabrLiveSession { Ended: true } &&
                            session.IdleFor > TimeSpan.FromSeconds(10);
                var failed = session.Failed;

                if (!ended && !failed && session.IdleFor <= (isLive ? LiveIdleTimeout : IdleTimeout))
                {
                    // The session is kept alive (for seeks / cache convergence) for the full idle window, but
                    // the "Streaming" indicator should only show while we're actually pulling fragments over
                    // SABR — otherwise it lingers on the status bar for the whole 2-minute reap after playback
                    // stopped. Live streams continuously, so its indicator stays until the (short) reap.
                    if (session is SabrHlsSession hls)
                        SyncStreamIndicator(id, hls.IsFetching);
                    continue;
                }

                TearDown(id, session, failed ? "failed" : ended ? "broadcast ended" : "idle");
            }
        }
    }

    /// <summary>Removes and disposes a session, once — the reaper and a request may race to do it.</summary>
    private static void TearDown(string id, ISabrSession session, string reason)
    {
        if (!Sessions.TryRemove(new KeyValuePair<string, ISabrSession>(id, session)))
            return;

        Log.Information("Tearing down SABR session for {VideoId} ({Reason}, idle {Idle:g})",
            id, reason, session.IdleFor);
        if (session.Failed)
            FailedVideos[id] = DateTime.UtcNow;
        if (StreamActivities.TryRemove(id, out var activity))
            activity.Dispose();

        // Do this BEFORE Dispose: it deletes the session directory, and with it any chance of
        // telling whether we actually got the video cached. For a failed session this is what still
        // gets the video cached — the normal download does not go through SABR.
        // A live broadcast is never cached and has no "complete copy" to fall back to — queueing
        // a download for one would hand the single serial download worker a job that never ends.
        if (SessionVideos.TryRemove(id, out var videoInfo) && session is not SabrLiveSession)
            EnsureCached(videoInfo);

        session.Dispose();
    }

    /// <summary>
    /// Shows the "Streaming X" status while a VOD session is fetching over SABR and clears it when the fetch
    /// stops — recreated if a later seek starts fetching again. Called from the reaper poll.
    /// </summary>
    private static void SyncStreamIndicator(string videoId, bool fetching)
    {
        if (fetching)
        {
            if (StreamActivities.ContainsKey(videoId))
                return;
            var activity = StatusService.Begin(StatusCategory.Streaming,
                string.Format(Localizer.Get("StatusStreaming"), videoId));
            if (!StreamActivities.TryAdd(videoId, activity))
                activity.Dispose();
        }
        else if (StreamActivities.TryRemove(videoId, out var activity))
        {
            activity.Dispose();
        }
    }

    private static void ShutdownAll()
    {
        foreach (var (id, session) in Sessions)
        {
            Sessions.TryRemove(id, out _);
            SessionVideos.TryRemove(id, out _);
            if (StreamActivities.TryRemove(id, out var activity))
                activity.Dispose();
            session.Dispose(); // app is exiting; no point queueing a download
        }
    }
}
