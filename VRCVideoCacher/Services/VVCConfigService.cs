using System.Text.Json.Serialization;
using Avalonia.Threading;
using Newtonsoft.Json;
using Semver;
using Serilog;
using VRCVideoCacher.API;
using VRCVideoCacher.Views;

namespace VRCVideoCacher.Services;

public class VvcConfigService
{
    public static VvcConfig CurrentConfig = new();
    private static readonly HttpClient httpClient;
    public static event Action? OnApiConfigChanged;
    public static ILogger Logger = Log.ForContext<VvcConfigService>();
    static VvcConfigService()
    {
        httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.Add("User-Agent", $"VRCVideoCacher v{Program.Version}");
    }
    public static async Task GetConfig()
    {
        try
        {
            var req = await httpClient.GetAsync("https://vvc.ellyvr.dev/api/v1/config");
            //var req = await httpClient.GetAsync("http://localhost:5000/api/v1/videocacher/config");
            if (req.IsSuccessStatusCode)
            {
                var deserialized = JsonConvert.DeserializeObject<VvcConfig>(await req.Content.ReadAsStringAsync());
                if (deserialized != null)
                {
                    CurrentConfig = deserialized;
                    OnApiConfigChanged?.Invoke();
                    await CheckMinVer(deserialized);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to get config from Video Cacher API.");
        }
        
    }

    public static async Task CheckMinVer(VvcConfig config)
    {
        var currentVersion = SemVersion.Parse(Program.Version);
        var minVersion = SemVersion.Parse(config.minVer);
        if(SemVersion.ComparePrecedence(currentVersion, minVersion) < 0)
        {
            Logger.Warning("Current version {CurrentVersion} is lower than the minimum required version {MinVersion}.", currentVersion, minVersion);
            ApiController.Enabled = false;
            Dispatcher.UIThread.Post(() =>
            {
                var popup = new PopupWindow($"Your version of VRCVideoCacher ({currentVersion}) is lower than the minimum required version ({minVersion}). Please update to continue using the application.")
                {
                    Title = $"Minimum Version Required",
                    ShowActivated = false
                };
                popup.Show();
                popup.FlashTaskbar();
            });
        }
    }
}

public class VvcConfig
{
    [JsonPropertyName("motd")]
    public string Motd { get; set; } = string.Empty;

    [JsonPropertyName("retryCount")]
    public int RetryCount { get; set; } = 7;
    
    [JsonPropertyName("minVer")]
    public string minVer { get; set; }
}