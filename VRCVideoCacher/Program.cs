using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Avalonia;
using Serilog;
using SharpCompress.Common;
using VRCVideoCacher.API;
using VRCVideoCacher.Services;
using VRCVideoCacher.Services.Sabr;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;
#if STEAMRELEASE
using Steamworks;
#endif

namespace VRCVideoCacher;

internal sealed class Program
{
    // Versioning is YEAR.MONTH.RELEASE — set in the .csproj <Version> property
    public static readonly string Version =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";
    public const string BgUtilsVersion = "2.0.2.1";
    public const string Creator_Elly = "Elly";
    public const string Creator_Natsumi = "Natsumi";
    public const string Creator_Haxy = "Haxy";
    public const string Creator_Hauskaz = "Hauskaz";
    public const string Creator_DubyaDude = "DubyaDude";
    public static ILogger Logger = Log.ForContext("SourceContext", "Core");
    public static readonly string CurrentProcessPath = Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty;
    public static readonly string DataPath = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VRCVideoCacher");
    public static readonly string UtilsPath = Path.Join(DataPath, "Utils");
    public static readonly string DefaultCachePath = Path.Join(GetSystemCacheFolder(), "CachedAssets");
    public static event Action? OnCookiesUpdated;

    [STAThread]
    public static void Main(string[] args)
    {
        LaunchArgs.SetupArguments(args);
        DictionarySizeLimits.Lzma2 = 1024L * 1024 * 1024;
        // Must run before Steam API init — this process may be a privileged subprocess invoked by ElevatorManager
        HostsManager.TryRun();

        if (LaunchArgs.Uninstall)
        {
            LoggerUtils.AttachParentConsole();
            LoggerUtils.InitializeLogger();
            Logger = Log.ForContext("SourceContext", "Core");
            Uninstall.Run();
            Log.CloseAndFlush();
            Environment.Exit(0);
            return;
        }

#if STEAMRELEASE
        if (LaunchArgs.SteamSdk)
        {
            if (SteamAPI.RestartAppIfNecessary(new AppId_t(4296960)))
            {
                Environment.Exit(0);
                return;
            }

            if (!SteamAPI.Init())
            {
                Console.Error.WriteLine("SteamAPI.Init() failed. Make sure Steam is running.");
                Environment.Exit(1);
                return;
            }

            AppDomain.CurrentDomain.ProcessExit += (_, _) => SteamAPI.Shutdown();
        }
#endif

        if (Updater.RunUpdateHandler())
        {
            Environment.Exit(0);
            return;
        }
        var processes = Process.GetProcessesByName("VRCVideoCacher");
        if (processes.Length > 1)
        {
            if (LaunchArgs.KillExistingInstance)
            {
                foreach (var process in processes)
                {
                    if (process.Id != Environment.ProcessId)
                    {
                        try
                        {
                            process.Kill();
                            Logger.Information("Killed existing instance with PID {Pid} due to kill existing instance argument.", process.Id);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning(ex, "Failed to kill existing instance with PID {Pid}. It may still be running.", process.Id);
                        }
                    }
                }
            }
            else
            {
                Console.WriteLine("Application is already running, Exiting...");
                Environment.Exit(0);
            }
        }
        foreach (var process in processes)
            process.Dispose();

        LoggerUtils.InitializeLogger();
        Logger = Log.ForContext("SourceContext", "Core");

        Logger.Information("VRCVideoCacher version {Version} created by {Elly}, {Natsumi}, {Haxy}, {Hauskaz}, {DubyaDude}", Version, Creator_Elly, Creator_Natsumi, Creator_Haxy, Creator_Hauskaz, Creator_DubyaDude);

        TaskScheduler.UnobservedTaskException += LoggerUtils.OnUnobservedTaskException;
#if !DEBUG
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject != null && e.ExceptionObject is Exception ex)
            {
                LoggerUtils.LogUnhandledException(ex, "Unhandled exception");
            }
            Log.CloseAndFlush();
        };
