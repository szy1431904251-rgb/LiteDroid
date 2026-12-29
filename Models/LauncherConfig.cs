using System.IO;
using System.Text.Json;

namespace LiteDroid.Models;

/// <summary>
/// Portable directory layout located under &lt;ExeDir&gt;\LiteDroidData\.
/// Automatically reuses an existing legacy AndroidEmulatorData\ directory if present.
/// </summary>
public sealed class LauncherPaths
{
    public const string DefaultAvdName = "PlayPhone";
    public const string DataDirName = "LiteDroidData";
    public const string LegacyDataDirName = "AndroidEmulatorData";

    public string BaseDir { get; }
    public string DataDir { get; }
    public string ConfigFile { get; }
    public string JdkDir { get; }
    public string SdkDir { get; }
    public string AvdHome { get; }
    public string TempDir { get; }

    public LauncherPaths(string baseDir)
    {
        BaseDir = Path.GetFullPath(baseDir);
        var preferredDir = Path.Combine(BaseDir, DataDirName);
        var legacyDir = Path.Combine(BaseDir, LegacyDataDirName);
        DataDir = !Directory.Exists(preferredDir) && Directory.Exists(legacyDir)
            ? legacyDir
            : preferredDir;
        ConfigFile = Path.Combine(DataDir, "config.json");
        JdkDir = Path.Combine(DataDir, "jdk");
        SdkDir = Path.Combine(DataDir, "sdk");
        AvdHome = Path.Combine(DataDir, "avd");
        TempDir = Path.Combine(DataDir, "tmp");

        Directory.CreateDirectory(DataDir);
    }

    public static string ResolveBaseDir()
    {
        var custom = Environment.GetEnvironmentVariable("ANDROID_LAUNCHER_HOME");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return Path.GetFullPath(custom);
        }

        // AppContext.BaseDirectory works reliably in single-file self-contained EXEs (unlike Assembly.Location).
        return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public string JavaHome()
    {
        if (Directory.Exists(JdkDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(JdkDir))
            {
                if (File.Exists(Path.Combine(dir, "bin", "java.exe")))
                {
                    return dir;
                }
            }
        }

        if (File.Exists(Path.Combine(JdkDir, "bin", "java.exe")))
        {
            return JdkDir;
        }

        return string.Empty;
    }

    public string SdkManagerPath => Path.Combine(SdkDir, "cmdline-tools", "latest", "bin", "sdkmanager.bat");
    public string AvdManagerPath => Path.Combine(SdkDir, "cmdline-tools", "latest", "bin", "avdmanager.bat");
    public string EmulatorPath => Path.Combine(SdkDir, "emulator", "emulator.exe");
    public string EmulatorCheckPath => Path.Combine(SdkDir, "emulator", "emulator-check.exe");
    public string AdbPath => Path.Combine(SdkDir, "platform-tools", "adb.exe");
    public string AvdDir => Path.Combine(AvdHome, DefaultAvdName + ".avd");
    public string AvdConfigIni => Path.Combine(AvdDir, "config.ini");
    public string AehdInstallerPath => Path.Combine(SdkDir, "extras", "google", "Android_Emulator_Hypervisor_Driver", "silent_install.bat");

    public string SystemImageDir(int apiLevel) =>
        Path.Combine(SdkDir, "system-images", $"android-{apiLevel}", "google_apis_playstore", "x86_64");

    /// <summary>
    /// Applies isolated portable SDK, AVD, and JDK environment variables to a ProcessStartInfo.Environment.
    /// </summary>
    public void ApplyEnvironment(IDictionary<string, string?> env)
    {
        env["ANDROID_SDK_ROOT"] = SdkDir;
        env["ANDROID_HOME"] = SdkDir;
        env["ANDROID_AVD_HOME"] = AvdHome;

        var javaHome = JavaHome();
        if (!string.IsNullOrEmpty(javaHome))
        {
            env["JAVA_HOME"] = javaHome;
            var javaBin = Path.Combine(javaHome, "bin");
            var ptBin = Path.Combine(SdkDir, "platform-tools");
            var existingPath = env.TryGetValue("PATH", out var p) ? p ?? string.Empty :
                env.TryGetValue("Path", out var p2) ? p2 ?? string.Empty :
                Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            env["PATH"] = $"{javaBin}{Path.PathSeparator}{ptBin}{Path.PathSeparator}{existingPath}";
        }
    }
}

/// <summary>
/// User-facing launcher preferences.
/// </summary>
public sealed class LauncherConfig
{
    public int ApiLevel { get; set; } = 34;

    /// <summary>quiet (4c/6G), gaming (6c/8G), ultra (8c/12G)</summary>
    public string PerformancePreset { get; set; } = "gaming";
    public int CpuCores { get; set; } = 6;
    public int RamMb { get; set; } = 8192;
    public int StorageGb { get; set; } = 32;

    /// <summary>1080p or 720p</summary>
    public string Resolution { get; set; } = "1080p";

    /// <summary>portrait or landscape</summary>
    public string Orientation { get; set; } = "portrait";

    /// <summary>30, 60, 90, or 120</summary>
    public int MaxFps { get; set; } = 60;

    /// <summary>host, angle_indirect, or swiftshader_indirect</summary>
    public string GpuMode { get; set; } = "host";

