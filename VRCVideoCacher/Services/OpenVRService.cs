using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Serilog;
using Valve.VR;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.Services;

public class OpenVRService
{
    private static readonly ILogger Logger = Program.Logger.ForContext<OpenVRService>();
    /// <summary>
    /// SteamVR identifies an application by this key, and it keeps one registration and one auto-launch
    /// setting per key. A fork that reuses upstream's key therefore does not install alongside upstream —
    /// it takes the registration over, and whichever build ran last decides which binary SteamVR starts.
    /// Keeping a distinct key lets both be installed, each with its own auto-launch toggle. It must match
    /// <c>app_key</c> in manifest.vrmanifest.
    /// </summary>
    public const string AppKey = "com.github.hayate2789.vrcvideocacher";
    private const string ManifestFileName = "VRCVideoCacher.manifest.vrmanifest";
    public static readonly string ManifestPath = Path.Combine(Program.CurrentProcessPath, ManifestFileName);

    public static void Start()
    {
        if (!LaunchArgs.OVR)
            return;
        // Register as background app on a background thread with retry so SteamVR
        // doesn't activate theater mode, even if vrserver starts after us.
        Task.Run(async () =>
        {
            bool retry = true;

            while (retry)
            {
                retry = false;
                var initError = EVRInitError.None;
                try
                {
                    OpenVR.Init(ref initError, EVRApplicationType.VRApplication_Background);
                    switch (initError)
                    {
                        case EVRInitError.None:
                            await using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ManifestFileName)!)
                            await using (var file = File.Create(ManifestPath))
                                await stream.CopyToAsync(file);
                            var manifestError = OpenVR.Applications.AddApplicationManifest(ManifestPath, false);
                            if (manifestError != EVRApplicationError.None)
                            {
                                Logger.Warning("Failed to register startup manifest: {Error}", manifestError);
                            }
                            else
                            {
                                if (OpenVR.Applications.IsApplicationInstalled(AppKey))
                                {
                                    Logger.Information("Startup manifest registered successfully");

                                    Logger.Information("{AutoLaunchState} steamvr auto-launch", ConfigManager.Config.StartWithSteamVr ? "Enabling" : "Disabling");
                                    OpenVR.Applications.SetApplicationAutoLaunch(AppKey, ConfigManager.Config.StartWithSteamVr);
                                }
                                else
                                {
                                    Logger.Warning("Failed to register startup manifest");
                                }
                            }
                            if (LaunchArgs.CloseWithSteamVr || true)
                            {
                                await PollEventsUntilQuit();
                            }
                            break;
                        // Only retry if vrserver just isn't running yet
                        case EVRInitError.Init_HmdNotFound or EVRInitError.Init_HmdNotFoundPresenceFailed or EVRInitError.Init_NoServerForBackgroundApp:
                            await Task.Delay(TimeSpan.FromSeconds(5));
                            retry = true;
                            break;
                        default:
                            Logger.Information("Not available: {Error}", initError);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning("Exception during init: {Msg}", ex.Message);
                    return;
                }

                try
                {
                    OpenVR.Shutdown();
                }
                catch (Exception ex)
                {
                    Logger.Warning("Exception during shutdown: {Msg}", ex.Message);
                    return;
                }
            }
        });
    }

    public static bool TryRemoveManifest()
    {
        var initError = EVRInitError.None;
        try
        {
            OpenVR.Init(ref initError, EVRApplicationType.VRApplication_Utility);
        }
        catch (Exception ex)
        {
            Logger.Warning("Failed to load OpenVR: {Msg}", ex.Message);
            return false;
        }

        if (initError != EVRInitError.None)
        {
            Logger.Information("SteamVR not available ({Error}), falling back to appconfig.json", initError);
            return false;
        }

        try
        {
            if (OpenVR.Applications.IsApplicationInstalled(AppKey))
                OpenVR.Applications.SetApplicationAutoLaunch(AppKey, false);

            var error = OpenVR.Applications.RemoveApplicationManifest(ManifestPath);
            if (error != EVRApplicationError.None && error != EVRApplicationError.UnknownApplication)
            {
                Logger.Warning("Failed to remove SteamVR manifest: {Error}", error);
                return false;
            }

            Logger.Information("Unregistered from SteamVR");
            return true;
        }
        finally
        {
            OpenVR.Shutdown();
        }
    }

    private static async Task PollEventsUntilQuit()
    {
        var vrEvent = new VREvent_t();
        var eventSize = (uint)Marshal.SizeOf<VREvent_t>();

        bool quitApp = false;
        while (!quitApp)
        {
            await Task.Delay(500);

            if (OpenVR.System == null)
            {
                Logger.Warning("OpenVR system became unavailable, assuming SteamVR closed");
                quitApp = true;
            }
            else
            {
                while (OpenVR.System.PollNextEvent(ref vrEvent, eventSize))
                {
                    if ((EVREventType)vrEvent.eventType == EVREventType.VREvent_Quit)
                    {
                        Logger.Information("Received VREvent_Quit, shutting down");
                        quitApp = true;
                    }
                }
            }
        }

        if (LaunchArgs.HasGui && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                lifetime.Shutdown();
            });
        }
        else
        {
            Environment.Exit(0);
        }
    }
}
