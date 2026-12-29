using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using LiteDroid.Models;

namespace LiteDroid.Services;

public sealed class EnvStatus
{
    public bool JdkInstalled { get; set; }
    public bool CmdToolsReady { get; set; }
    public bool AdbReady { get; set; }
    public bool EmulatorReady { get; set; }
    public bool PlayImageReady { get; set; }
    public bool AvdReady { get; set; }
    public bool AllReady { get; set; }
    public bool AehdInstalled { get; set; }
    public string AccelStatus { get; set; } = "unknown"; // ok, warn, unknown
    public string AccelMessage { get; set; } = "完成一键安装后将自动检测硬件虚拟化加速状态";
}

public sealed class ProxyTestResult
{
    public bool Ok { get; set; }
    public long LatencyMs { get; set; }
    public string Message { get; set; } = string.Empty;
}

public static class EnvChecker
{
    public static async Task<EnvStatus> CheckAsync(ConfigManager cfgMgr, CancellationToken ct = default)
    {
        var cfg = cfgMgr.Get();
        var p = cfgMgr.Paths;

        var st = new EnvStatus
        {
            JdkInstalled = !string.IsNullOrEmpty(p.JavaHome()),
            CmdToolsReady = File.Exists(p.SdkManagerPath),
            AdbReady = File.Exists(p.AdbPath),
            EmulatorReady = File.Exists(p.EmulatorPath),
            PlayImageReady = DirectoryHasEntries(p.SystemImageDir(cfg.ApiLevel)),
            AvdReady = File.Exists(p.AvdConfigIni),
            AehdInstalled = File.Exists(p.AehdInstallerPath),
        };

        st.AllReady = st.JdkInstalled && st.CmdToolsReady && st.AdbReady &&
                      st.EmulatorReady && st.PlayImageReady && st.AvdReady;

        if (File.Exists(p.EmulatorCheckPath))
        {
            (st.AccelStatus, st.AccelMessage) = await CheckEmulatorAccelAsync(p, ct);
        }
        else if (OperatingSystem.IsWindows())
        {
            (st.AccelStatus, st.AccelMessage) = await QuickWindowsVirtHintAsync(ct);
        }

        return st;
    }

    private static async Task<(string Status, string Message)> CheckEmulatorAccelAsync(LauncherPaths p, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var psi = new ProcessStartInfo
            {
                FileName = p.EmulatorCheckPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("accel");
            p.ApplyEnvironment(psi.Environment);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return ("unknown", "暂未能确认虚拟化状态，启动时会自动尝试硬件加速");
            }

            var stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderr = await proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var text = $"{stdout}\n{stderr}".Trim();
            var lower = text.ToLowerInvariant();

            if (proc.ExitCode == 0 && (lower.Contains("is installed and usable") || lower.Contains("whpx") || lower.Contains("aehd") || lower.Contains("kvm")))
            {
                if (lower.Contains("whpx"))
                    return ("ok", "硬件虚拟化已就绪（Windows WHPX 加速）");
                if (lower.Contains("aehd"))
                    return ("ok", "硬件虚拟化已就绪（Google AEHD 加速）");
                return ("ok", "硬件虚拟化加速已就绪");
            }

            if (lower.Contains("not installed") || lower.Contains("haxm") || lower.Contains("aehd") || lower.Contains("hypervisor"))
            {
                return ("warn", "未检测到虚拟化加速驱动：可点击「安装加速驱动」或开启 Windows「虚拟机平台」（同时确认主板 BIOS 已开启 AMD SVM / Intel VT-x）");
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                return ("warn", "虚拟化检测提示：" + FirstLine(text));
            }
        }
        catch
        {
            // Ignore timeout / check failure and return unknown hint.
        }

        return ("unknown", "暂未能确认虚拟化状态，启动时会自动尝试硬件加速");
    }

    private static async Task<(string Status, string Message)> QuickWindowsVirtHintAsync(CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("(Get-CimInstance -ClassName Win32_Processor | Select-Object -First 1).VirtualizationFirmwareEnabled");

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return ("unknown", "点击「一键安装环境」后将自动配置并检测虚拟化加速");
            }

            var output = (await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token)).Trim().ToLowerInvariant();
            await proc.WaitForExitAsync(timeoutCts.Token);

            if (output == "true")
                return ("ok", "主板 BIOS 虚拟化已开启，可以流畅运行模拟器");
            if (output == "false")
                return ("warn", "检测到主板 BIOS 虚拟化（AMD SVM / Intel VT-x）可能未开启，建议在 BIOS 中打开以获得流畅帧率");
        }
        catch
        {
            // Fall through to default hint.
        }

        return ("unknown", "点击「一键安装环境」后将自动配置并检测虚拟化加速");
    }

    public static async Task<ProxyTestResult> TestProxyAsync(string rawAddr, CancellationToken ct = default)
    {
        if (!LauncherConfig.TryParseProxy(rawAddr, out var host, out var port, out var fullUrl, out var parseError))
        {
            return new ProxyTestResult { Ok = false, Message = parseError };
        }

        try
        {
            using var tcp = new TcpClient();
            using var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tcpCts.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(host, port, tcpCts.Token);
        }
        catch
        {
            return new ProxyTestResult
            {
                Ok = false,
                Message = $"无法连接到本机代理端口 {host}:{port}，请确认代理软件已打开且端口号正确",
            };
        }

        return await TestHttpAsync(fullUrl, ct);
    }

    public static Task<ProxyTestResult> TestDirectAsync(CancellationToken ct = default) => TestHttpAsync(null, ct);

    private static async Task<ProxyTestResult> TestHttpAsync(string? fullUrl, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var route = fullUrl == null ? "直连 / TUN" : "代理";
        try
        {
            var handler = new HttpClientHandler
            {
                Proxy = fullUrl == null ? null : new WebProxy(fullUrl),
                UseProxy = fullUrl != null,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("LiteDroid/2.4.2");

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://dl.google.com/android/repository/repository2-3.xml");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();

            if ((int)resp.StatusCode is >= 200 and < 400)
            {
                return new ProxyTestResult
                {
                    Ok = true,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Message = $"{route}正常！访问 Google 成功（延迟 {sw.ElapsedMilliseconds} ms）",
                };
            }

            return new ProxyTestResult
            {
                Ok = false,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"{route}返回状态码 {(int)resp.StatusCode}",
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ProxyTestResult
            {
                Ok = false,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"{route}访问 Google 失败：{ex.Message}",
            };
        }
    }

    private static bool DirectoryHasEntries(string path)
    {
        if (!Directory.Exists(path)) return false;
        return Directory.EnumerateFileSystemEntries(path)
            .Any(e => !Path.GetFileName(e).StartsWith('.'));
    }

    private static string FirstLine(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            if (!string.IsNullOrEmpty(t)) return t;
        }
        return text;
    }
}
