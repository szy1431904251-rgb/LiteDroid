using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using PlayEmulatorLauncher.Models;

namespace PlayEmulatorLauncher.Services;

public sealed record InstallProgress(bool Active, int Percent, string Stage, string Detail, string? Error = null);

/// <summary>
/// Orchestrates the 5-step portable installation of OpenJDK 17, Android cmdline-tools,
/// emulator engine, Google Play system image, optional AEHD driver, and PlayPhone AVD.
/// </summary>
public sealed class OneClickInstaller
{
    private const string AdoptiumJdk17WinUrl =
        "https://api.adoptium.net/v3/binary/latest/17/ga/windows/x64/jdk/hotspot/normal/eclipse?project=jdk";
    private const string GoogleRepoXmlUrl =
        "https://dl.google.com/android/repository/repository2-3.xml";
    private const string FallbackCmdToolsUrl =
        "https://dl.google.com/android/repository/commandlinetools-win-11076708_latest.zip";

    private static readonly Regex CmdToolsRegex = new(@"commandlinetools-win-[0-9]+_latest\.zip", RegexOptions.Compiled);
    private static readonly Regex PercentRegex = new(@"(\d{1,3})%", RegexOptions.Compiled);

    private readonly ConfigManager _cfgMgr;
    private readonly Action<string> _log;
    private readonly Action<InstallProgress> _onProgress;

    private CancellationTokenSource? _cts;
    private int _currentPercent;

    public bool IsRunning { get; private set; }

    public OneClickInstaller(ConfigManager cfgMgr, Action<string> log, Action<InstallProgress> onProgress)
    {
        _cfgMgr = cfgMgr;
        _log = log;
        _onProgress = onProgress;
    }

    public void Cancel() => _cts?.Cancel();

    public Task StartAsync()
    {
        if (IsRunning) return Task.CompletedTask;

        IsRunning = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        return Task.Run(async () =>
        {
            try
            {
                await RunPipelineAsync(ct);
                _log("[完成] 全部组件与 Google Play 模拟器安装就绪！");
                Report(false, 100, "安装完成", "现在可以点击「启动模拟器」直接开机使用了！");
            }
            catch (OperationCanceledException)
            {
                _log("[取消] 用户取消了安装任务");
                Report(false, _currentPercent, "已取消安装", "你可以随时再次点击「一键安装环境」继续。");
            }
            catch (Exception ex)
            {
                _log($"[错误] 安装中断: {ex.Message}");
                Report(false, _currentPercent, "安装未完成", ex.Message, ex.Message);
            }
            finally
            {
                IsRunning = false;
                _cts?.Dispose();
                _cts = null;
            }
        });
    }

    private void Report(bool active, int pct, string stage, string detail, string? error = null)
    {
        _currentPercent = pct;
        _onProgress(new InstallProgress(active, pct, stage, detail, error));
    }

