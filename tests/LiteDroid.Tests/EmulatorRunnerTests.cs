using LiteDroid.Models;
using LiteDroid.Services;
using Xunit;

namespace LiteDroid.Tests;

public sealed class EmulatorRunnerTests
{
    [Fact]
    public void BuildAdbArgs_PrependsTargetSerial()
    {
        var args = EmulatorRunner.BuildAdbArgs("emulator-5556", "install", "-r", "/tmp/app.apk");
        Assert.Equal(["-s", "emulator-5556", "install", "-r", "/tmp/app.apk"], args);
    }

    [Fact]
    public void AllocateEmulatorPort_ReturnsValidEvenPortInRange()
    {
        var port = EmulatorRunner.AllocateEmulatorPort();
        Assert.InRange(port, 5554, 5584);
        Assert.Equal(0, port % 2);
    }

    [Fact]
    public void ValidateAehdInstallerPath_AcceptsValidLayout()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-aehd-ok-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new LauncherPaths(tempDir);
            var dir = Path.GetDirectoryName(paths.AehdInstallerPath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(paths.AehdInstallerPath, "@echo off");
            File.WriteAllText(Path.Combine(dir, "package.xml"), "<pkg/>");

            var validated = EmulatorRunner.ValidateAehdInstallerPath(paths);
            Assert.Equal(Path.GetFullPath(paths.AehdInstallerPath), validated);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ValidateAehdInstallerPath_RejectsMissingScriptAndMissingMarkerFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-aehd-miss-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new LauncherPaths(tempDir);
            Assert.Throws<FileNotFoundException>(() => EmulatorRunner.ValidateAehdInstallerPath(paths));

            var dir = Path.GetDirectoryName(paths.AehdInstallerPath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(paths.AehdInstallerPath, "@echo off");

            Assert.Throws<InvalidOperationException>(() => EmulatorRunner.ValidateAehdInstallerPath(paths));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ValidateAehdInstallerPath_RejectsShellMetacharactersInPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-aehd&bad-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new LauncherPaths(tempDir);
            var dir = Path.GetDirectoryName(paths.AehdInstallerPath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(paths.AehdInstallerPath, "@echo off");
            File.WriteAllText(Path.Combine(dir, "package.xml"), "<pkg/>");

            Assert.Throws<InvalidOperationException>(() => EmulatorRunner.ValidateAehdInstallerPath(paths));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ValidateAehdInstallerPath_RejectsSymlinkedScript()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-aehd-sym-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new LauncherPaths(tempDir);
            var dir = Path.GetDirectoryName(paths.AehdInstallerPath)!;
            Directory.CreateDirectory(dir);
            var realTarget = Path.Combine(tempDir, "real.bat");
            File.WriteAllText(realTarget, "@echo off");
            File.WriteAllText(Path.Combine(dir, "package.xml"), "<pkg/>");

            try
            {
                File.CreateSymbolicLink(paths.AehdInstallerPath, realTarget);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Skip symlink creation if platform denies unprivileged symlinks.
                return;
            }

            Assert.Throws<InvalidOperationException>(() => EmulatorRunner.ValidateAehdInstallerPath(paths));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
    [Theory]
    [InlineData("app.APK", "install")]
    [InlineData("my photo.JPG", "/sdcard/Pictures/")]
    [InlineData("clip.mp4", "/sdcard/Pictures/")]
    [InlineData("image.jpg.zip", "/sdcard/Download/")]
    public void RoutesFiles(string file, string folder) =>
        Assert.Equal(folder, EmulatorRunner.Destination(file));

    [Theory]
    [InlineData("1\r\n", 0)]
    [InlineData("0", 1)]
    [InlineData("3", 0)]
    public void TogglesOrientation(string value, int next) =>
        Assert.Equal(next, EmulatorRunner.NextRotation(value));

    [Fact]
    public void QuotesRemoteShellText()
    {
        var argument = EmulatorRunner.InputArgument("a b'&$");
        Assert.Equal("'a%sb'\\''&$'", argument);
        Assert.Equal(["-s", "emulator-5558", "shell", "input", "text", argument],
            EmulatorRunner.BuildAdbArgs("emulator-5558", "shell", "input", "text", argument));
        Assert.Throws<ArgumentException>(() => EmulatorRunner.InputArgument("换行\n"));
    }

    [Fact]
    public void BuildLaunchArgs_DisablesVulkanByDefaultAndRespectsToggle()
    {
        var proxy = new EffectiveProxy(false, "", 0, "", "off");
        var defaultCfg = new LauncherConfig();
        Assert.True(defaultCfg.DisableVulkan);

        var args = EmulatorRunner.BuildLaunchArgs(defaultCfg, 5554, proxy, coldBoot: true, wipeData: false);
        var idx = args.ToList().IndexOf("-feature");
        Assert.True(idx >= 0);
        Assert.Equal("-Vulkan", args[idx + 1]);
        Assert.Contains("-no-snapshot-load", args);

        defaultCfg.DisableVulkan = false;
        var vulkanOnArgs = EmulatorRunner.BuildLaunchArgs(defaultCfg, 5554, proxy, coldBoot: false, wipeData: false);
        Assert.DoesNotContain("-Vulkan", vulkanOnArgs);
    }

    [Theory]
    [InlineData("--------- beginning of crash\nF/libc: Fatal signal 11 in libvulkan_enc.so", "Vulkan")]
    [InlineData("java.lang.UnsatisfiedLinkError: dlopen failed: libfoo.so is 32-bit instead of 64-bit", "ARM")]
    [InlineData("java.lang.OutOfMemoryError: Failed to allocate", "内存不足")]
    [InlineData("F/libc: Fatal signal 6 (SIGABRT), code -1", "原生层崩溃")]
    [InlineData("--------- beginning of crash\n", "暂未在 crash 缓冲区发现崩溃记录")]
    public void DiagnoseCrashLog_ClassifiesCommonCrashPatterns(string sample, string expectedFragment)
    {
        var summary = EmulatorRunner.DiagnoseCrashLog(sample);
        Assert.Contains(expectedFragment, summary);
    }
}
