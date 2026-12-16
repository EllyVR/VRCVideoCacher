using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Jeek.Avalonia.Localization;
using Serilog;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.YTDL;

public class VideoDownloader
{
    private const string TempDownloadMp4Name = "_tempVideo.mp4";
    private const string TempDownloadMkvName = "_tempVideo.mkv";
    private static readonly ILogger Log = Program.Logger.ForContext<VideoDownloader>();
    private static readonly HttpClient HttpClient = new()
    {
        DefaultRequestHeaders = { { "User-Agent", "VRCVideoCacher" } }
    };
    private static readonly ConcurrentQueue<VideoInfo> DownloadQueue = new();

    // Events for UI
    public static event Action<VideoInfo>? OnDownloadStarted;
    public static event Action<VideoInfo, bool>? OnDownloadCompleted;
    public static event Action? OnQueueChanged;

    // Current download tracking
    private static VideoInfo? _currentDownload;

    static VideoDownloader()
    {
        Task.Run(DownloadThread);
    }

    private static async Task DownloadThread()
    {
        while (true)
        {
            await Task.Delay(100);
            if (DownloadQueue.IsEmpty)
            {
                _currentDownload = null;
                continue;
            }

            DownloadQueue.TryDequeue(out var queueItem);
            if (queueItem == null)
                continue;

            _currentDownload = queueItem;
            OnDownloadStarted?.Invoke(queueItem);

            // Indeterminate: the download runs through a yt-dlp subprocess (YouTube) or a redirected HTTP
            // fetch, neither of which reports a clean byte total here. Shows a spinner + which video.
            using var activity = StatusService.Begin(StatusCategory.Downloading,
                string.Format(Localizer.Get("StatusDownloading"), queueItem.VideoId));

            var success = false;
            try
            {
                switch (queueItem.UrlType)
                {
                    case UrlType.YouTube:
                        success = await DownloadYouTubeVideo(queueItem);
                        break;
                    case UrlType.PyPyDance:
                        success = await DownloadVideoWithId(queueItem);
                        break;
                    case UrlType.VRDancing:
                        success = await DownloadVRDancingVideoWithId(queueItem);
                        break;
                    case UrlType.Other:
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }
            catch (Exception ex)
            {
                Log.Error("Exception during download: {Ex}", ex.ToString());
                success = false;
            }

            OnDownloadCompleted?.Invoke(queueItem, success);
            OnQueueChanged?.Invoke();
            _currentDownload = null;
        }
    }

    public static void QueueDownload(VideoInfo videoInfo)
    {
        if (DownloadQueue.Any(x => x.VideoId == videoInfo.VideoId &&
                                   x.DownloadFormat == videoInfo.DownloadFormat))
        {
            // Log.Information("URL is already in the download queue.");
            return;
        }
        if (_currentDownload != null &&
            _currentDownload.VideoId == videoInfo.VideoId &&
            _currentDownload.DownloadFormat == videoInfo.DownloadFormat)
        {
            // Log.Information("URL is already being downloaded.");
            return;
        }

        DownloadQueue.Enqueue(videoInfo);
        OnQueueChanged?.Invoke();
    }

    /// <summary>
    /// In-flight pre-downloads. VRChat retries a URL lookup it considers failed, and a rhythm-game world
    /// asks again when the player reselects the song, so the same video can arrive several times while the
    /// first download is still running. They must all join that one download rather than start their own.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task<bool>>> PreDownloads = new();

    /// <summary>
    /// Downloads the video now and waits for it, instead of queueing it behind whatever else is pending.
    /// This is what lets a request answer with a finished local file rather than a restream.
    ///
    /// Returns true only when the file landed in the cache within <paramref name="budget"/>. On timeout it
    /// returns false but leaves the download running: the bytes are already half-fetched, and abandoning
    /// them would make the next play pay for the same wait again.
    /// </summary>
    public static async Task<bool> PreDownloadAsync(VideoInfo videoInfo, TimeSpan budget)
    {
        if (string.IsNullOrEmpty(videoInfo.VideoId) || videoInfo.UrlType != UrlType.YouTube)
            return false;

        var key = $"{videoInfo.VideoId}:{videoInfo.DownloadFormat}";
        var download = PreDownloads.GetOrAdd(key, k => new Lazy<Task<bool>>(
            () => RunPreDownloadAsync(k, videoInfo), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        if (await Task.WhenAny(download, Task.Delay(budget)) != download)
        {
            Log.Information("Pre-download of {VideoId} is taking longer than {Seconds}s, " +
                            "falling back for this play and finishing in the background",
                videoInfo.VideoId, budget.TotalSeconds);
            return false;
        }

        return await download;
    }

    private static async Task<bool> RunPreDownloadAsync(string key, VideoInfo videoInfo)
    {
        _currentDownload = videoInfo;
        OnDownloadStarted?.Invoke(videoInfo);
        var success = false;
        try
        {
            success = await DownloadYouTubeVideo(videoInfo);
        }
        catch (Exception ex)
        {
            Log.Error("Exception during pre-download: {Ex}", ex.ToString());
        }
        finally
        {
            PreDownloads.TryRemove(key, out _);
            OnDownloadCompleted?.Invoke(videoInfo, success);
            OnQueueChanged?.Invoke();
            if (ReferenceEquals(_currentDownload, videoInfo))
                _currentDownload = null;
        }
        return success;
    }

    public static void ClearQueue()
    {
        DownloadQueue.Clear();
        OnQueueChanged?.Invoke();
    }

    // Public accessors for UI
    public static IReadOnlyList<VideoInfo> GetQueueSnapshot() => DownloadQueue.ToArray();
    public static int GetQueueCount() => DownloadQueue.Count;
    public static VideoInfo? GetCurrentDownload() => _currentDownload;

    private static async Task<bool> DownloadYouTubeVideo(VideoInfo videoInfo)
    {
        var url = videoInfo.VideoUrl;

        // Don't run yt-dlp against a video we already know is gone — both to spare the download the two
        // YouTube hits below (id lookup + download) and to avoid the failure spam that gets us bot-checked.
        if (UnavailableVideoCache.IsUnavailable(videoInfo.VideoId))
        {
            Log.Information("Skipping download of known-unavailable YouTube video {VideoId}", videoInfo.VideoId);
            return false;
        }

        string? videoId;
        try
        {
            videoId = await VideoId.TryGetYouTubeVideoId(url);
            // The id comes from yt-dlp's JSON output and goes onto a command line below — only accept a plain id.
            if (!ProcessArgs.IsSafeId(videoId))
            {
                Log.Warning("Invalid YouTube URL: {URL}", url);
                return false;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Not downloading YouTube video: {URL} {ex}", url, ex.ToString());
            return false;
        }

        using var tempDir = new TempDir();
        var tempDownloadMp4Path = Path.Join(tempDir.FullName, TempDownloadMp4Name);
        var tempDownloadMkvPath = Path.Join(tempDir.FullName, TempDownloadMkvName);

        var args = new List<string>();
        args.Add("-q");

        var process = new Process
        {
            StartInfo =
            {
                FileName = YtdlManager.YtdlPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            }
        };

        var maxHeight = ConfigManager.Config.YouTubeMaxResolution;

        if (videoInfo.DownloadFormat == DownloadFormat.MKV)
        {
            // process.StartInfo.Arguments = $"-q -o \"{TempDownloadMp4Path}\" -f \"bv*[height<={maxHeight}][vcodec~='^(avc|h264)']+ba[ext=m4a]/bv*[height<={maxHeight}][vcodec!=av01][vcodec!=vp9.2][protocol^=http]\" --remux-video mp4 {additionalArgs} -- \"{videoId}\"";
            var audioArg = string.IsNullOrEmpty(ConfigManager.Config.YtdlpDubLanguage)
                ? "+ba[acodec~='^(mp4a|opus)']"
                : $"+(ba[language={ConfigManager.Config.YtdlpDubLanguage}]/ba)[acodec~='^(mp4a|opus)']";

            var formatString = "";

            if (ConfigManager.Config.YtdlpAllowAV1)
                formatString += $"bv*[height<={maxHeight}][vcodec~='^av01'][dynamic_range='SDR']{audioArg}/";

            if (ConfigManager.Config.AllowVP9)
                formatString += $"bv*[height<={maxHeight}][vcodec~='^(vp9|vp09)'][dynamic_range='SDR']{audioArg}/";

            // Always allow downloading H.264 as a backup. If vp9 is disabled we need this,
            // otherwise we might not be able to download videos without AV1 formats
            // For the SABR branch of yt-dlp, we don't need a trailing /b here, as we should
            // always be able to use SABR to download a preferable split format.
            formatString += $"bv*[height<={maxHeight}][vcodec~='^(h264|avc1)'][dynamic_range='SDR']{audioArg}";
            
            args.Add($"-o \"{tempDownloadMkvPath}\"");
            args.Add($"-f \"{formatString}\"");
            args.Add($"--remux-video mkv");
        }
        else
        {
            // Potato mode.
            var audioArgPotato = string.IsNullOrEmpty(ConfigManager.Config.YtdlpDubLanguage)
                ? "+ba[ext=m4a]"
                : $"+(ba[ext=m4a][language={ConfigManager.Config.YtdlpDubLanguage}]/ba[ext=m4a])";
            args.Add($"-o \"{tempDownloadMp4Path}\"");
            var potatoMaxHeight = Math.Clamp(maxHeight, 360, 1080);
            args.Add($"-f \"bv*[height<={potatoMaxHeight}][vcodec~='^(avc|h264)']{audioArgPotato}/bv*[height<={potatoMaxHeight}][vcodec~='^av01'][dynamic_range='SDR']{audioArgPotato}\"");
            args.Add("--remux-video mp4");
            // $@"-f best/bestvideo[height<=?720]+bestaudio {url} " %(id)s.%(ext)s
        }

        process.StartInfo.Arguments = YtdlManager.GenerateYtdlArgs(args, $"-- \"{videoId}\"");
        Log.Information("Downloading YouTube Video: {Args}", process.StartInfo.Arguments);

        // yt-dlp rewrites the cookie jar on exit; overlapping this download with a URL resolution
        // corrupts the session and gets us bot-checked. See YtdlCookieJar.
        string error;
        using (await YtdlCookieJar.AcquireAsync())
        {
            process.Start();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            error = (await stderr).Trim();
        }

        if (process.ExitCode != 0)
        {
            Log.Error("Failed to download YouTube Video: {exitCode} {URL} {error}", process.ExitCode, url, error);
            if (error.Contains("Sign in to confirm you’re not a bot"))
                Log.Error("Fix this error by following these instructions: https://github.com/clienthax/VRCVideoCacherBrowserExtension");

            return false;
        }
        Thread.Sleep(100);

        var fileName = $"{videoId}.{videoInfo.DownloadFormat.ToString().ToLower()}";
        var filePath = Path.Join(CacheManager.CachePath, fileName);
        if (File.Exists(filePath))
        {
            Log.Error("File already exists, canceling...");
            try
            {
                if (File.Exists(tempDownloadMp4Path))
                    File.Delete(tempDownloadMp4Path);
                if (File.Exists(tempDownloadMkvPath))
                    File.Delete(tempDownloadMkvPath);
            }
            catch (Exception ex)
            {
                Log.Error("Failed to delete temp file: {ex}", ex.ToString());
            }
            return false;
        }

        if (File.Exists(tempDownloadMp4Path))
        {
            File.Move(tempDownloadMp4Path, filePath);
        }
        else if (File.Exists(tempDownloadMkvPath))
        {
            File.Move(tempDownloadMkvPath, filePath);
        }
        else
        {
            Log.Error("Failed to download YouTube Video: {URL}", url);
            return false;
        }

        CacheManager.AddToCache(fileName);
        Log.Information("YouTube Video Downloaded: {URL}", $"{ConfigManager.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }

    private static async Task<bool> DownloadVRDancingVideoWithId(VideoInfo videoInfo)
    {
        using var tempDir = new TempDir();
        var tempDownloadMp4Path = Path.Join(tempDir.FullName, TempDownloadMp4Name);

        var url = videoInfo.VideoUrl;
        var process = new Process
        {
            StartInfo =
            {
                FileName = YtdlManager.YtdlPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            }
        };
        // SECURITY: never interpolate the URL raw — see ProcessArgs. (This line was the reported RCE.)
        if (!ProcessArgs.TryUrlArg(url, out var urlArg))
        {
            Log.Error("Refusing to download VRDancing video with unsafe URL: {URL}", url);
            return false;
        }
        process.StartInfo.Arguments = $"-q --ignore-config -o \"{tempDownloadMp4Path}\" --remux-video mp4 {urlArg}";
        Log.Information("Downloading VRDancing Video: {Args}", process.StartInfo.Arguments);
        process.Start();
        await process.WaitForExitAsync();
        var error = await process.StandardError.ReadToEndAsync();
        error = error.Trim();
        if (process.ExitCode != 0)
        {
            Log.Error("Failed to download VRDancing Video: {exitCode} {URL} {error}", process.ExitCode, url, error);
            return false;
        }
        Thread.Sleep(100);

        var fileName = $"{videoInfo.VideoId}.{videoInfo.DownloadFormat.ToString().ToLower()}";
        var filePath = Path.Join(CacheManager.CachePath, fileName);
        if (File.Exists(filePath))
        {
            Log.Error("File already exists, canceling...");
            try
            {
                if (File.Exists(tempDownloadMp4Path))
                    File.Delete(tempDownloadMp4Path);
            }
            catch (Exception ex)
            {
                Log.Error("Failed to delete temp file: {ex}", ex.ToString());
            }

            return false;
        }
        if (File.Exists(tempDownloadMp4Path))
        {
            File.Move(tempDownloadMp4Path, filePath);
        }
        else
        {
            Log.Error("Failed to download VRDancing Video: {URL}", url);
            return false;
        }

        CacheManager.AddToCache(fileName);
        Log.Information("VRDancing Video Downloaded: {URL}", $"{ConfigManager.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }

    private static async Task<bool> DownloadVideoWithId(VideoInfo videoInfo)
    {
        using var tempDir = new TempDir();
        var tempDownloadMp4Path = Path.Join(tempDir.FullName, TempDownloadMp4Name);

        Log.Information("Downloading Video: {URL}", videoInfo.VideoUrl);
        var url = videoInfo.VideoUrl;
        var response = await HttpClient.GetAsync(url);
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            Log.Information("Redirected to: {URL}", response.Headers.Location);
            url = response.Headers.Location?.ToString();
            response = await HttpClient.GetAsync(url);
        }
        if (!response.IsSuccessStatusCode)
        {
            Log.Error("Failed to download video: {URL}", url);
            return false;
        }

        await using var stream = await response.Content.ReadAsStreamAsync();
        await using var fileStream = new FileStream(tempDownloadMp4Path, FileMode.Create, FileAccess.Write, FileShare.None);
        await stream.CopyToAsync(fileStream);
        fileStream.Close();
        response.Dispose();
        await Task.Delay(10);

        var fileName = $"{videoInfo.VideoId}.{videoInfo.DownloadFormat.ToString().ToLower()}";
        var filePath = Path.Join(CacheManager.CachePath, fileName);
        if (File.Exists(tempDownloadMp4Path))
        {
            File.Move(tempDownloadMp4Path, filePath);
        }
        else
        {
            Log.Error("Failed to download Video: {URL}", url);
            return false;
        }

        CacheManager.AddToCache(fileName);
        Log.Information("Video Downloaded: {URL}", $"{ConfigManager.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }
}