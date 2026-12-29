using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PlayEmulatorLauncher.Models;

namespace PlayEmulatorLauncher.Services;

public sealed record InstallProgress(bool Active, int Percent, string Stage, string Detail, string? Error = null);

/// <summary>
/// Orchestrates the 5-step portable installation of OpenJDK 17, Android cmdline-tools,
/// emulator engine, Google Play system image, optional AEHD driver, and PlayPhone AVD.
/// </summary>
public sealed class OneClickInstaller
{
    private sealed record EffectiveProxy(bool Enabled, string Host, int Port, string FullUrl, string Source);

    private sealed class DownloadMeta
    {
        public string Url { get; set; } = string.Empty;
        public string? ETag { get; set; }
        public DateTimeOffset? LastModified { get; set; }
    }

    private const string AdoptiumJdk17AssetsApiUrl =
        "https://api.adoptium.net/v3/assets/latest/17/hotspot?architecture=x64&image_type=jdk&os=windows&vendor=eclipse";
    private const string GoogleRepoXmlUrl =
        "https://dl.google.com/android/repository/repository2-3.xml";
    private const string GoogleRepoBaseUrl =
        "https://dl.google.com/android/repository/";

    private const long MinCmdToolsRevision = 11076708;
    private static readonly Regex CmdToolsRegex = new(@"commandlinetools-win-([0-9]+)_latest\.zip", RegexOptions.Compiled);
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

        var effProxy = await ResolveEffectiveProxyAsync(cfg, ct);
        switch (effProxy.Source)
        {
            case "system":
                _log($"[代理] 自动检测到系统代理 {effProxy.Host}:{effProxy.Port}，将用于下载组件");
                break;
            case "manual":
                _log($"[代理] 使用已配置的本机代理 {effProxy.Host}:{effProxy.Port} 下载组件");
                break;
            default:
                _log("[代理] 未检测到可用代理，将尝试直连下载（若网络超时请开启本机代理）");
                break;
        }

        // Step 1: Portable JDK 17 (with mandatory SHA-256 verification)
        if (string.IsNullOrEmpty(p.JavaHome()))
        {
            _log("[1/5] 正在获取便携版 OpenJDK 17 下载地址与 SHA-256 校验值...");
            Report(true, 5, "第 1/5 步：准备 Java 环境", "正在查询 Adoptium 官方 OpenJDK 17 元数据与校验值...");

            var (jdkUrl, jdkSha256) = await ResolveJdkAssetAsync(effProxy, ct);
            _log($"[1/5] 下载地址: {jdkUrl}");

            var jdkZip = Path.Combine(p.TempDir, "jdk17.zip");
            await DownloadFileAsync(effProxy, jdkUrl, jdkZip, (dl, total) =>
            {
                if (total > 0)
                {
                    var pct = 5 + (int)(dl * 11.0 / total);
                    Report(true, pct, "第 1/5 步：下载 Java 环境",
                        $"已下载 {dl / 1048576.0:F1} MB / {total / 1048576.0:F1} MB");
                }
            }, ct);

            Report(true, 17, "第 1/5 步：校验 Java 安装包", "正在校验 SHA-256 哈希...");
            await VerifyFileHashAsync(jdkZip, jdkSha256, "sha256", ct);
            _log("[1/5] Java 安装包 SHA-256 校验通过");

            Report(true, 18, "第 1/5 步：解压 Java 环境", "正在解压便携版 Java...");
            ExtractZipSafe(jdkZip, p.JdkDir);
            TryDelete(jdkZip);
            _log($"[1/5] 便携版 Java 17 已就绪: {p.JavaHome()}");
        }
        else
        {
            _log("[1/5] 检测到便携版 Java 已存在，跳过下载");
        }

