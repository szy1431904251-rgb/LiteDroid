using LiteDroid.Models;
using LiteDroid.Services;
using Xunit;

namespace LiteDroid.Tests;

public sealed class AvdConfiguratorTests
{
    [Fact]
    public void Apply_UpdatesTunedKeysAndPreservesIdentityKeys()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-avd-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new LauncherPaths(tempDir);
            Directory.CreateDirectory(paths.AvdDir);
            File.WriteAllText(paths.AvdConfigIni, string.Join('\n',
                "avd.ini.encoding=UTF-8",
                "image.sysdir.1=system-images/android-34/google_apis_playstore/x86_64/",
                "hw.cpu.ncore=2",
                "hw.ramSize=2048M"));

            var cfg = new LauncherConfig
            {
                PerformancePreset = "gaming",
                Resolution = "720p",
                Orientation = "landscape",
                MaxFps = 120,
                StorageGb = 48,
            };
            cfg.Normalize();

            AvdConfigurator.Apply(paths, cfg);

            var lines = File.ReadAllLines(paths.AvdConfigIni)
                .Select(l => l.Split('=', 2))
                .Where(p => p.Length == 2)
                .ToDictionary(p => p[0], p => p[1]);

            Assert.Equal("UTF-8", lines["avd.ini.encoding"]);
            Assert.Equal("system-images/android-34/google_apis_playstore/x86_64/", lines["image.sysdir.1"]);
            Assert.Equal("6", lines["hw.cpu.ncore"]);
            Assert.Equal("8192M", lines["hw.ramSize"]);
            Assert.Equal("48G", lines["disk.dataPartition.size"]);
            Assert.Equal("1280", lines["hw.lcd.width"]);
            Assert.Equal("720", lines["hw.lcd.height"]);
            Assert.Equal("240", lines["hw.lcd.density"]);
            Assert.Equal("120", lines["hw.lcd.vsync"]);
            Assert.Equal("true", lines["PlayStore.enabled"]);
            Assert.Equal("yes", lines["hw.accelerometer"]);
            Assert.Equal("yes", lines["hw.sensors.orientation"]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
