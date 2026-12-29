using PlayEmulatorLauncher.Models;
using PlayEmulatorLauncher.Services;
using Xunit;

namespace PlayEmulatorLauncher.Tests;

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
}
