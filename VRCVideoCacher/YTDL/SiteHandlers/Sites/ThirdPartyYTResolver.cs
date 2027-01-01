using Serilog;
using VRCVideoCacher.Models;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

public class ThirdPartyYTResolver : ISiteHandler
{
    private static readonly ILogger Log = Program.Logger.ForContext<ThirdPartyYTResolver>();

    // AllowAutoRedirect=false so we can check each hop and stop as soon as
    // the destination is a URL a specific handler recognises
    private static readonly HttpClient NoAutoRedirectClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        DefaultRequestHeaders = { { "User-Agent", "VRCVideoCacher" } }
    };

    private readonly HttpClient _client;

    public ThirdPartyYTResolver() : this(NoAutoRedirectClient) { }

    /// <summary>Overload so tests can drive the redirect chain with a stub handler.</summary>
    public ThirdPartyYTResolver(HttpClient client) => _client = client;

    public bool CanHandle(Uri uri) => false; // rewrite only

    public Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro) => Task.FromResult<VideoInfo?>(null);

    public async Task<string> RewriteUrl(string url, Uri uri)
    {
        if (SiteHandlerRegistry.HasSpecificHandler(uri))
            return url;

        const int maxHops = 5;
        var current = url;

        for (var i = 0; i < maxHops; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, current);
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(req);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Only a check for redirects. The player may still be able to open the URL itself.
                Log.Warning("Failed to check {URL} for redirects: {Error}", current, ex.Message);
                break;
            }
            using var res = response;

            var location = res.Headers.Location;
            if (location == null)
                break;

            // Resolve relative redirects against the current URL.
            // SECURITY: the Location header is attacker-controlled. Use AbsoluteUri (the escaped form),
            // never ToString(), which hands back literal quotes/spaces that can break out of the yt-dlp
            // command line (reported RCE: Location: https://x@evil/v.mp4" --exec "cmd /c ...).
            Uri resolved;
            try
            {
                resolved = location.IsAbsoluteUri ? location : new Uri(new Uri(current), location);
            }
            catch (UriFormatException)
            {
                break;
            }

            if (!ProcessArgs.TryCanonicalizeUrl(resolved.OriginalString, out var next)
                || !Uri.TryCreate(next, UriKind.Absolute, out var nextUri)
                || (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps))
            {
                Log.Warning("Ignoring unsafe redirect target from {URL}", current);
                break;
            }

            // Stop as soon as the redirect target has a specific handler
            if (SiteHandlerRegistry.HasSpecificHandler(nextUri))
            {
                Log.Information("Resolved redirect: {URL} -> {Resolved}", url, next);
                return next;
            }

            current = next;

            var status = (int)res.StatusCode;
            if (status is < 300 or >= 400)
                break;
        }

        if (current != url)
        {
            Log.Information("Resolved redirect: {URL} -> {Resolved}", url, current);
            if (Uri.TryCreate(current, UriKind.Absolute, out var finalUri) && !SiteHandlerRegistry.HasSpecificHandler(finalUri))
                Log.Warning("Resolved URL has no specific handler, will use generic: {URL}", current);
        }

        return current;
    }

    public List<string> GetYtdlpArguments(Uri uri, bool avPro) => [];
}
