using System.Text.RegularExpressions;
using Serilog;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services.Sabr;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

public class YouTubeHandler : ISiteHandler
{
    private static readonly ILogger Log = Program.Logger.ForContext<YouTubeHandler>();
    private static readonly string[] Hosts = ["youtube.com", "youtu.be", "www.youtube.com", "m.youtube.com", "music.youtube.com"];
    private static readonly Regex IdRegex = new(@"(?:youtube\.com\/(?:[^\/\n\s]+\/\S+\/|(?:v|e(?:mbed)?)\/|live\/|\S*?[?&]v=)|youtu\.be\/)([a-zA-Z0-9_-]{11})");
    private static int MaxHeight => Math.Min(ConfigManager.Config.YouTubeMaxResolution, 1080);
    private static int PotatoMaxHeight => Math.Clamp(ConfigManager.Config.YouTubeMaxResolution, 360, 1080);
    private static string AVProFormat => $"(mp4/best)[height<=?{MaxHeight}][height>=?64][width>=?64][protocol!=sabr]";
    private static string UnityPlayerFormat => $"(mp4/best)[vcodec!^=av01][vcodec!^=vp09][vcodec!^=vp9][height<=?{PotatoMaxHeight}][height>=?64][width>=?64][protocol^=http]";

    public bool CanHandle(Uri uri) => Hosts.Contains(uri.Host);

    public Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro)
    {
        string? videoId = null;

        var match = IdRegex.Match(url);
        if (match.Success)
            videoId = match.Groups[1].Value;
        else if (uri.AbsolutePath.StartsWith("/shorts/"))
            videoId = uri.AbsolutePath.Split('/')[^1];
        else if (uri.AbsolutePath.TrimEnd('/').EndsWith("/live"))
            videoId = "live";

        if (string.IsNullOrEmpty(videoId))
        {
            Log.Warning("Failed to parse video ID from YouTube URL: {URL}", url);
            return Task.FromResult<VideoInfo?>(null);
        }

        videoId = videoId.Length > 11 ? videoId[..11] : videoId;

        return Task.FromResult<VideoInfo?>(new VideoInfo
        {
            VideoUrl = url,
            VideoId = videoId,
            UrlType = UrlType.YouTube,
            DownloadFormat = avPro ? DownloadFormat.MKV : DownloadFormat.MP4
        });
    }

    public List<string> GetYtdlpArguments(Uri uri, bool avPro)
    {
        var args = new List<string>
        {
        };

        if (avPro)
        {
            // Old method
            // args.Add("--impersonate=\"safari\"");
            // args.Add("--extractor-args=\"youtube:player_client=web\"");

            // Using the web_embedded client gets us the muxed m3u8's that aren't normally available otherwise.
            // These are the only streams that are compatible with AVPro currently due to WMF being unmaintained garbage.
            //
            // We leave the default yt-dlp clients in place for videos that aren't embeddable to at least get the 360p legacy format 18
            // "default" unfortunately cannot be replaced with the web client otherwise this will always fail if the video isn't embeddable.
            args.Add("--extractor-args=\"youtube:player_client=default,web_embedded\"");

            // Unsure as to whether YouTube has or will ever offer merged formats with anything other than H.264
            // but we should respect these options anyways.
            var formatFilters = "";
            if (!ConfigManager.Config.YtdlpAllowAV1)
                formatFilters += "[vcodec!^=av01]";

            if (!ConfigManager.Config.AllowVP9)
                formatFilters += "[vcodec!~='(vp9|vp09)']";

            // AVPro
            var lang = ConfigManager.Config.YtdlpDubLanguage;
            // If dub language is set, attempt to fetch, else use defaults.
            var format = !string.IsNullOrEmpty(lang)
                ? $"({AVProFormat}[language={lang}]/{AVProFormat})"
                : AVProFormat;
            args.Add($"-f \"{format}{formatFilters}\"");
        }
        else
        {
            // Unity Player (Potato mode)
            args.Add($"-f \"{UnityPlayerFormat}\"");
        }

        // Send a GVS PO token on the legacy path too, exactly as SABR does: YouTube increasingly
        // bot-checks token-less extractions, and this is what stops it. Non-Premium only (Premium needs
        // none — SabrExtractor.AccountIsPremium), and only when the provider is actually up so we never
        // stall or fail the legacy path on a provider that is disabled or still coming online.
        if (!SabrExtractor.AccountIsPremium && BgUtilPotProvider.IsReady)
            args.AddRange(BgUtilPotProvider.ExtractorArgs);

        return args;
    }

}