        // Step 2: Android Command-line Tools (with mandatory manifest checksum verification)
        if (!File.Exists(p.SdkManagerPath))
        {
            _log("[2/5] 正在获取 Google 官方 Android 命令行工具与校验值...");
            Report(true, 22, "第 2/5 步：下载 Google 工具链", "正在查询最新版本下载地址与校验值...");

            var (cmdUrl, cmdChecksum, cmdAlgo) = await ResolveCmdToolsAssetAsync(effProxy, ct);
            _log($"[2/5] 下载地址: {cmdUrl}（校验算法: {cmdAlgo.ToUpperInvariant()}）");

            var cmdZip = Path.Combine(p.TempDir, "cmdline-tools.zip");
            await DownloadFileAsync(effProxy, cmdUrl, cmdZip, (dl, total) =>
            {
                if (total > 0)
                {
                    var pct = 22 + (int)(dl * 9.0 / total);
                    Report(true, pct, "第 2/5 步：下载 Google 工具链",
                        $"已下载 {dl / 1048576.0:F1} MB / {total / 1048576.0:F1} MB");
                }
            }, ct);

            Report(true, 32, "第 2/5 步：校验 Google 工具链", $"正在校验 {cmdAlgo.ToUpperInvariant()} 哈希...");
            await VerifyFileHashAsync(cmdZip, cmdChecksum, cmdAlgo, ct);
            _log($"[2/5] Google 工具链 {cmdAlgo.ToUpperInvariant()} 校验通过");

            Report(true, 33, "第 2/5 步：解压 Google 工具链", "正在整理目录结构...");
            var extractTmp = Path.Combine(p.TempDir, "cmdline-extract");
            TryDeleteDir(extractTmp);
            ExtractZipSafe(cmdZip, extractTmp);
            TryDelete(cmdZip);

            var targetLatest = Path.Combine(p.SdkDir, "cmdline-tools", "latest");
            TryDeleteDir(targetLatest);
            Directory.CreateDirectory(Path.GetDirectoryName(targetLatest)!);

            var srcDir = FindCmdToolsRoot(extractTmp);
            if (srcDir is null)
            {
                TryDeleteDir(extractTmp);
                throw new InvalidOperationException("解压 Google 工具链后未找到 bin\\sdkmanager.bat，请重试");
            }

            Directory.Move(srcDir, targetLatest);
            TryDeleteDir(extractTmp);
            if (!File.Exists(p.SdkManagerPath))
            {
                throw new InvalidOperationException($"Google 工具链安装目录异常，未找到：{p.SdkManagerPath}");
            }
            _log("[2/5] Google 工具链安装完成");
        }
        else
        {
            _log("[2/5] 检测到 Google 工具链已存在，跳过下载");
        }

        var proxyArgs = BuildSdkProxyArgs(effProxy);
        var extraJavaOpts = BuildSdkJavaOpts(effProxy);

        // Step 3: Accept licenses automatically (user already confirmed upstream license dialog)
        _log("[3/5] 正在自动确认 Google 官方软件许可协议...");
        Report(true, 38, "第 3/5 步：确认官方协议", "正在自动同意 Android SDK 许可协议...");
        var licArgs = BuildSdkArgs(p.SdkDir, proxyArgs, "--licenses");
        var (licCode, licHint) = await RunBatchAsync(
            p, p.SdkManagerPath, licArgs, extraJavaOpts,
            string.Concat(Enumerable.Repeat("y\n", 20)), null, ct);
        if (licCode != 0)
        {
            _log($"[3/5] 协议确认返回代码 {licCode}（部分情况下可继续）" +
                 (string.IsNullOrEmpty(licHint) ? string.Empty : $": {licHint}"));
        }

        // Step 4: Install platform-tools, emulator, and Google Play system image sequentially
        var sysImgPkg = cfg.SystemImagePackage;
        var androidVer = cfg.ApiLevel switch { 33 => 13, 35 => 15, _ => 14 };
        _log($"[4/5] 正在分步下载模拟器引擎与 Android {androidVer} (Google Play) 镜像，文件约 2GB 请耐心等待...");

