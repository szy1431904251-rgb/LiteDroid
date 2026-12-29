using System.Diagnostics;
using System.IO;
using System.Text;
using PlayEmulatorLauncher.Models;

namespace PlayEmulatorLauncher.Services;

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
    private readonly ConfigManager _cfgMgr;
    private readonly Action<string> _log;
    private readonly Action<RunState, string?> _onStateChanged;

    private readonly object _lock = new();
    private Process? _process;
    private RunState _state = RunState.Stopped;

    public RunState State
    {
        get { lock (_lock) return _state; }
    }

    public EmulatorRunner(ConfigManager cfgMgr, Action<string> log, Action<RunState, string?> onStateChanged)
    {
        _cfgMgr = cfgMgr;
        _log = log;
        _onStateChanged = onStateChanged;
    }

    private void SetState(RunState state, string? error = null)
    {
        lock (_lock) _state = state;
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

        var args = new List<string>
        {
            "-avd", LauncherPaths.DefaultAvdName,
            "-gpu", cfg.GpuMode,
            "-no-boot-anim",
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

        var psi = new ProcessStartInfo
        {
            FileName = p.EmulatorPath,
            Arguments = string.Join(" ", args.Select(QuoteArg)),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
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

        lock (_lock) _process = proc;

        _ = Task.Run(() => StreamReaderToLog(proc.StandardOutput));
        _ = Task.Run(() => StreamReaderToLog(proc.StandardError));
        _ = Task.Run(() => SyncRefreshRateAsync(p, cfg.MaxFps));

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
        lock (_lock)
        {
            proc = _process;
            if (_state == RunState.Stopped || proc is null)
            {
                _state = RunState.Stopped;
                return;
            }
            _state = RunState.Stopping;
        }
        _onStateChanged(RunState.Stopping, null);

        var p = _cfgMgr.Paths;
        _log("[关闭] 正在通知模拟器保存快照并关机...");

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var psi = new ProcessStartInfo
            {
                FileName = p.AdbPath,
                Arguments = "emu kill",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            p.ApplyEnvironment(psi.Environment);
            using var adb = Process.Start(psi);
            if (adb is not null) await adb.WaitForExitAsync(cts.Token);
        }
        catch
        {
            // Ignore adb timeout and wait briefly before killing.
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
        if (State is not (RunState.Running or RunState.Starting))
        {
            throw new InvalidOperationException("请先点击「启动模拟器」，等手机进入桌面后再安装 APK");
        }

        if (!File.Exists(apkPath))
        {
            throw new FileNotFoundException("未找到指定的 APK 文件", apkPath);
        }

        var p = _cfgMgr.Paths;
        _log($"[装软件] 正在安装 APK: {apkPath}");

        var psi = new ProcessStartInfo
        {
            FileName = p.AdbPath,
            Arguments = $"install -r \"{apkPath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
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
        var bat = _cfgMgr.Paths.AehdInstallerPath;
        if (!File.Exists(bat))
        {
            throw new FileNotFoundException("未找到 AEHD 驱动包，请先完成「一键安装环境」");
        }

        _log("[驱动] 正在请求管理员权限安装 Google AEHD 硬件加速驱动...");
        return Task.Run(() =>
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{bat}\"\"",
                UseShellExecute = true,
                Verb = "runas",
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit();
            _log("[驱动] AEHD 加速驱动安装流程已执行完毕");
        });
    }

    private async Task SyncRefreshRateAsync(LauncherPaths p, int maxFps)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await RunAdbSilentAsync(p, "wait-for-device", cts.Token);

            for (var i = 0; i < 20; i++)
            {
                if (cts.IsCancellationRequested) return;
                var prop = (await RunAdbSilentAsync(p, "shell getprop sys.boot_completed", cts.Token)).Trim();
                if (prop == "1") break;
                await Task.Delay(2000, cts.Token);
            }

            var fpsStr = $"{maxFps}.0";
            await RunAdbSilentAsync(p, $"shell settings put system peak_refresh_rate {fpsStr}", cts.Token);
            await RunAdbSilentAsync(p, $"shell settings put system min_refresh_rate {fpsStr}", cts.Token);
            _log($"[画面] 已同步帧率上限至 {maxFps} FPS");
        }
        catch
        {
            // Best-effort refresh rate sync; hw.lcd.vsync is already set in config.ini.
        }
    }

    private static async Task<string> RunAdbSilentAsync(LauncherPaths p, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = p.AdbPath,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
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

    private static string QuoteArg(string arg) =>
        arg.Contains(' ') ? $"\"{arg}\"" : arg;
}