    private async Task RunPipelineAsync(CancellationToken ct)
    {
        var cfg = _cfgMgr.Get();
        var p = _cfgMgr.Paths;

        Directory.CreateDirectory(p.TempDir);
        Directory.CreateDirectory(p.SdkDir);
        Directory.CreateDirectory(p.AvdHome);

        // Step 1: Portable JDK 17
        if (string.IsNullOrEmpty(p.JavaHome()))
        {
            _log("[1/5] 正在下载便携版 Java 17 运行环境（不污染系统）...");
            Report(true, 5, "第 1/5 步：准备 Java 环境", "正在连接 Adoptium 下载便携版 OpenJDK 17...");

            var jdkZip = Path.Combine(p.TempDir, "jdk17.zip");
            await DownloadFileAsync(cfg, AdoptiumJdk17WinUrl, jdkZip, (dl, total) =>
            {
                if (total > 0)
                {
                    var pct = 5 + (int)(dl * 12.0 / total);
                    Report(true, pct, "第 1/5 步：下载 Java 环境",
                        $"已下载 {dl / 1048576.0:F1} MB / {total / 1048576.0:F1} MB");
                }
            }, ct);

            Report(true, 18, "第 1/5 步：解压 Java 环境", "正在解压便携版 Java...");
            ExtractZipSafe(jdkZip, p.JdkDir);
            TryDelete(jdkZip);
            _log($"[1/5] 便携版 Java 17 已就绪: {p.JavaHome()}");
        }
        else
        {
            _log("[1/5] 检测到便携版 Java 已存在，跳过下载");
        }

        // Step 2: Android Command-line Tools
        if (!File.Exists(p.SdkManagerPath))
        {
            _log("[2/5] 正在获取 Google 官方 Android 命令行工具...");
            Report(true, 22, "第 2/5 步：下载 Google 工具链", "正在查询最新版本下载地址...");

            var cmdUrl = await ResolveCmdToolsUrlAsync(cfg, ct);
            _log($"[2/5] 下载地址: {cmdUrl}");

            var cmdZip = Path.Combine(p.TempDir, "cmdline-tools.zip");
            await DownloadFileAsync(cfg, cmdUrl, cmdZip, (dl, total) =>
            {
                if (total > 0)
                {
                    var pct = 22 + (int)(dl * 10.0 / total);
                    Report(true, pct, "第 2/5 步：下载 Google 工具链",
                        $"已下载 {dl / 1048576.0:F1} MB / {total / 1048576.0:F1} MB");
                }
            }, ct);

            Report(true, 33, "第 2/5 步：解压 Google 工具链", "正在整理目录结构...");
            var extractTmp = Path.Combine(p.TempDir, "cmdline-extract");
            TryDeleteDir(extractTmp);
            ExtractZipSafe(cmdZip, extractTmp);
            TryDelete(cmdZip);

            var targetLatest = Path.Combine(p.SdkDir, "cmdline-tools", "latest");
            TryDeleteDir(targetLatest);
            Directory.CreateDirectory(Path.GetDirectoryName(targetLatest)!);

            var srcDir = Path.Combine(extractTmp, "cmdline-tools");
            if (!Directory.Exists(srcDir)) srcDir = extractTmp;

            Directory.Move(srcDir, targetLatest);
            TryDeleteDir(extractTmp);
            _log("[2/5] Google 工具链安装完成");
        }
        else
        {
            _log("[2/5] 检测到 Google 工具链已存在，跳过下载");
        }

        var proxyArgs = BuildSdkProxyArgs(cfg);

        // Step 3: Accept licenses automatically
        _log("[3/5] 正在自动确认 Google 官方软件许可协议...");
        Report(true, 38, "第 3/5 步：确认官方协议", "正在自动同意 Android SDK 许可协议...");
        var licArgs = $"--sdk_root=\"{p.SdkDir}\" {proxyArgs} --licenses";
        var licCode = await RunBatchAsync(p, p.SdkManagerPath, licArgs, string.Concat(Enumerable.Repeat("y\n", 20)), null, ct);
        if (licCode != 0)
        {
            _log($"[3/5] 协议确认返回代码 {licCode}（部分情况下可继续）");
        }

        // Step 4: Install platform-tools, emulator, and Google Play system image
        var sysImgPkg = cfg.SystemImagePackage;
        var androidVer = cfg.ApiLevel switch { 33 => 13, 35 => 15, _ => 14 };
        _log($"[4/5] 正在下载模拟器引擎与 Android {androidVer} (Google Play) 镜像，文件约 2GB 请耐心等待...");
        Report(true, 45, "第 4/5 步：下载模拟器与 Play 镜像", "正在下载 QEMU 模拟器引擎和 Google Play 官方系统镜像...");

        var installArgs = $"--sdk_root=\"{p.SdkDir}\" {proxyArgs} --install \"platform-tools\" \"emulator\" \"{sysImgPkg}\"";
        var installCode = await RunBatchAsync(p, p.SdkManagerPath, installArgs, string.Concat(Enumerable.Repeat("y\n", 10)), line =>
        {
            var m = PercentRegex.Match(line);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var sub))
            {
                sub = Math.Clamp(sub, 0, 100);
                var mapped = 45 + (86 - 45) * sub / 100;
                Report(true, mapped, "第 4/5 步：下载模拟器与 Play 镜像", line);
            }
            else
            {
                _log("  " + line);
            }
        }, ct);

        if (installCode != 0)
        {
            throw new InvalidOperationException("下载模拟器或 Google Play 镜像失败（若网络超时，请检查代理是否正常后重试）");
        }

        // Best-effort download of Google AEHD driver (helpful for AMD hosts when Hyper-V is off)
        _log("[4/5] 正在顺便获取 Google 官方硬件加速驱动包（AEHD）...");
        var aehdArgs = $"--sdk_root=\"{p.SdkDir}\" {proxyArgs} --install \"extras;google;Android_Emulator_Hypervisor_Driver\"";
        var aehdCode = await RunBatchAsync(p, p.SdkManagerPath, aehdArgs, string.Empty, null, ct);
        if (aehdCode != 0)
        {
            _log("[提示] 预下载 AEHD 驱动包跳过（若电脑已启用 WHPX/Hyper-V 则无需此驱动）");
        }

        // Step 5: Create & tune PlayPhone AVD
        _log("[5/5] 正在创建带 Google Play 商店的虚拟手机并优化性能配置...");
        Report(true, 90, "第 5/5 步：创建虚拟手机", "正在创建 PlayPhone 并应用 AMD 高性能与大存储调优...");

        var createArgs = $"create avd --name \"{LauncherPaths.DefaultAvdName}\" --package \"{sysImgPkg}\" --device pixel_7 --force";
        var createCode = await RunBatchAsync(p, p.AvdManagerPath, createArgs, "no\n", null, ct);
        if (createCode != 0)
        {
            throw new InvalidOperationException("创建虚拟手机失败，请查看运行日志排查原因");
        }

        AvdConfigurator.Apply(p, cfg);
        var (w, h, _) = cfg.GetDimensions();
        _log($"[5/5] 虚拟手机 {LauncherPaths.DefaultAvdName} 已创建并调优（{w}x{h} @ {cfg.MaxFps} FPS | {cfg.CpuCores}核 / {cfg.RamMb}MB / {cfg.StorageGb}GB）");
    }

    private static HttpClient CreateHttpClient(LauncherConfig cfg, TimeSpan timeout)
    {
        var handler = new HttpClientHandler();
        if (cfg.ProxyEnabled)
        {
            if (!LauncherConfig.TryParseProxy(cfg.ProxyAddress, out _, out _, out var fullUrl, out var err))
            {
                throw new InvalidOperationException(err);
            }
            handler.Proxy = new WebProxy(fullUrl);
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PlayEmulatorLauncher/2.0");
        return client;
    }

    private static async Task<string> ResolveCmdToolsUrlAsync(LauncherConfig cfg, CancellationToken ct)
    {
        try
        {
            using var client = CreateHttpClient(cfg, TimeSpan.FromSeconds(15));
            var xml = await client.GetStringAsync(GoogleRepoXmlUrl, ct);
            var matches = CmdToolsRegex.Matches(xml);
            if (matches.Count > 0)
            {
                return "https://dl.google.com/android/repository/" + matches[^1].Value;
            }
        }
        catch
        {
            // Fall back to known working revision.
        }
        return FallbackCmdToolsUrl;
    }

    private static async Task DownloadFileAsync(
        LauncherConfig cfg,
        string url,
        string dstPath,
        Action<long, long> onProgress,
        CancellationToken ct)
    {
        using var client = CreateHttpClient(cfg, Timeout.InfiniteTimeSpan);
        using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);
        var partPath = dstPath + ".part";
        var total = resp.Content.Headers.ContentLength ?? -1;

        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(partPath))
        {
            var buf = new byte[64 * 1024];
            long downloaded = 0;
            var sw = Stopwatch.StartNew();

            while (true)
            {
                var read = await src.ReadAsync(buf, ct);
                if (read <= 0) break;

                await dst.WriteAsync(buf.AsMemory(0, read), ct);
                downloaded += read;

                if (sw.ElapsedMilliseconds >= 200)
                {
                    onProgress(downloaded, total);
                    sw.Restart();
                }
            }

            onProgress(downloaded, total);
        }

        if (File.Exists(dstPath)) File.Delete(dstPath);
        File.Move(partPath, dstPath);
    }

    private static void ExtractZipSafe(string zipPath, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var fullDest = Path.GetFullPath(destDir) + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var targetPath = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"检测到不安全的压缩包路径: {entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static string BuildSdkProxyArgs(LauncherConfig cfg)
    {
        if (!cfg.ProxyEnabled) return string.Empty;
        if (!LauncherConfig.TryParseProxy(cfg.ProxyAddress, out var host, out var port, out _, out var err))
        {
            throw new InvalidOperationException(err);
        }
        return $"--proxy=http --proxy_host={host} --proxy_port={port}";
    }

    private async Task<int> RunBatchAsync(
        LauncherPaths p,
        string batPath,
        string args,
        string stdinText,
        Action<string>? onLine,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/C \"\"{batPath}\" {args}\"",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        p.ApplyEnvironment(psi.Environment);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动命令行工具: {batPath}");
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        if (!string.IsNullOrEmpty(stdinText))
        {
            await proc.StandardInput.WriteAsync(stdinText);
        }
        proc.StandardInput.Close();

        var outTask = ReadLinesAsync(proc.StandardOutput, onLine, ct);
        var errTask = ReadLinesAsync(proc.StandardError, onLine, ct);

        await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(ct));
        return proc.ExitCode;
    }

    private async Task ReadLinesAsync(StreamReader reader, Action<string>? onLine, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new char[1024];

        while (!ct.IsCancellationRequested)
        {
            var n = await reader.ReadAsync(buf, ct);
            if (n <= 0) break;

            for (var i = 0; i < n; i++)
            {
                var c = buf[i];
                if (c is '\r' or '\n')
                {
                    if (sb.Length > 0)
                    {
                        var line = sb.ToString().Trim();
                        sb.Clear();
                        if (line.Length > 0)
                        {
                            if (onLine is not null) onLine(line);
                            else _log("  " + line);
                        }
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
        }

        if (sb.Length > 0)
        {
            var line = sb.ToString().Trim();
            if (line.Length > 0)
            {
                if (onLine is not null) onLine(line);
                else _log("  " + line);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