        var sdkSteps = new (string Pkg, string Label, int StartPct, int EndPct, Func<bool> IsReady)[]
        {
            (
                "platform-tools",
                "ADB 调试工具 (platform-tools)",
                45,
                50,
                () => File.Exists(p.AdbPath) &&
                      File.Exists(Path.Combine(p.SdkDir, "platform-tools", "package.xml"))
            ),
            (
                "emulator",
                "QEMU 模拟器引擎 (emulator)",
                50,
                62,
                () => File.Exists(p.EmulatorPath) &&
                      File.Exists(Path.Combine(p.SdkDir, "emulator", "package.xml"))
            ),
            (
                sysImgPkg,
                $"Android {androidVer} (Google Play) 官方镜像",
                62,
                86,
                () => File.Exists(Path.Combine(p.SystemImageDir(cfg.ApiLevel), "package.xml"))
            ),
        };

        foreach (var step in sdkSteps)
        {
            if (step.IsReady())
            {
                _log($"[4/5] 检测到 {step.Label} 已安装，跳过下载");
                Report(true, step.EndPct, "第 4/5 步：下载模拟器与 Play 镜像", $"{step.Label} 已就绪");
                continue;
            }

            await InstallSdkPackageWithRetryAsync(
                p, proxyArgs, extraJavaOpts,
                step.Pkg, step.Label, step.StartPct, step.EndPct, ct);
        }

        // Best-effort download of Google AEHD driver package (never auto-installed with elevation)
        _log("[4/5] 正在顺便获取 Google 官方硬件加速驱动包（AEHD）...");
        var aehdArgs = BuildSdkArgs(p.SdkDir, proxyArgs, "--install", "extras;google;Android_Emulator_Hypervisor_Driver");
        var (aehdCode, _) = await RunBatchAsync(p, p.SdkManagerPath, aehdArgs, extraJavaOpts, string.Empty, null, ct);
        if (aehdCode != 0)
        {
            _log("[提示] 预下载 AEHD 驱动包跳过（若电脑已启用 WHPX/Hyper-V 则无需此驱动）");
        }

        // Step 5: Create & tune PlayPhone AVD
        _log("[5/5] 正在创建带 Google Play 商店的虚拟手机并优化性能配置...");
        Report(true, 90, "第 5/5 步：创建虚拟手机", "正在创建 PlayPhone 并应用性能与存储配置...");

        IReadOnlyList<string> createArgs =
        [
            "create", "avd",
            "--name", LauncherPaths.DefaultAvdName,
            "--package", sysImgPkg,
            "--device", "pixel_7",
            "--force",
        ];
        var (createCode, createHint) = await RunBatchAsync(p, p.AvdManagerPath, createArgs, extraJavaOpts, "no\n", null, ct);
        if (createCode != 0)
        {
            var detail = string.IsNullOrEmpty(createHint) ? "请查看运行日志排查原因" : createHint;
            throw new InvalidOperationException($"创建虚拟手机失败：{detail}");
        }

