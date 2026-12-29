using System.Net;
using System.Net.Sockets;
using LiteDroid.Models;
using LiteDroid.Services;
using Xunit;

namespace LiteDroid.Tests;

public sealed class ProxyResolverTests
{
    [Theory]
    [InlineData("127.0.0.1", "10.0.2.2")]
    [InlineData("localhost", "10.0.2.2")]
    [InlineData("::1", "10.0.2.2")]
    [InlineData("0.0.0.0", "10.0.2.2")]
    [InlineData("192.168.1.5", "192.168.1.5")]
    [InlineData("2001:db8::2", "[2001:db8::2]")]
    public void MapsGuestAddress(string host, string expected) =>
        Assert.Equal(expected + ":8080", ProxyResolver.ToAndroidGuestProxy(host, 8080));

    [Fact]
    public async Task OffAndManualIgnoreSystem()
    {
        var cfg = new LauncherConfig { ProxyAddress = "localhost:1234" };
        Assert.Equal(":0", (await ProxyResolver.ResolveAsync(cfg)).Guest);
        cfg.ProxyMode = "manual";
        var manual = await ProxyResolver.ResolveAsync(cfg);
        Assert.Equal("http://localhost:1234", manual.FullUrl);
        Assert.Equal("10.0.2.2:1234", manual.Guest);
        cfg.ProxyAddress = "bad";
        await Assert.ThrowsAsync<InvalidOperationException>(() => ProxyResolver.ResolveAsync(cfg));
    }

    [Fact]
    public async Task SystemRequiresReachableHttpListener()
    {
        var cfg = new LauncherConfig { ProxyMode = "system" };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var proxy = new WebProxy($"http://127.0.0.1:{port}");
        var result = await ProxyResolver.ResolveAsync(cfg, system: proxy);
        Assert.Equal("system", result.Source);
        Assert.Equal($"10.0.2.2:{port}", result.Guest);
        listener.Stop();
        Assert.False((await ProxyResolver.ResolveAsync(cfg, system: proxy)).Enabled);
        Assert.False((await ProxyResolver.ResolveAsync(cfg, system: new WebProxy())).Enabled);
    }
}