#endif

        // Clean up before the dashboard can launch any tool verification processes.
        Directory.CreateDirectory(UtilsPath);
        BgUtilPotProvider.KillOrphanedInstances();

        if (!LaunchArgs.HasGui)
        {
            // Run backend only (console mode)
            InitVrcVideoCacher().GetAwaiter().GetResult();
            return;
        }

        // Start the UI
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static void InitializeUIBackend()
    {
        // Start backend on background thread
        Task.Run(async () =>
        {
            try
            {
                await InitVrcVideoCacher();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Backend error: {Message}", ex.Message);
            }
        });
    }

    private static async Task InitVrcVideoCacher()
    {
        try { Console.Title = $"VRCVideoCacher v{Version}"; } catch { /* GUI mode, no console */ }

        OpenVRService.Start();

        // Surface a fixed-port (9696) conflict up front — with the offending process — before WebServer
        // throws an opaque bind error. Reassignable ports (bgutil) handle themselves when they start.
        PortAudit.CheckWebServerPort();
        // SABRRELEASE: the version carries a "-sabr" suffix, which SemVer ranks BELOW the plain release —
        // so the updater would consider mainline "newer" and overwrite the test build. Never self-update
        // a feature-branch build.
#if !STEAMRELEASE && !SABRRELEASE
        await Updater.CheckForUpdates();
#endif
        Updater.Cleanup();
        if (Environment.CommandLine.Contains("--Reset"))
        {
            FileTools.RestoreAllYtdl();
            Environment.Exit(0);
        }
        if (Environment.CommandLine.Contains("--Hash"))
        {
            Console.WriteLine(GetYtdlpHash(false));
            if (OperatingSystem.IsLinux())
                Console.WriteLine(GetYtdlpHash(true));
            Environment.Exit(0);
        }
        Console.CancelKeyPress += (_, _) => Environment.Exit(0);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => OnAppQuit();

        await VvcConfigService.GetConfig();
        if (ConfigManager.Config.YtdlpAutoUpdate && !LaunchArgs.UseGlobalPath)
        {
            var ytdlpUpdate = YtdlManager.TryDownloadYtdlp();
            var denoUpdate = YtdlManager.TryDownloadDeno();
            // A working yt-dlp can serve requests while a newer one downloads (the swap happens only
            // once the download is complete), so only a missing or broken one holds up the web server.
            if (await YtdlManager.IsYtdlpUsable())
            {
                _ = ytdlpUpdate.ContinueWith(t => Logger.Error(t.Exception, "Background yt-dlp update failed"),
                    TaskContinuationOptions.OnlyOnFaulted);
                await denoUpdate;
            }
            else
            {
                await Task.WhenAll(ytdlpUpdate, denoUpdate);
            }
            YtdlManager.StartYtdlUpdaterThread();
            _ = YtdlManager.TryDownloadFfmpeg();
        }

        // Readiness checks may have arrived already; only now may they start the provider.
        BgUtilPotProvider.EnableStartup();
        if (ConfigManager.Config.SabrRestreamEnabled)
        {
            // SABR hands AVPro Opus-in-MP4, which an out-of-date Windows decodes as silent audio and
            // VRChat then shows as a video that never plays. Nothing in any log says so — hence the
            // explicit check. Runs off the startup path; it costs a decode of a ~1s clip.
            if (OperatingSystem.IsWindows())
                _ = OpusMp4Check.EnsureAsync();
        }

        if (OperatingSystem.IsWindows())
            AutoStartShortcut.TryUpdateShortcutPath();
        WebServer.Init();
        FileTools.BackupAllYtdl();
        await BulkPreCache.DownloadFileList();

        if (ConfigManager.Config.YtdlpUseCookies && !IsCookiesEnabledAndValid())
            Logger.Warning("No cookies found, please use the browser extension to send cookies or disable \"ytdlUseCookies\" in config.");

        CacheManager.Init();

        // run after init to avoid text spam blocking user input
        if (OperatingSystem.IsWindows())
            _ = WinGet.TryInstallPackages();

        await Task.Delay(-1);
    }

    private static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    public static void DeleteCookieFile()
    {
        if (File.Exists(YtdlManager.CookiesPath))
        {
            File.Delete(YtdlManager.CookiesPath);
            Logger.Information("Deleted cookie file.");
        }
    }

    public static bool DoesCookieFileExist()
    {
        return File.Exists(YtdlManager.CookiesPath);
    }

    public static bool IsCookiesEnabledAndValid()
    {
        if (!ConfigManager.Config.YtdlpUseCookies)
            return false;

        if (!File.Exists(YtdlManager.CookiesPath))
            return false;

        var cookies = File.ReadAllText(YtdlManager.CookiesPath);
        return IsCookiesValid(cookies);
    }

    public static bool IsCookiesValid(string cookies)
    {
        if (string.IsNullOrEmpty(cookies))
            return false;

        if (cookies.Contains("youtube.com") && cookies.Contains("LOGIN_INFO"))
            return true;

        return false;
    }

    public static async Task<bool?> ValidateCookiesAsync()
    {
        if (!IsCookiesEnabledAndValid())
            return null;

        try
        {
            var cookieContainer = new CookieContainer();
            var lines = await File.ReadAllLinesAsync(YtdlManager.CookiesPath);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                    continue;

                var parts = line.Split('\t');
                if (parts.Length < 7)
                    continue;

                try
                {
                    var domain = parts[0];
                    var path = parts[2];
                    var secure = parts[3].Equals("TRUE", StringComparison.OrdinalIgnoreCase);
                    var name = parts[5];
                    var value = parts[6];

                    cookieContainer.Add(new Cookie(name, value, path, domain) { Secure = secure });
                }
                catch
                {
                    // Skip malformed cookie lines
                }
            }

            using var handler = new HttpClientHandler();
            handler.AllowAutoRedirect = false;
            handler.CookieContainer = cookieContainer;
            handler.UseCookies = true;
            using var client = new HttpClient(handler);
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await client.GetAsync("https://www.youtube.com/new", cts.Token);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception ex)
        {
            Logger.Warning("Failed to validate cookies online: {Error}", ex.ToString());
            return null;
        }
    }

    public static Stream GetYtDlpStub(bool useLinuxStub)
    {
        string prefix = useLinuxStub ? "_linux" : ".exe";
        return GetEmbeddedResource($"VRCVideoCacher.yt-dlp-stub{prefix}");
    }

    public static Stream GetEmbeddedResource(string resourceName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
            throw new Exception($"{resourceName} not found in resources.");

        return stream;
    }

    public static string GetYtdlpHash(bool useLinuxStub)
    {
        var stream = GetYtDlpStub(useLinuxStub);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        stream.Dispose();
        return ComputeBinaryContentHash(ms.ToArray());
    }

    public static string ComputeBinaryContentHash(byte[] base64)
    {
        return Convert.ToBase64String(SHA256.HashData(base64));
    }

    private static string GetSystemCacheFolder()
    {
        if (OperatingSystem.IsWindows())
            return DataPath;

        var cachePath = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (string.IsNullOrEmpty(cachePath))
            cachePath = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");

        return Path.Join(cachePath, "VRCVideoCacher");
    }

    private static void OnAppQuit()
    {
        FileTools.RestoreAllYtdl();
        Logger.Information("Exiting...");
    }

    public static void NotifyCookiesUpdated()
    {
        OnCookiesUpdated?.Invoke();
    }
}