        AvdConfigurator.Apply(p, cfg);
        var (w, h, _) = cfg.GetDimensions();
        _log($"[5/5] 虚拟手机 {LauncherPaths.DefaultAvdName} 已创建并调优（{w}x{h} @ {cfg.MaxFps} FPS | {cfg.CpuCores}核 / {cfg.RamMb}MB / {cfg.StorageGb}GB）");
    }

    private async Task InstallSdkPackageWithRetryAsync(
        LauncherPaths p,
        IReadOnlyList<string> proxyArgs,
        string extraJavaOpts,
        string pkg,
        string label,
        int startPct,
        int endPct,
        CancellationToken ct)
    {
        const int maxAttempts = 3;
        string lastHint = string.Empty;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (attempt == 1)
            {
                _log($"[4/5] 正在下载 {label} ...");
                Report(true, startPct, "第 4/5 步：下载模拟器与 Play 镜像", $"正在下载 {label}...");
            }
            else
            {
                _log($"[4/5] 正在第 {attempt}/{maxAttempts} 次重试下载 {label} ...");
                Report(true, startPct, "第 4/5 步：下载模拟器与 Play 镜像",
                    $"网络波动，正在第 {attempt}/{maxAttempts} 次重试 {label}...");
            }

            var installArgs = BuildSdkArgs(p.SdkDir, proxyArgs, "--install", pkg);
            var (code, hint) = await RunBatchAsync(
                p, p.SdkManagerPath, installArgs, extraJavaOpts,
                string.Concat(Enumerable.Repeat("y\n", 10)),
                line =>
                {
                    var m = PercentRegex.Match(line);
                    if (m.Success && int.TryParse(m.Groups[1].Value, out var sub))
                    {
                        sub = Math.Clamp(sub, 0, 100);
                        var mapped = startPct + (endPct - startPct) * sub / 100;
                        Report(true, mapped, "第 4/5 步：下载模拟器与 Play 镜像", line);
                    }
                    else
                    {
                        _log("  " + line);
                    }
                }, ct);

            if (code == 0)
            {
                _log($"[4/5] {label} 下载完成");
                return;
            }

            lastHint = hint;
            if (attempt < maxAttempts)
            {
                var reason = string.IsNullOrEmpty(hint) ? $"退出代码 {code}" : hint;
                _log($"[提示] {label} 本次下载失败（{reason}），3 秒后自动重试...");
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }

        if (!string.IsNullOrEmpty(lastHint))
        {
            throw new InvalidOperationException(
                $"下载 {label} 失败（{lastHint}）。请检查代理节点是否畅通后重试，或在「维护与日志」查看详情");
        }
        throw new InvalidOperationException(
            $"下载 {label} 失败（若网络超时，请检查代理节点是否畅通后重试，或在「维护与日志」查看详情）");
    }

    private static async Task<EffectiveProxy> ResolveEffectiveProxyAsync(LauncherConfig cfg, CancellationToken ct)
    {
        if (cfg.ProxyEnabled)
        {
            if (!LauncherConfig.TryParseProxy(cfg.ProxyAddress, out var host, out var port, out var fullUrl, out var err))
            {
                throw new InvalidOperationException(err);
            }
            return new EffectiveProxy(true, host, port, fullUrl, "manual");
        }

        try
        {
            var target = new Uri("https://dl.google.com/");
            var defaultProxy = HttpClient.DefaultProxy;
            if (!defaultProxy.IsBypassed(target))
            {
                var proxyUri = defaultProxy.GetProxy(target);
                if (proxyUri is not null &&
                    !string.Equals(proxyUri.Host, target.Host, StringComparison.OrdinalIgnoreCase) &&
                    proxyUri.Port > 0 &&
                    await IsProxyReachableAsync(proxyUri.Host, proxyUri.Port, TimeSpan.FromMilliseconds(1500), ct))
                {
                    return new EffectiveProxy(
                        true,
                        proxyUri.Host,
                        proxyUri.Port,
                        $"http://{proxyUri.Host}:{proxyUri.Port}",
                        "system");
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Ignore system proxy inspection errors and fall back to direct connection.
        }

        return new EffectiveProxy(false, string.Empty, 0, string.Empty, string.Empty);
    }

    private static async Task<bool> IsProxyReachableAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tcpCts.CancelAfter(timeout);
            await tcp.ConnectAsync(host, port, tcpCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static HttpClient CreateHttpClient(EffectiveProxy effProxy, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(20),
            ResponseDrainTimeout = TimeSpan.FromSeconds(10),
            UseProxy = true,
        };
        if (effProxy.Enabled)
        {
            handler.Proxy = new WebProxy(effProxy.FullUrl);
        }

        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PlayEmulatorLauncher/2.1.0");
        return client;
    }

    private static async Task<(string Url, string Sha256)> ResolveJdkAssetAsync(EffectiveProxy effProxy, CancellationToken ct)
    {
        try
        {
            using var client = CreateHttpClient(effProxy, TimeSpan.FromSeconds(20));
            var json = await client.GetStringAsync(AdoptiumJdk17AssetsApiUrl, ct);
            if (TryParseAdoptiumAssetJson(json, out var url, out var sha256))
            {
                return (url, sha256);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"获取 OpenJDK 17 官方元数据与 SHA-256 校验值失败，已中止安装：{ex.Message}", ex);
        }

        throw new InvalidOperationException("未能从 Adoptium 官方接口解析到带 SHA-256 校验值的 Windows OpenJDK 17 ZIP 包，已中止安装");
    }

    internal static bool TryParseAdoptiumAssetJson(string json, out string downloadUrl, out string sha256Hex)
    {
        downloadUrl = string.Empty;
        sha256Hex = string.Empty;

        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("binary", out var binary)) continue;
                if (!binary.TryGetProperty("package", out var pkg)) continue;
                if (!pkg.TryGetProperty("link", out var linkProp) || !pkg.TryGetProperty("checksum", out var sumProp))
                    continue;

                var link = linkProp.GetString()?.Trim();
                var checksum = sumProp.GetString()?.Trim();
                if (string.IsNullOrEmpty(link) || string.IsNullOrEmpty(checksum)) continue;
                if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) continue;
                if (!uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsValidHex(checksum, 64)) continue;

                downloadUrl = link;
                sha256Hex = checksum.ToLowerInvariant();
                return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static async Task<(string Url, string Checksum, string Algorithm)> ResolveCmdToolsAssetAsync(EffectiveProxy effProxy, CancellationToken ct)
    {
        try
        {
            using var client = CreateHttpClient(effProxy, TimeSpan.FromSeconds(20));
            var xml = await client.GetStringAsync(GoogleRepoXmlUrl, ct);
            if (TryParseCmdToolsFromRepoXml(xml, out var url, out var checksum, out var algo))
            {
                return (url, checksum, algo);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"获取 Google 官方工具链清单与校验值失败，已中止安装：{ex.Message}", ex);
        }

        throw new InvalidOperationException("未能在 Google 官方 repository2-3.xml 清单中找到带校验值的新版 Windows cmdline-tools，已中止安装");
    }

    internal static bool TryParseCmdToolsFromRepoXml(
        string xml,
        out string url,
        out string checksumHex,
        out string checksumAlgo)
    {
        url = string.Empty;
        checksumHex = string.Empty;
        checksumAlgo = string.Empty;

        if (string.IsNullOrWhiteSpace(xml)) return false;

        try
        {
            var doc = XDocument.Parse(xml);
            long bestRev = -1;
            string? bestUrl = null;
            string? bestChecksum = null;
            string? bestAlgo = null;

            foreach (var complete in doc.Descendants().Where(e => e.Name.LocalName == "complete"))
            {
                var urlElem = complete.Elements().FirstOrDefault(e => e.Name.LocalName == "url");
                var sumElem = complete.Elements().FirstOrDefault(e => e.Name.LocalName == "checksum");
                if (urlElem is null || sumElem is null) continue;

                var rawUrl = urlElem.Value.Trim();
                var rawSum = sumElem.Value.Trim();
                if (string.IsNullOrEmpty(rawUrl) || string.IsNullOrEmpty(rawSum)) continue;

                var match = CmdToolsRegex.Match(rawUrl);
                if (!match.Success || !long.TryParse(match.Groups[1].Value, out var rev)) continue;
                if (rev < MinCmdToolsRevision) continue;

                var typeAttr = sumElem.Attribute("type")?.Value.Trim().ToLowerInvariant();
                string? algo = typeAttr switch
                {
                    "sha-256" or "sha256" when IsValidHex(rawSum, 64) => "sha256",
                    "sha-1" or "sha1" when IsValidHex(rawSum, 40) => "sha1",
                    null or "" when IsValidHex(rawSum, 64) => "sha256",
                    null or "" when IsValidHex(rawSum, 40) => "sha1",
                    _ => null,
                };
                if (algo is null) continue;

                if (rev > bestRev)
                {
                    bestRev = rev;
                    bestUrl = Uri.TryCreate(rawUrl, UriKind.Absolute, out var absUri) && absUri.Scheme == Uri.UriSchemeHttps
                        ? absUri.ToString()
                        : GoogleRepoBaseUrl + rawUrl.TrimStart('/');
                    bestChecksum = rawSum.ToLowerInvariant();
                    bestAlgo = algo;
                }
            }

            if (bestUrl is not null && bestChecksum is not null && bestAlgo is not null)
            {
                url = bestUrl;
                checksumHex = bestChecksum;
                checksumAlgo = bestAlgo;
                return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static bool IsValidHex(string value, int expectedLength)
    {
        if (value.Length != expectedLength) return false;
        foreach (var c in value)
        {
            var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    internal static async Task VerifyFileHashAsync(string filePath, string expectedHex, string algorithm, CancellationToken ct)
    {
        var normalizedAlgo = algorithm.Trim().ToLowerInvariant();
        var expectedBytes = Convert.FromHexString(expectedHex.Trim());
        byte[] actualBytes;

        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            actualBytes = normalizedAlgo switch
            {
                "sha256" or "sha-256" => await SHA256.HashDataAsync(fs, ct),
                "sha1" or "sha-1" => await SHA1.HashDataAsync(fs, ct),
                _ => throw new NotSupportedException($"不支持的校验算法: {algorithm}"),
            };
        }

        if (!CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            TryDelete(filePath);
            var actualHex = Convert.ToHexString(actualBytes).ToLowerInvariant();
            throw new InvalidDataException(
                $"文件 {normalizedAlgo.ToUpperInvariant()} 校验失败，已删除损坏或被篡改的文件（预期 {expectedHex.ToLowerInvariant()}，实际 {actualHex}）");
        }
    }

    private static async Task DownloadFileAsync(
        EffectiveProxy effProxy,
        string url,
        string dstPath,
        Action<long, long> onProgress,
        CancellationToken ct)
    {
        using var client = CreateHttpClient(effProxy, Timeout.InfiniteTimeSpan);
        await DownloadFileWithClientAsync(client, url, dstPath, onProgress, ct);
    }

    internal static async Task DownloadFileWithClientAsync(
        HttpClient client,
        string url,
        string dstPath,
        Action<long, long>? onProgress,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(dstPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var partPath = dstPath + ".part";
        var metaPath = partPath + ".meta";
        const int maxAttempts = 3;
        Exception? lastErr = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var retryNeeded = await DownloadOnceAsync(client, url, partPath, metaPath, dstPath, onProgress, ct);
                if (!retryNeeded)
                {
                    return;
                }
                lastErr = new IOException("下载断点续传校验未通过，正在重新下载");
            }
            catch (OperationCanceledException)
            {
                TryDelete(partPath);
                TryDelete(metaPath);
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                lastErr = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
        }

        throw lastErr ?? new IOException($"下载失败: {url}");
    }

    private static async Task<bool> DownloadOnceAsync(
        HttpClient client,
        string url,
        string partPath,
        string metaPath,
        string dstPath,
        Action<long, long>? onProgress,
        CancellationToken ct)
    {
        long offset = 0;
        DownloadMeta? meta = null;

        if (File.Exists(partPath))
        {
            offset = new FileInfo(partPath).Length;
            meta = ReadDownloadMeta(metaPath);
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        var canResume = false;
        if (offset > 0 && meta is not null && string.Equals(meta.Url, url, StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(meta.ETag) &&
                EntityTagHeaderValue.TryParse(meta.ETag, out var etag) &&
                !etag.IsWeak)
            {
                req.Headers.Range = new RangeHeaderValue(offset, null);
                req.Headers.IfRange = new RangeConditionHeaderValue(etag);
                canResume = true;
            }
            else if (meta.LastModified.HasValue)
            {
                req.Headers.Range = new RangeHeaderValue(offset, null);
                req.Headers.IfRange = new RangeConditionHeaderValue(meta.LastModified.Value);
                canResume = true;
            }
        }

        if (offset > 0 && !canResume)
        {
            TryDelete(partPath);
            TryDelete(metaPath);
            offset = 0;
        }

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            TryDelete(partPath);
            TryDelete(metaPath);
            return true;
        }

        FileMode mode;
        long downloaded;
        long total;
        if (resp.StatusCode == HttpStatusCode.PartialContent && canResume)
        {
            var from = resp.Content.Headers.ContentRange?.From;
            if (from.HasValue && from.Value != offset)
            {
                TryDelete(partPath);
                TryDelete(metaPath);
                return true;
            }
            mode = FileMode.Append;
            downloaded = offset;
            total = resp.Content.Headers.ContentLength is { } len ? offset + len : -1;
        }
        else if (resp.StatusCode == HttpStatusCode.OK)
        {
            var freshMeta = new DownloadMeta
            {
                Url = url,
                ETag = resp.Headers.ETag is { IsWeak: false } strong ? strong.ToString() : null,
                LastModified = resp.Content.Headers.LastModified,
            };
            WriteDownloadMeta(metaPath, freshMeta);

            mode = FileMode.Create;
            downloaded = 0;
            total = resp.Content.Headers.ContentLength ?? -1;
        }
        else
        {
            resp.EnsureSuccessStatusCode();
            throw new HttpRequestException($"服务器返回状态码 {(int)resp.StatusCode}");
        }

        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = new FileStream(partPath, mode, FileAccess.Write, FileShare.None))
        {
            var buf = new byte[64 * 1024];
            var sw = Stopwatch.StartNew();

            while (true)
            {
                var read = await src.ReadAsync(buf, ct);
                if (read <= 0) break;

                await dst.WriteAsync(buf.AsMemory(0, read), ct);
                downloaded += read;

                if (sw.ElapsedMilliseconds >= 200)
                {
                    onProgress?.Invoke(downloaded, total);
                    sw.Restart();
                }
            }

            onProgress?.Invoke(downloaded, total);
        }

        if (File.Exists(dstPath)) File.Delete(dstPath);
        File.Move(partPath, dstPath);
        TryDelete(metaPath);
        return false;
    }

    private static DownloadMeta? ReadDownloadMeta(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath)) return null;
            return JsonSerializer.Deserialize<DownloadMeta>(File.ReadAllText(metaPath));
        }
        catch
        {
            return null;
        }
    }

    private static void WriteDownloadMeta(string metaPath, DownloadMeta meta)
    {
        try
        {
            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta));
        }
        catch
        {
            // Best-effort metadata persistence; absence simply disables resume on retry.
        }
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

    internal static string? FindCmdToolsRoot(string extractTmp)
    {
        static bool HasSdkManager(string dir) =>
            File.Exists(Path.Combine(dir, "bin", "sdkmanager.bat"));

        string[] candidates =
        [
            Path.Combine(extractTmp, "cmdline-tools"),
            Path.Combine(extractTmp, "tools"),
            extractTmp,
        ];
        foreach (var c in candidates)
        {
            if (HasSdkManager(c)) return c;
        }

        foreach (var file in Directory.EnumerateFiles(extractTmp, "sdkmanager.bat", SearchOption.AllDirectories))
        {
            var binDir = Path.GetDirectoryName(file);
            if (binDir is not null && string.Equals(Path.GetFileName(binDir), "bin", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(binDir);
            }
        }
        return null;
    }

    private static IReadOnlyList<string> BuildSdkArgs(string sdkDir, IReadOnlyList<string> proxyArgs, params string[] tailArgs)
    {
        var list = new List<string>(1 + proxyArgs.Count + tailArgs.Length)
        {
            $"--sdk_root={sdkDir}",
        };
        list.AddRange(proxyArgs);
        list.AddRange(tailArgs);
        return list;
    }

    private static IReadOnlyList<string> BuildSdkProxyArgs(EffectiveProxy effProxy)
    {
        if (!effProxy.Enabled) return [];
        return
        [
            "--proxy=http",
            $"--proxy_host={effProxy.Host}",
            $"--proxy_port={effProxy.Port}",
        ];
    }

    internal static string FormatCmdBatchArguments(string batPath, IReadOnlyList<string> args)
    {
        static string QuotePart(string value)
        {
            if (value.Contains('\r') || value.Contains('\n'))
            {
                throw new ArgumentException("命令行参数包含非法换行符");
            }
            return $"\"{value.Replace("\"", "\\\"")}\"";
        }

        var parts = new List<string>(args.Count + 1)
        {
            QuotePart(batPath),
        };
        foreach (var arg in args)
        {
            parts.Add(QuotePart(arg));
        }
        return $"/S /C \"{string.Join(' ', parts)}\"";
    }

    private static string BuildSdkJavaOpts(EffectiveProxy effProxy)
    {
        var opts = "-Djava.net.preferIPv4Stack=true -Dsun.net.client.defaultConnectTimeout=30000 -Dsun.net.client.defaultReadTimeout=60000";
        if (effProxy.Enabled)
        {
            opts += $" -Dhttp.proxyHost={effProxy.Host} -Dhttp.proxyPort={effProxy.Port} -Dhttps.proxyHost={effProxy.Host} -Dhttps.proxyPort={effProxy.Port}";
        }
        return opts;
    }

    private async Task<(int ExitCode, string ErrorHint)> RunBatchAsync(
        LauncherPaths p,
        string batPath,
        IReadOnlyList<string> args,
        string extraJavaOpts,
        string stdinText,
        Action<string>? onLine,
        CancellationToken ct)
    {
        if (!File.Exists(batPath))
        {
            throw new FileNotFoundException($"找不到命令行工具：{batPath}");
        }

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = FormatCmdBatchArguments(batPath, args),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        p.ApplyEnvironment(psi.Environment);

        if (!string.IsNullOrWhiteSpace(extraJavaOpts))
        {
            var existingKey = psi.Environment.Keys.FirstOrDefault(k => string.Equals(k, "JAVA_OPTS", StringComparison.OrdinalIgnoreCase));
            var existingVal = existingKey is not null ? psi.Environment[existingKey] : null;
            if (existingKey is not null && existingKey != "JAVA_OPTS")
            {
                psi.Environment.Remove(existingKey);
            }
            psi.Environment["JAVA_OPTS"] = string.IsNullOrWhiteSpace(existingVal)
                ? extraJavaOpts
                : $"{existingVal.Trim()} {extraJavaOpts}";
        }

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

        var linesLock = new object();
        var lines = new List<string>(80);

        void HandleLine(string line)
        {
            if (!PercentRegex.IsMatch(line))
            {
                lock (linesLock)
                {
                    lines.Add(line);
                    if (lines.Count > 80) lines.RemoveAt(0);
                }
            }
            if (onLine is not null) onLine(line);
            else _log("  " + line);
        }

        var outTask = ReadLinesAsync(proc.StandardOutput, HandleLine, ct);
        var errTask = ReadLinesAsync(proc.StandardError, HandleLine, ct);

        await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(ct));

        string hint;
        lock (linesLock)
        {
            hint = ExtractSdkErrorHint(lines);
        }
        return (proc.ExitCode, hint);
    }

    internal static string ExtractSdkErrorHint(List<string> lines)
    {
        string[] keywords = ["exception", "timed out", "timeout", "failed", "error", "refused", "unable", "warning"];
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            var lower = line.ToLowerInvariant();
            if (keywords.Any(kw => lower.Contains(kw, StringComparison.Ordinal)))
            {
                return line.Length > 220 ? line[..220] + "..." : line;
            }
        }

        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length > 0)
            {
                return line.Length > 220 ? line[..220] + "..." : line;
            }
        }
        return string.Empty;
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string> onLine, CancellationToken ct)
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
                        if (line.Length > 0) onLine(line);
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
            if (line.Length > 0) onLine(line);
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
