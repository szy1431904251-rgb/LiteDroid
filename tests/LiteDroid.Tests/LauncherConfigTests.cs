using LiteDroid.Models;
using Xunit;

namespace LiteDroid.Tests;

public sealed class LauncherConfigTests
{
    [Theory]
    [InlineData("127.0.0.1:7890", true, "127.0.0.1", 7890, "http://127.0.0.1:7890")]
    [InlineData("http://127.0.0.1:7897", true, "127.0.0.1", 7897, "http://127.0.0.1:7897")]
    [InlineData("  127.0.0.1:10809  ", true, "127.0.0.1", 10809, "http://127.0.0.1:10809")]
    [InlineData("", false, "", 0, "")]
    [InlineData("127.0.0.1", false, "", 0, "")]
    [InlineData("not a url", false, "", 0, "")]
    public void TryParseProxy_HandlesValidAndInvalidInputs(
        string raw, bool expectedOk, string expectedHost, int expectedPort, string expectedUrl)
    {
        var ok = LauncherConfig.TryParseProxy(raw, out var host, out var port, out var fullUrl, out var err);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedHost, host);
            Assert.Equal(expectedPort, port);
            Assert.Equal(expectedUrl, fullUrl);
            Assert.Equal(string.Empty, err);
        }
        else
        {
            Assert.NotEmpty(err);
        }
    }

    [Fact]
    public void Normalize_ClampsInvalidValuesAndAppliesPresets()
    {
        var cfg = new LauncherConfig
        {
            ApiLevel = 99,
            PerformancePreset = "ultra",
            StorageGb = 5,
            Resolution = "4k",
            Orientation = "diagonal",
            MaxFps = 144,
            GpuMode = "invalid",
            ProxyAddress = "   ",
        };
        cfg.Normalize();

        Assert.Equal(34, cfg.ApiLevel);
        Assert.Equal(8, cfg.CpuCores);
        Assert.Equal(12288, cfg.RamMb);
        Assert.Equal(32, cfg.StorageGb);
        Assert.Equal("1080p", cfg.Resolution);
        Assert.Equal("portrait", cfg.Orientation);
        Assert.Equal(60, cfg.MaxFps);
        Assert.Equal("host", cfg.GpuMode);
        Assert.Equal("127.0.0.1:7890", cfg.ProxyAddress);
    }

    [Theory]
    [InlineData("1080p", "portrait", 1080, 1920, 420)]
    [InlineData("1080p", "landscape", 1920, 1080, 320)]
    [InlineData("720p", "portrait", 720, 1280, 320)]
    [InlineData("720p", "landscape", 1280, 720, 240)]
    public void GetDimensions_ReturnsExpectedGeometry(
        string res, string ori, int w, int h, int dpi)
    {
        var cfg = new LauncherConfig { Resolution = res, Orientation = ori };
        Assert.Equal((w, h, dpi), cfg.GetDimensions());
    }

    [Fact]
    public void ConfigManager_RoundTripsToDisk()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-cfg-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var mgr = new ConfigManager(tempDir);
            var cfg = mgr.Get();
            cfg.PerformancePreset = "quiet";
            cfg.MaxFps = 90;
            cfg.ProxyEnabled = true;
            cfg.ProxyAddress = "127.0.0.1:7897";
            mgr.Save(cfg);

            var reloaded = new ConfigManager(tempDir).Get();
            Assert.Equal("quiet", reloaded.PerformancePreset);
            Assert.Equal(4, reloaded.CpuCores);
            Assert.Equal(6144, reloaded.RamMb);
            Assert.Equal(90, reloaded.MaxFps);
            Assert.True(reloaded.ProxyEnabled);
            Assert.Equal("127.0.0.1:7897", reloaded.ProxyAddress);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LauncherPaths_UsesLiteDroidDataByDefaultAndReusesLegacyDir()
    {
        var freshDir = Path.Combine(Path.GetTempPath(), "ld-fresh-" + Guid.NewGuid().ToString("N"));
        var legacyBaseDir = Path.Combine(Path.GetTempPath(), "ld-legacy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var freshPaths = new LauncherPaths(freshDir);
            Assert.Equal(Path.Combine(Path.GetFullPath(freshDir), LauncherPaths.DataDirName), freshPaths.DataDir);
            Assert.True(Directory.Exists(freshPaths.DataDir));

            var existingLegacy = Path.Combine(legacyBaseDir, LauncherPaths.LegacyDataDirName);
            Directory.CreateDirectory(existingLegacy);
            var legacyPaths = new LauncherPaths(legacyBaseDir);
            Assert.Equal(Path.GetFullPath(existingLegacy), legacyPaths.DataDir);
        }
        finally
        {
            if (Directory.Exists(freshDir)) Directory.Delete(freshDir, recursive: true);
            if (Directory.Exists(legacyBaseDir)) Directory.Delete(legacyBaseDir, recursive: true);
        }
    }
    [Theory]
    [InlineData("""{"proxyEnabled":true}""", "manual")]
    [InlineData("""{"proxyEnabled":false}""", "off")]
    [InlineData("""{"proxyMode":" SYSTEM ","proxyEnabled":false}""", "system")]
    [InlineData("""{"proxyEnabled":true,"proxyMode":"unknown"}""", "off")]
    [InlineData("""{"proxyMode":" Manual "}""", "manual")]
    public void MigratesAndPersistsProxyMode(string json, string expected)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = new LauncherPaths(root.FullName).ConfigFile;
            File.WriteAllText(path, json);
            var manager = new ConfigManager(root.FullName);
            var cfg = manager.Get();
            Assert.Equal(expected, cfg.ProxyMode);
            manager.Save(cfg);
            using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(expected, saved.RootElement.GetProperty("proxyMode").GetString());
            Assert.Equal(expected != "off", saved.RootElement.GetProperty("proxyEnabled").GetBoolean());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void FreshConfig_DefaultsToSystemProxyMode()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var manager = new ConfigManager(root.FullName);
            var cfg = manager.Get();
            Assert.Equal("system", cfg.ProxyMode);
            Assert.True(cfg.ProxyEnabled);
        }
        finally { root.Delete(true); }
    }
}
