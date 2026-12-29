using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LiteDroid.Models;

namespace LiteDroid.Services;

public enum RunState
{
    Stopped,
    Starting,
    Running,
    Stopping,
}

/// <summary>
/// Manages launching, graceful Quick Boot shutdown, ADB refresh-rate sync, APK installs, and AEHD driver setup.
/// </summary>
public sealed class EmulatorRunner
{
    private static readonly char[] ForbiddenBatchChars = ['"', '&', '|', '<', '>', '^', '%', ';', '\r', '\n'];

    private readonly ConfigManager _cfgMgr;
    private readonly Action<string> _log;
    private readonly Action<RunState, string?> _onStateChanged;

    private readonly object _lock = new();
    private Process? _process;
    private RunState _state = RunState.Stopped;
    private string? _targetSerial;

    public RunState State
    {
        get { lock (_lock) return _state; }
    }

    public string? TargetSerial
    {
        get { lock (_lock) return _targetSerial; }
    }

    public EmulatorRunner(ConfigManager cfgMgr, Action<string> log, Action<RunState, string?> onStateChanged)
    {
        _cfgMgr = cfgMgr;
        _log = log;
        _onStateChanged = onStateChanged;
    }

    private void SetState(RunState state, string? error = null)
    {
        lock (_lock)
        {
            _state = state;
            if (state == RunState.Stopped) _targetSerial = null;
        }
        _onStateChanged(state, error);
    }

    public async Task StartAsync(bool coldBoot, bool wipeData)
    {
        lock (_lock)
        {
            if (_state != RunState.Stopped)
            {
                throw new InvalidOperationException("模拟器已经在运行中了");
            }
            _state = RunState.Starting;
        }
        _onStateChanged(RunState.Starting, null);

        var cfg = _cfgMgr.Get();
        var p = _cfgMgr.Paths;

        if (!File.Exists(p.EmulatorPath))
        {
            SetState(RunState.Stopped, "未找到模拟器程序，请先执行「一键安装环境」");
            throw new FileNotFoundException("未找到模拟器程序，请先执行「一键安装环境」");
        }

        try
        {
            AvdConfigurator.Apply(p, cfg);
        }
        catch (Exception ex)
        {
            SetState(RunState.Stopped, ex.Message);
            throw;
        }

        EffectiveProxy proxy;
        try { proxy = await ProxyResolver.ResolveAsync(cfg); }
        catch (Exception ex)
        {
            SetState(RunState.Stopped, ex.Message);
            throw;
        }
        if (State != RunState.Starting) return;
        int port;
        try { port = AllocateEmulatorPort(); }
        catch (Exception ex)
        {
            SetState(RunState.Stopped, ex.Message);
            throw;
        }
        var serial = $"emulator-{port}";

        var args = BuildLaunchArgs(cfg, port, proxy, coldBoot, wipeData);

        if (proxy.Enabled)
        {
            var mode = proxy.Source == "system" ? "跟随主机代理" : "手动代理";
            _log($"[启动] {mode} {proxy.FullUrl} · 安卓 {proxy.Guest}");
        }
        else _log("[启动] 使用主机默认路由");

        var (w, h, _) = cfg.GetDimensions();
        var vulkanHint = cfg.DisableVulkan ? "关闭(兼容)" : "开启";
        if (wipeData)
        {
            _log("[启动] 正在以「恢复出厂设置」模式重新初始化手机...");
        }
        else if (coldBoot)
        {
            _log($"[启动] 正在以「冷启动修复」模式开机（{w}x{h} @ {cfg.MaxFps} FPS | 显卡: {cfg.GpuMode} | Vulkan: {vulkanHint}）...");
        }
        else
        {
            _log($"[启动] 正在启动 Google Play 模拟器（{w}x{h} @ {cfg.MaxFps} FPS | 显卡: {cfg.GpuMode} | Vulkan: {vulkanHint} | {cfg.CpuCores}核 / {cfg.RamMb}MB）...");
        }
        _log($"[启动] 已分配模拟器序列号: {serial}");

        var psi = new ProcessStartInfo
        {
            FileName = p.EmulatorPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        p.ApplyEnvironment(psi.Environment);
        psi.Environment.Remove("http_proxy");
        psi.Environment.Remove("HTTP_PROXY");

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            SetState(RunState.Stopped, $"启动模拟器进程失败: {ex.Message}");
            throw;
        }

        if (proc is null)
        {
            SetState(RunState.Stopped, "启动模拟器进程失败");
            throw new InvalidOperationException("启动模拟器进程失败");
        }

        lock (_lock)
        {
            _process = proc;
            _targetSerial = serial;
        }

        _ = Task.Run(() => StreamReaderToLog(proc.StandardOutput));
        _ = Task.Run(() => StreamReaderToLog(proc.StandardError));
        _ = Task.Run(() => SyncRefreshRateAsync(p, serial, cfg.MaxFps, proc));

        _ = Task.Run(async () =>
        {
            await Task.Delay(2500);
            lock (_lock)
            {
                if (_state == RunState.Starting && _process == proc && !proc.HasExited)
                {
                    _state = RunState.Running;
                }
                else
                {
                    return;
                }
            }
            _onStateChanged(RunState.Running, null);
        });

        _ = Task.Run(async () =>
        {
            await proc.WaitForExitAsync();
            bool wasStopping;
            lock (_lock)
            {
                wasStopping = _state == RunState.Stopping;
                _process = null;
                _targetSerial = null;
            }

            if (proc.ExitCode != 0 && !wasStopping)
            {
                var msg = $"模拟器已退出（退出码: {proc.ExitCode}）。若刚启动就闪退，建议切到「兼容模式」显卡或点击「冷启动开机」。";
                _log("[退出] " + msg);
                SetState(RunState.Stopped, msg);
            }
            else
            {
                _log("[退出] 模拟器已安全关闭");
                SetState(RunState.Stopped, null);
            }
        });
    }

