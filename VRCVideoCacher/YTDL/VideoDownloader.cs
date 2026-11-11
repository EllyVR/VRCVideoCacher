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

    private static readonly LinkedList<VideoInfo> DownloadQueue = new();
    private static readonly Lock QueueLock = new();
    private static readonly ConcurrentDictionary<string, List<TaskCompletionSource<bool>>> Waiters = new();

    // Events for UI
    public static event Action<VideoInfo>? OnDownloadStarted;
    public static event Action<VideoInfo, bool>? OnDownloadCompleted;
    public static event Action? OnQueueChanged;

    // Current download tracking
    private static VideoInfo? _currentDownload;
    private static bool _isExit;

    private static string GetDownloadKey(VideoInfo info) => $"{info.VideoId}_{info.DownloadFormat}";

    static VideoDownloader()
    {
        Task.Run(DownloadThread);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => OnExit();
    }

    private static async Task DownloadThread()
    {
        while (!Volatile.Read(ref _isExit))
        {
            if (Volatile.Read(ref _isExit)) break;
            await Task.Delay(100);

            VideoInfo? queueItem;
            lock (QueueLock)
            {
                if (DownloadQueue.Count == 0)
                {
                    _currentDownload = null;
                    continue;
                }

                queueItem = DownloadQueue.First?.Value;
                if (queueItem == null)
                    continue;

                DownloadQueue.RemoveFirst();
                _currentDownload = queueItem;
            }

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
                    case UrlType.NicoVideo:
                        success = await DownloadNicoVideo(queueItem);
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

    public static void QueueDownload(VideoInfo videoInfo, bool highPriority = false)
    {
        lock (QueueLock)
        {
            if (_currentDownload != null &&
                _currentDownload.VideoId == videoInfo.VideoId &&
                _currentDownload.DownloadFormat == videoInfo.DownloadFormat)
                return;

            var existingNode = DownloadQueue.First;
            while (existingNode != null)
            {
                if (existingNode.Value.VideoId == videoInfo.VideoId &&
                    existingNode.Value.DownloadFormat == videoInfo.DownloadFormat)
                {
                    if (highPriority && existingNode != DownloadQueue.First)
                    {
                        DownloadQueue.Remove(existingNode);
                        DownloadQueue.AddFirst(videoInfo);
                        OnQueueChanged?.Invoke();
                    }

                    return;
                }

                existingNode = existingNode.Next;
            }

            if (highPriority)
                DownloadQueue.AddFirst(videoInfo);
            else
                DownloadQueue.AddLast(videoInfo);

            OnQueueChanged?.Invoke();
        }
    }

    public static async Task<bool> DownloadAndWaitAsync(VideoInfo videoInfo, TimeSpan timeout, bool highPriority = true)
    {
        var ext = videoInfo.DownloadFormat.ToString().ToLower();
        var fileName = $"{videoInfo.VideoId}.{ext}";
        var filePath = Path.Join(CacheManager.CachePath, fileName);
        if (File.Exists(filePath))
            return true;

        if (videoInfo.DownloadFormat != DownloadFormat.MP4)
        {
            // Another container is already cached (e.g. the MP4 written by SABR cache convergence),
            // and GetCachedFile serves it for AVPro too, so there is nothing left to download.
            var mp4Path = Path.Join(CacheManager.CachePath, $"{videoInfo.VideoId}.mp4");
            if (File.Exists(mp4Path))
                return true;
        }

        var key = GetDownloadKey(videoInfo);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var list = Waiters.GetOrAdd(key, _ => []);
        lock (list)
            list.Add(tcs);

        QueueDownload(videoInfo, highPriority);

        if (File.Exists(filePath))
        {
            if (Waiters.TryGetValue(key, out var existingList))
                lock (existingList)
                    existingList.Remove(tcs);

            return true;
        }

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(timeout, cts.Token));
            if (completedTask == tcs.Task)
            {
                await cts.CancelAsync();
                return await tcs.Task;
            }

            Log.Warning("DownloadAndWaitAsync timed out for {VideoId}", videoInfo.VideoId);
            return false;
        }
        finally
        {
            if (Waiters.TryGetValue(key, out var existingList))
                lock (existingList)
                    existingList.Remove(tcs);
        }
    }

    public static void ClearQueue()
    {
        lock (QueueLock)
        {
            DownloadQueue.Clear();
            OnQueueChanged?.Invoke();
        }
    }

    // Public accessors for UI
    public static IReadOnlyList<VideoInfo> GetQueueSnapshot()
    {
        lock (QueueLock)
            return [.. DownloadQueue];
    }

    public static int GetQueueCount()
    {
        lock (QueueLock)
            return DownloadQueue.Count;
    }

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

    private static async Task<bool> DownloadNicoVideo(VideoInfo videoInfo)
    {
        if (!ProcessArgs.IsSafeId(videoInfo.VideoId))
        {
            Log.Error("Refusing to download NicoNico video with unsafe video ID: {VideoId}", videoInfo.VideoId);
            return false;
        }

        using var tempDir = new TempDir();
        var tempDownloadPath = Path.Join(tempDir.FullName, TempDownloadMp4Name);

        var url = videoInfo.VideoUrl;
        // SECURITY: never interpolate the URL raw — see ProcessArgs.
        if (!ProcessArgs.TryUrlArg(url, out var urlArg))
        {
            Log.Error("Refusing to download NicoNico video with unsafe URL: {Url}", url);
            return false;
        }

        using var process = new Process();
        process.StartInfo = new()
        {
            FileName = YtdlManager.YtdlPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // NicoVideo playback only supports MP4.
            Arguments = $"-q --ignore-config -o \"{tempDownloadPath}\" --remux-video mp4 {urlArg}"
        };

        Log.Information("Downloading NicoNico Video: {Args}", process.StartInfo.Arguments);
        process.Start();
        await process.WaitForExitAsync();
        var error = (await process.StandardError.ReadToEndAsync()).Trim();

        if (process.ExitCode != 0)
        {
            Log.Error("Failed to download NicoNico Video: {ExitCode} {Url} {Error}", process.ExitCode, url, error);
            return false;
        }

        await Task.Delay(100);

        var fileName = $"{videoInfo.VideoId}.{videoInfo.DownloadFormat.ToString().ToLower()}";
        var filePath = Path.Join(CacheManager.CachePath, fileName);
        if (File.Exists(filePath))
        {
            Log.Error("File already exists, canceling...");
            try
            {
                if (File.Exists(tempDownloadPath))
                    File.Delete(tempDownloadPath);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to delete temp file: {Ex}", ex.ToString());
            }
            return false;
        }

        if (File.Exists(tempDownloadPath))
            File.Move(tempDownloadPath, filePath);
        else
        {
            Log.Error("Failed to download NicoNico Video: {Url}", url);
            return false;
        }

        CacheManager.AddToCache(fileName);
        Log.Information("NicoNico Video Downloaded: {Url}", $"{ConfigManager.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }

    private static void OnExit()
    {
        Interlocked.Exchange(ref _isExit, true);
    }
}