    /// <summary>Disable guest Vulkan (-feature -Vulkan) to fix Chromium/Edge/WebView/game crashes and unstable snapshots on Windows.</summary>
    public bool DisableVulkan { get; set; } = true;

    private string? _proxyMode;
    private bool _legacyEnabled;
    public bool ProxyEnabled
    {
        get => ProxyMode != "off";
        set => _legacyEnabled = value;
    }
    public string ProxyMode
    {
        get => _proxyMode ?? (_legacyEnabled ? "manual" : "off");
        set => _proxyMode = value?.Trim().ToLowerInvariant() switch
        {
            "system" => "system", "manual" => "manual", _ => "off"
        };
    }
    public bool AutoToolbar { get; set; } = true;
    public string ProxyAddress { get; set; } = "127.0.0.1:7890";

    public string SystemImagePackage => $"system-images;android-{ApiLevel};google_apis_playstore;x86_64";

    public (int Width, int Height, int Dpi) GetDimensions()
    {
        if (Resolution == "720p")
        {
            return Orientation == "landscape" ? (1280, 720, 240) : (720, 1280, 320);
        }

        return Orientation == "landscape" ? (1920, 1080, 320) : (1080, 1920, 420);
    }

    public void Normalize()
    {
        if (ApiLevel is not (33 or 34 or 35))
        {
            ApiLevel = 34;
        }

        switch (PerformancePreset)
        {
            case "quiet":
                CpuCores = 4;
                RamMb = 6144;
                break;
            case "gaming":
                CpuCores = 6;
                RamMb = 8192;
                break;
            case "ultra":
                CpuCores = 8;
                RamMb = 12288;
                break;
            default:
                PerformancePreset = "gaming";
                CpuCores = 6;
                RamMb = 8192;
                break;
        }

        if (StorageGb is < 16 or > 128)
        {
            StorageGb = 32;
        }

        if (Resolution is not ("1080p" or "720p"))
        {
            Resolution = "1080p";
        }

        if (Orientation is not ("portrait" or "landscape"))
        {
            Orientation = "portrait";
        }

        if (MaxFps is not (30 or 60 or 90 or 120))
        {
            MaxFps = 60;
        }

        if (GpuMode is not ("host" or "angle_indirect" or "swiftshader_indirect"))
        {
            GpuMode = "host";
        }

        ProxyAddress = (ProxyAddress ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(ProxyAddress))
        {
            ProxyAddress = "127.0.0.1:7890";
        }
    }

    public LauncherConfig Clone() => new()
    {
        ApiLevel = ApiLevel,
        PerformancePreset = PerformancePreset,
        CpuCores = CpuCores,
        RamMb = RamMb,
        StorageGb = StorageGb,
        Resolution = Resolution,
        Orientation = Orientation,
        MaxFps = MaxFps,
        GpuMode = GpuMode,
        DisableVulkan = DisableVulkan,
        _proxyMode = _proxyMode,
        _legacyEnabled = _legacyEnabled,
        AutoToolbar = AutoToolbar,
        ProxyAddress = ProxyAddress,
    };

    public static bool TryParseProxy(string? raw, out string host, out int port, out string fullUrl, out string error)
    {
        host = string.Empty;
        port = 0;
        fullUrl = string.Empty;
        error = string.Empty;

        var s = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(s))
        {
            error = "代理地址不能为空";
            return false;
        }

        if (!s.Contains("://", StringComparison.Ordinal))
        {
            s = "http://" + s;
        }

        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.UserInfo.Length > 0 || uri.HostNameType == UriHostNameType.Basic || string.IsNullOrEmpty(uri.Host) || uri.Port <= 0 || uri.IsDefaultPort && !s.Contains($":{uri.Port}", StringComparison.Ordinal))
        {
            error = "代理地址需要包含 IP 和端口，例如 127.0.0.1:7890";
            return false;
        }

        host = uri.IdnHost;
        port = uri.Port;
        fullUrl = $"http://{uri.Host}:{port}";
        return true;
    }
}

/// <summary>
/// Thread-safe configuration persistence backed by config.json inside the portable data folder.
/// </summary>
public sealed class ConfigManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _lock = new();
    private LauncherConfig _config = new();

    public LauncherPaths Paths { get; }

    public ConfigManager(string baseDir)
    {
        Paths = new LauncherPaths(baseDir);

        if (File.Exists(Paths.ConfigFile))
        {
            try
            {
                var json = File.ReadAllText(Paths.ConfigFile);
                var loaded = JsonSerializer.Deserialize<LauncherConfig>(json, JsonOptions);
                if (loaded is not null)
                {
                    loaded.Normalize();
                    _config = loaded;
                    return;
                }
            }
            catch
            {
                // Fall back to defaults on corrupted config file.
            }
        }

        _config.ProxyMode = "system";
        Save(_config);
    }

    public LauncherConfig Get()
    {
        lock (_lock)
        {
            return _config.Clone();
        }
    }

    public void Save(LauncherConfig cfg)
    {
        cfg.Normalize();
        LauncherConfig copy;
        lock (_lock)
        {
            _config = cfg.Clone();
            copy = _config.Clone();
        }

        var json = JsonSerializer.Serialize(copy, JsonOptions);
        File.WriteAllText(Paths.ConfigFile, json);
    }
}