    public async Task StopAsync()
    {
        Process? proc;
        string? serial;
        bool alreadyStopping = false;
        lock (_lock)
        {
            proc = _process;
            serial = _targetSerial;
            if (_state == RunState.Stopped || proc is null)
            {
                _state = RunState.Stopped;
                _targetSerial = null;
                return;
            }
            if (_state == RunState.Stopping)
            {
                alreadyStopping = true;
            }
            else
            {
                _state = RunState.Stopping;
            }
        }

        if (alreadyStopping)
        {
            var waitDeadline = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < waitDeadline)
            {
                if (State == RunState.Stopped) return;
                await Task.Delay(250);
            }
            return;
        }
        _onStateChanged(RunState.Stopping, null);

        var p = _cfgMgr.Paths;
        _log("[关闭] 正在通知模拟器保存快照并关机...");

        if (!string.IsNullOrEmpty(serial))
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var psi = new ProcessStartInfo
                {
                    FileName = p.AdbPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                foreach (var arg in BuildAdbArgs(serial, "emu", "kill"))
                {
                    psi.ArgumentList.Add(arg);
                }
                p.ApplyEnvironment(psi.Environment);
                using var adb = Process.Start(psi);
                if (adb is not null) await adb.WaitForExitAsync(cts.Token);
            }
            catch
            {
                // Ignore adb timeout and wait briefly before killing.
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            if (State == RunState.Stopped) return;
            await Task.Delay(250);
        }

        try
        {
            if (!proc.HasExited)
            {
                _log("[关闭] 等待超时，正在结束模拟器进程...");
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore race on exit.
        }
    }

    public async Task<string> InstallApkAsync(string apkPath)
    {
        string? serial;
        RunState state;
        lock (_lock)
        {
            state = _state;
            serial = _targetSerial;
        }

        if (state is not (RunState.Running or RunState.Starting))
        {
            throw new InvalidOperationException("请先点击「启动模拟器」，等手机进入桌面后再安装 APK");
        }
        if (string.IsNullOrEmpty(serial))
        {
            throw new InvalidOperationException("模拟器尚未就绪，请等手机开机完成后再安装 APK");
        }

        if (!File.Exists(apkPath))
        {
            throw new FileNotFoundException("未找到指定的 APK 文件", apkPath);
        }

        var p = _cfgMgr.Paths;
        _log($"[装软件] 正在向 {serial} 安装 APK: {apkPath}");

        var psi = new ProcessStartInfo
        {
            FileName = p.AdbPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in BuildAdbArgs(serial, "install", "-r", apkPath))
        {
            psi.ArgumentList.Add(arg);
        }
        p.ApplyEnvironment(psi.Environment);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ADB 工具");
        var errors = proc.StandardError.ReadToEndAsync();
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await errors;
        await proc.WaitForExitAsync();

        var text = $"{stdout}\n{stderr}".Trim();
        if (!string.IsNullOrEmpty(text)) _log("  [ADB] " + text);

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException(ExplainAdbError(text, proc.ExitCode));
        }

