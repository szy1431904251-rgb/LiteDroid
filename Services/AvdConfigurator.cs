using System.IO;
using System.Text;
using LiteDroid.Models;

namespace LiteDroid.Services;

/// <summary>
/// Updates PlayPhone.avd\config.ini with 1080P/720P resolution, MaxFPS cap, CPU/RAM,
/// storage size, and Google Play settings while preserving existing device identity keys.
/// </summary>
public static class AvdConfigurator
{
    public static void Apply(LauncherPaths paths, LauncherConfig cfg)
    {
        var iniPath = paths.AvdConfigIni;
        if (!File.Exists(iniPath))
        {
            throw new FileNotFoundException("未找到模拟器配置文件，请先执行「一键安装环境」", iniPath);
        }

        var (kv, order) = ReadIni(iniPath);
        var (w, h, dpi) = cfg.GetDimensions();

        var updates = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["hw.cpu.ncore"] = cfg.CpuCores.ToString(),
            ["hw.ramSize"] = $"{cfg.RamMb}M",
            ["vm.heapSize"] = "768M",
            ["disk.dataPartition.size"] = $"{cfg.StorageGb}G",
            ["hw.gpu.enabled"] = "yes",
            ["hw.gpu.mode"] = "auto",
            ["hw.keyboard"] = "yes",
            ["hw.audioInput"] = "yes",
            ["hw.audioOutput"] = "yes",
            ["hw.accelerometer"] = "yes",
            ["hw.sensors.orientation"] = "yes",
            ["hw.lcd.width"] = w.ToString(),
            ["hw.lcd.height"] = h.ToString(),
            ["hw.lcd.density"] = dpi.ToString(),
            ["hw.lcd.vsync"] = cfg.MaxFps.ToString(),
            ["fastboot.forceFastBoot"] = "yes",
            ["fastboot.forceColdBoot"] = "no",
            ["PlayStore.enabled"] = "true",
            ["showDeviceFrame"] = "no",
            ["skin.dynamic"] = "yes",
            ["skin.name"] = $"{w}x{h}",
            ["skin.path"] = "_no_skin",
            ["runtime.network.latency"] = "none",
            ["runtime.network.speed"] = "full",
        };

        foreach (var (key, value) in updates)
        {
            if (!kv.ContainsKey(key))
            {
                order.Add(key);
            }
            kv[key] = value;
        }

        WriteIni(iniPath, kv, order);
    }

    private static (Dictionary<string, string> Map, List<string> Order) ReadIni(string path)
    {
        var kv = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                continue;

            var idx = line.IndexOf('=');
            if (idx <= 0) continue;

            var key = line[..idx].Trim();
            var value = line[(idx + 1)..].Trim();
            if (!kv.ContainsKey(key))
            {
                order.Add(key);
            }
            kv[key] = value;
        }

        return (kv, order);
    }

    private static void WriteIni(string path, Dictionary<string, string> kv, List<string> order)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder();

        foreach (var key in order)
        {
            if (!seen.Add(key)) continue;
            sb.Append(key).Append('=').Append(kv[key]).Append('\n');
        }

        foreach (var key in kv.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!seen.Add(key)) continue;
            sb.Append(key).Append('=').Append(kv[key]).Append('\n');
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }
}
