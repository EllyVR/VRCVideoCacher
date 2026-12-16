using Serilog;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

public class VRDancingHandler : ISiteHandler
{
    private static readonly ILogger Log = Program.Logger.ForContext<VRDancingHandler>();

    private static readonly string[] Hosts = ["na2.vrdancing.club", "eu2.vrdancing.club", "mpegts-beta.vrdancing.club"];

    // Match on the parsed host, never a string prefix: "https://eu2.vrdancing.club@evil.example/..." starts
    // with our prefix but its host is evil.example (the part before '@' is userinfo). Reject userinfo outright.
    public bool CanHandle(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(uri.UserInfo)
        && Hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);

    public Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro)
    {
        var code = url.TrimEnd('/').Split('/').Last();
        var videoId = VideoId.HashUrl(url);
        if (url.Contains("weekend"))
        {
            // Strip weekend session custom urls from caching. 
            return Task.FromResult<VideoInfo?>(new VideoInfo
            {
                VideoUrl = url,
                VideoId = videoId,
                UrlType = UrlType.Other,
                DownloadFormat = DownloadFormat.MP4
            });
            
        }
        

        // _ = Task.Run(async () =>
        // {
        //     await VRDancingAPIService.DownloadMetadata(code, videoId);
        // });

        return Task.FromResult<VideoInfo?>(new VideoInfo
        {
            VideoUrl = url,
            VideoId = videoId,
            UrlType = UrlType.VRDancing,
            DownloadFormat = DownloadFormat.MP4
        });
    }

    public List<string> GetYtdlpArguments(Uri uri, bool avPro) => [];

    public Task<string> RewriteUrl(string url, Uri uri) => Task.FromResult(url);

}