        if (text.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            _log("[装软件] 安装成功！请到模拟器桌面查看新应用");
            return "安装成功！请回到模拟器桌面查看新应用";
        }

        return string.IsNullOrEmpty(text) ? "安装指令已执行完成" : text;
    }

    public Task InstallAehdAsync()
    {
        var fullBat = ValidateAehdInstallerPath(_cfgMgr.Paths);
        var workDir = Path.GetDirectoryName(fullBat)!;

        _log($"[驱动] 正在请求管理员权限安装 Google AEHD 硬件加速驱动: {fullBat}");
        return Task.Run(() =>
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/S /C \"\"{fullBat}\"\"",
                WorkingDirectory = workDir,
                UseShellExecute = true,
                Verb = "runas",
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit();
            _log("[驱动] AEHD 加速驱动安装流程已执行完毕");
        });
    }

    internal static string ValidateAehdInstallerPath(LauncherPaths paths)
    {
        var expectedDir = Path.GetFullPath(Path.Combine(paths.SdkDir, "extras", "google", "Android_Emulator_Hypervisor_Driver"));
        var fullBat = Path.GetFullPath(paths.AehdInstallerPath);
        var dataDir = Path.GetFullPath(paths.DataDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!string.Equals(Path.GetFileName(fullBat), "silent_install.bat", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("AEHD 安装脚本文件名异常，已拒绝提权执行");
        }

        var expectedPrefix = expectedDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullBat.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("AEHD 安装脚本不在预期的便携 SDK 目录内，已拒绝提权执行");
        }

        if (fullBat.IndexOfAny(ForbiddenBatchChars) >= 0)
        {
            throw new InvalidOperationException("AEHD 安装脚本路径包含不安全的字符，已拒绝提权执行");
        }

        if (!File.Exists(fullBat))
        {
            throw new FileNotFoundException("未找到 AEHD 驱动包，请先完成「一键安装环境」", fullBat);
        }

        var hasPackageXml = File.Exists(Path.Combine(expectedDir, "package.xml"));
        var hasInf = File.Exists(Path.Combine(expectedDir, "aehd.inf"));
        if (!hasPackageXml && !hasInf)
        {
            throw new InvalidOperationException("AEHD 驱动目录缺少校验文件（package.xml 或 aehd.inf），已拒绝提权执行");
        }

        // Reject symlinks/junctions/reparse points on the script and every parent up to DataDir.
        EnsureNotReparsePoint(fullBat, isDirectory: false);
        var cur = Path.GetDirectoryName(fullBat);
        while (!string.IsNullOrEmpty(cur))
        {
            EnsureNotReparsePoint(cur, isDirectory: true);
            var trimmed = cur.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmed, dataDir, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            var parent = Path.GetDirectoryName(trimmed);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            cur = parent;
        }

        return fullBat;
    }

    private static void EnsureNotReparsePoint(string path, bool isDirectory)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException($"检测到符号链接或重解析点路径，已拒绝提权执行：{path}");
        }

        string? linkTarget = isDirectory
            ? new DirectoryInfo(path).LinkTarget
            : new FileInfo(path).LinkTarget;
        if (!string.IsNullOrEmpty(linkTarget))
        {
            throw new InvalidOperationException($"检测到符号链接目标，已拒绝提权执行：{path}");
        }
    }

    internal static int AllocateEmulatorPort()
    {
        for (var port = 5554; port <= 5584; port += 2)
        {
            if (IsPortFree(port) && IsPortFree(port + 1))
            {
                return port;
            }
        }
        throw new InvalidOperationException("没有空闲的模拟器端口");
    }

    private static bool IsPortFree(int port)
    {
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            try { listener?.Stop(); } catch { }
        }
    }

    internal static IReadOnlyList<string> BuildAdbArgs(string serial, params string[] args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        var result = new string[args.Length + 2];
        result[0] = "-s";
        result[1] = serial;
        Array.Copy(args, 0, result, 2, args.Length);
        return result;
    }

    private async Task SyncRefreshRateAsync(LauncherPaths p, string serial, int maxFps, Process owner)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

            while (!owner.HasExited && !cts.IsCancellationRequested)
            {
                try
                {
                    await RunAdbSilentAsync(p, serial, cts.Token, "wait-for-device");
                    break;
                }
                catch (Exception) when (!cts.IsCancellationRequested)
                {
                    await Task.Delay(1500, cts.Token);
                }
            }

            while (!owner.HasExited && !cts.IsCancellationRequested)
            {
                try
                {
                    var prop = (await RunAdbSilentAsync(p, serial, cts.Token, "shell", "getprop", "sys.boot_completed")).Trim();
                    if (prop == "1") break;
                }
                catch (Exception) when (!cts.IsCancellationRequested)
                {
                    // Transient device offline / adbd restart during early boot.
                }
                await Task.Delay(2000, cts.Token);
            }

            if (owner.HasExited || cts.IsCancellationRequested) return;

            try
            {
                await ApplyProxyLiveAsync();
            }
            catch (Exception ex)
            {
                _log("[代理] 同步失败 " + ex.Message);
            }

            try
            {
                var fpsStr = $"{maxFps}.0";
                await RunAdbSilentAsync(p, serial, cts.Token, "shell", "settings", "put", "system", "peak_refresh_rate", fpsStr);
                await RunAdbSilentAsync(p, serial, cts.Token, "shell", "settings", "put", "system", "min_refresh_rate", fpsStr);
                _log($"[画面] 已同步 {serial} 帧率上限至 {maxFps} FPS");
            }
            catch (Exception ex) when (!cts.IsCancellationRequested)
            {
                _log("[画面] 同步帧率失败 " + ex.Message);
            }
        }
        catch
        {
            // Best-effort post-boot sync; hw.lcd.vsync is already set in config.ini.
        }
    }

    private readonly SemaphoreSlim _proxyLock = new(1);

    public async Task ApplyProxyLiveAsync()
    {
        var serial = CurrentSerial();
        await _proxyLock.WaitAsync();
        try
        {
            var proxy = await ProxyResolver.ResolveAsync(_cfgMgr.Get());
            if (serial != TargetSerial) return;
            await CommandAsync(serial, "shell", "settings", "put", "global", "http_proxy", proxy.Guest);
            _log($"[代理] {serial} 已同步安卓代理 {proxy.Guest}");
        }
        finally { _proxyLock.Release(); }
    }

    internal EmulatorWindowSet FindWindows(nint alreadyEmbeddedDisplay = 0)
    {
        Process? launcher;
        string? serial;
        lock (_lock)
        {
            launcher = _process;
            serial = _targetSerial;
        }
        if (launcher == null) return EmulatorWindowSet.Empty;
        var portHint = serial?.StartsWith("emulator-", StringComparison.Ordinal) == true
            ? serial["emulator-".Length..]
            : null;
        return WindowTracker.FindWindows(launcher, alreadyEmbeddedDisplay, LauncherPaths.DefaultAvdName, portHint);
    }

    internal bool Pin(nint window, bool enabled) =>
        WindowTracker.IsValidWindow(window) && WindowTracker.Pin(window, enabled);

    private string CurrentSerial() => TargetSerial ?? throw new InvalidOperationException("模拟器未运行");

    private async Task<string> CommandAsync(string serial, params string[] args)
    {
        if (serial != CurrentSerial()) throw new InvalidOperationException("模拟器实例已变更");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        return await RunAdbSilentAsync(_cfgMgr.Paths, serial, timeout.Token, args);
    }

    internal static int NextRotation(string rotation) => rotation.Trim() is "1" or "3" ? 0 : 1;

    internal static string Destination(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".apk" => "install",
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".heic" or ".bmp" or ".avif" or
        ".mp4" or ".mov" or ".avi" or ".mkv" or ".webm" or ".3gp" or ".m4v" => "/sdcard/Pictures/",
        _ => "/sdcard/Download/"
    };

    public async Task<string> SendFileAsync(string file)
    {
        var serial = CurrentSerial();
        var folder = Destination(file);
        if (folder == "install") return await InstallApkAsync(file);
        var path = folder + Path.GetFileName(file);
        await CommandAsync(serial, "push", file, path);
        if (folder == "/sdcard/Pictures/")
        {
            try
            {
                await CommandAsync(serial, "shell", "am", "broadcast", "-a",
                    "android.intent.action.MEDIA_SCANNER_SCAN_FILE", "-d", "file://" + folder + Uri.EscapeDataString(Path.GetFileName(file)));
            }
            catch (Exception ex)
            {
                // Push already succeeded; media scan broadcast may be restricted on newer Android versions.
                _log("[文件] 已推送，但通知相册刷新失败（可稍后在图库查看）: " + ex.Message);
            }
        }
        return "已发送到 " + path;
    }

    internal static string InputArgument(string text)
    {
        if (text.Length is 0 or > 500 || text.Any(c => c < 32 || c > 126) || text.Contains("%s"))
            throw new ArgumentException("仅支持 1–500 个可打印 ASCII 字符，不支持换行或 %s");
        return "'" + text.Replace("'", "'\\''").Replace(" ", "%s") + "'";
    }

    internal static IReadOnlyList<string> BuildLaunchArgs(
        LauncherConfig cfg,
        int port,
        EffectiveProxy proxy,
        bool coldBoot,
        bool wipeData)
    {
        var args = new List<string>
        {
            "-port", port.ToString(),
            "-avd", LauncherPaths.DefaultAvdName,
            "-gpu", cfg.GpuMode,
            "-no-boot-anim",
            "-no-metrics",
            "-netdelay", "none",
            "-netspeed", "full",
        };

        if (cfg.DisableVulkan)
        {
            args.Add("-feature");
            args.Add("-Vulkan");
        }

        if (proxy.Enabled)
        {
            args.Add("-http-proxy");
            args.Add(proxy.FullUrl);
        }

        if (wipeData)
        {
            args.Add("-wipe-data");
            args.Add("-no-snapshot-load");
        }
        else if (coldBoot)
        {
            args.Add("-no-snapshot-load");
        }

        return args;
    }

    public async Task ShortcutAsync(string action, string text = "")
    {
        var serial = CurrentSerial();
        switch (action)
        {
            case "rotate":
                // Unlock Android auto-rotation in case an older build or snapshot locked accelerometer_rotation=0.
                try { await CommandAsync(serial, "shell", "settings", "put", "system", "accelerometer_rotation", "1"); } catch { }
                try { await CommandAsync(serial, "shell", "wm", "user-rotation", "free"); } catch { }
                await CommandAsync(serial, "emu", "rotate");
                break;
            case "paste":
                await CommandAsync(serial, "shell", "input", "text", InputArgument(text));
                break;
            case "store":
                await CommandAsync(serial, "shell", "monkey", "-p", "com.android.vending", "1");
                break;
            case "settings":
                await CommandAsync(serial, "shell", "am", "start", "-a", "android.settings.SETTINGS");
                break;
            case "clear":
                await CommandAsync(serial, "shell", "am", "kill-all");
                break;
            case "BACK" or "HOME" or "APP_SWITCH" or "VOLUME_UP" or "VOLUME_DOWN" or "POWER":
                await CommandAsync(serial, "shell", "input", "keyevent", "KEYCODE_" + action);
                break;
            default: throw new ArgumentException(nameof(action));
        }
    }

    internal static string DiagnoseCrashLog(string logText)
    {
        var lines = (logText ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("--------- beginning of", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (lines.Length == 0)
        {
            return "暂未在 crash 缓冲区发现崩溃记录；请先打开一次闪退的应用，然后立即点「抓取闪退日志」。";
        }

        var joined = string.Join('\n', lines);

        if (joined.Contains("libvulkan", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("goldfish_vulkan", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("SkiaVk", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("VK_ERROR", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("vulkan", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("libGLES", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("EGL_BAD", StringComparison.OrdinalIgnoreCase))
        {
            return "检测到显卡/Vulkan 渲染异常：请确认「禁用模拟 Vulkan」已勾选，或将显卡渲染模式改为「兼容模式（ANGLE）」后点一次「冷启动开机」。";
        }

        if (joined.Contains("UnsatisfiedLinkError", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("dlopen failed", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("libndk_translation", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("is 32-bit instead of 64-bit", StringComparison.OrdinalIgnoreCase))
        {
            return "检测到 ARM/原生库架构或转译异常：建议改从 Google Play 商店安装该应用，或在「性能与画面」切换 Android 13 镜像测试。";
        }

        if (joined.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("lowmemorykiller", StringComparison.OrdinalIgnoreCase))
        {
            return "检测到内存不足（OOM）：建议在「性能与画面」调高性能档位后点「冷启动开机」。";
        }

        if (joined.Contains("Fatal signal", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("SIGABRT", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("SIGSEGV", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("SecurityException", StringComparison.OrdinalIgnoreCase))
        {
            return "检测到应用原生层崩溃或防模拟器/完整性检测退出（详细堆栈已写入日志并复制到剪贴板，可发给助手定位）。";
        }

        return "已抓取最近错误日志并写入下方日志栏（可复制到剪贴板发给助手分析）。";
    }

    public async Task<(string Summary, string RawLog)> CaptureCrashReportAsync()
    {
        var serial = CurrentSerial();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var raw = await RunAdbSilentAsync(_cfgMgr.Paths, serial, timeout.Token, "logcat", "-b", "crash", "-d", "-t", "120");
        var hasCrashLines = raw
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(l => !l.StartsWith("--------- beginning of", StringComparison.OrdinalIgnoreCase));

        if (!hasCrashLines)
        {
            raw = await RunAdbSilentAsync(_cfgMgr.Paths, serial, timeout.Token, "logcat", "-d", "-t", "80", "*:E");
        }

        var summary = DiagnoseCrashLog(raw);
        _log("[闪退诊断] " + summary);
        foreach (var line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).TakeLast(60))
        {
            _log("  [CRASH] " + line);
        }

        return (summary, raw);
    }

    public async Task<string> ScreenshotAsync()
    {
        var dir = Path.Combine(_cfgMgr.Paths.DataDir, "screenshots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var image = new MemoryStream();
        await RunAdbAsync(_cfgMgr.Paths, CurrentSerial(), timeout.Token, image, "exec-out", "screencap", "-p");
        if (!image.GetBuffer().AsSpan(0, (int)image.Length).StartsWith(new byte[] {137,80,78,71,13,10,26,10}))
            throw new IOException("截屏失败");
        await File.WriteAllBytesAsync(path, image.ToArray());
        return path;
    }

    private static Task<string> RunAdbSilentAsync(LauncherPaths p, string serial, CancellationToken ct, params string[] args)
        => RunAdbAsync(p, serial, ct, null, args);

    private static async Task<string> RunAdbAsync(LauncherPaths p, string serial, CancellationToken ct, Stream? binary, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = p.AdbPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildAdbArgs(serial, args))
        {
            psi.ArgumentList.Add(arg);
        }
        p.ApplyEnvironment(psi.Environment);

        using var proc = Process.Start(psi) ?? throw new IOException("无法启动 ADB");
        using var registration = ct.Register(() => { try { proc.Kill(); } catch { } });
        var error = proc.StandardError.ReadToEndAsync(ct);
        var output = "";
        if (binary == null) output = await proc.StandardOutput.ReadToEndAsync(ct);
        else await proc.StandardOutput.BaseStream.CopyToAsync(binary, ct);
        await proc.WaitForExitAsync(ct);
        var message = await error;
        if (proc.ExitCode != 0) throw new IOException($"ADB 操作失败 ({proc.ExitCode}) {message}");
        return output;
    }

    private void StreamReaderToLog(StreamReader reader)
    {
        try
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                line = line.Trim();
                if (line.Length > 0) _log("  [QEMU] " + line);
            }
        }
        catch
        {
            // Ignore stream close on process exit.
        }
    }

    private static string ExplainAdbError(string output, int exitCode)
    {
        var lower = output.ToLowerInvariant();
        if (lower.Contains("no devices") || lower.Contains("device offline"))
            return "模拟器还在开机中，请等安卓桌面完全显示后再点安装";
        if (lower.Contains("install_failed_no_matching_abis"))
            return "该 APK 架构不兼容，请尽量下载 arm64-v8a / 通用版本，或直接在 Google Play 商店内安装";
        if (lower.Contains("install_failed_version_downgrade"))
            return "模拟器里已安装更新版本的该应用，请先在模拟器内卸载旧版";
        if (lower.Contains("install_failed_insufficient_storage"))
            return "模拟器存储空间不足，可在设置中调大存储空间后重试";
        return string.IsNullOrEmpty(output) ? $"安装失败（退出码 {exitCode}）" : "安装失败：" + output;
    }
}
