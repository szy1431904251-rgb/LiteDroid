using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using LiteDroid.Models;

namespace LiteDroid.Services;

public sealed record EffectiveProxy(bool Enabled, string Host, int Port, string FullUrl, string Source)
{
    public string Guest => Enabled ? ProxyResolver.ToAndroidGuestProxy(Host, Port) : ":0";
}

public static class ProxyResolver
{
    private static readonly EffectiveProxy Direct = new(false, "", 0, "", "off");

    public static string ToAndroidGuestProxy(string host, int port)
    {
        host = host.Trim('[', ']');
        if (host.ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1" or "0.0.0.0")
            host = "10.0.2.2";
        return host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
    }

    public static async Task<EffectiveProxy> ResolveAsync(LauncherConfig cfg, CancellationToken ct = default,
        IWebProxy? system = null)
    {
        ct.ThrowIfCancellationRequested();
        if (cfg.ProxyMode == "off") return Direct;
        if (cfg.ProxyMode == "manual")
        {
            if (!LauncherConfig.TryParseProxy(cfg.ProxyAddress, out var host, out var port, out var url, out var error))
                throw new InvalidOperationException(error);
            return new(true, host, port, url, "manual");
        }

        try
        {
            var target = new Uri("https://dl.google.com/");
            var uri = await Task.Run(() => (system ?? HttpClient.DefaultProxy).GetProxy(target), ct);
            if (uri == null || uri == target || uri.Scheme != "http" || uri.Port <= 0 ||
                uri.HostNameType == UriHostNameType.Basic) return Direct;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1500);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(uri.IdnHost, uri.Port, timeout.Token);
            return new(true, uri.IdnHost, uri.Port, $"http://{uri.Host}:{uri.Port}", "system");
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return Direct; }
    }
}
