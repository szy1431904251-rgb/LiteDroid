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

    public Task StartAsync(bool coldBoot, bool wipeData)
    {
        lock (_lock)
        {
            if (_state is RunState.Running or RunState.Starting)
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

        var port = AllocateEmulatorPort();
        var serial = $"emulator-{port}";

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

        if (cfg.ProxyEnabled)
        {
            if (!LauncherConfig.TryParseProxy(cfg.ProxyAddress, out _, out _, out var fullUrl, out var err))
            {
                SetState(RunState.Stopped, err);
                throw new InvalidOperationException(err);
            }
            args.Add("-http-proxy");
            args.Add(fullUrl);
            _log($"[启动] 已启用代理转发: {fullUrl}");
        }

        var (w, h, _) = cfg.GetDimensions();
        if (wipeData)
        {
            args.Add("-wipe-data");
            args.Add("-no-snapshot-load");
            _log("[启动] 正在以「恢复出厂设置」模式重新初始化手机...");
        }
        else if (coldBoot)
        {
            args.Add("-no-snapshot-load");
            _log($"[启动] 正在以「冷启动修复」模式开机（{w}x{h} @ {cfg.MaxFps} FPS）...");
        }
        else
        {
            _log($"[启动] 正在启动 Google Play 模拟器（{w}x{h} @ {cfg.MaxFps} FPS | 显卡: {cfg.GpuMode} | {cfg.CpuCores}核 / {cfg.RamMb}MB）...");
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
        _ = Task.Run(() => SyncRefreshRateAsync(p, serial, cfg.MaxFps));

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

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        Process? proc;
        string? serial;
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
            _state = RunState.Stopping;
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
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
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
        return 5554;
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
        var result = new string[args.Length + 2];
        result[0] = "-s";
        result[1] = serial;
        Array.Copy(args, 0, result, 2, args.Length);
        return result;
    }

    private async Task SyncRefreshRateAsync(LauncherPaths p, string serial, int maxFps)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await RunAdbSilentAsync(p, serial, cts.Token, "wait-for-device");

            for (var i = 0; i < 20; i++)
            {
                if (cts.IsCancellationRequested) return;
                var prop = (await RunAdbSilentAsync(p, serial, cts.Token, "shell", "getprop", "sys.boot_completed")).Trim();
                if (prop == "1") break;
                await Task.Delay(2000, cts.Token);
            }

            var fpsStr = $"{maxFps}.0";
            await RunAdbSilentAsync(p, serial, cts.Token, "shell", "settings", "put", "system", "peak_refresh_rate", fpsStr);
            await RunAdbSilentAsync(p, serial, cts.Token, "shell", "settings", "put", "system", "min_refresh_rate", fpsStr);
            _log($"[画面] 已同步 {serial} 帧率上限至 {maxFps} FPS");
        }
        catch
        {
            // Best-effort refresh rate sync; hw.lcd.vsync is already set in config.ini.
        }
    }

    private static async Task<string> RunAdbSilentAsync(LauncherPaths p, string serial, CancellationToken ct, params string[] args)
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

        using var proc = Process.Start(psi);
        if (proc is null) return string.Empty;

        var output = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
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
