package emulator

import (
	"bufio"
	"fmt"
	"os"
	"path/filepath"
	"sort"
	"strings"

	"android-emulator-launcher/internal/config"
)

// ApplyAVDConfig updates the PlayPhone AVD config.ini with user-selected performance,
// storage, GPU, and screen settings while preserving existing Google Play device keys.
func ApplyAVDConfig(p config.Paths, cfg config.Config) error {
	iniPath := p.AVDConfigINI()
	if _, err := os.Stat(iniPath); err != nil {
		return fmt.Errorf("未找到模拟器配置文件，请先执行一键安装: %w", err)
	}

	kv, order, err := readINI(iniPath)
	if err != nil {
		return fmt.Errorf("读取模拟器配置失败: %w", err)
	}

	w, h, dpi := cfg.Dimensions()
	lcdWidth := fmt.Sprintf("%d", w)
	lcdHeight := fmt.Sprintf("%d", h)
	lcdDensity := fmt.Sprintf("%d", dpi)

	updates := map[string]string{
		"hw.cpu.ncore":            fmt.Sprintf("%d", cfg.CPUCores),
		"hw.ramSize":              fmt.Sprintf("%dM", cfg.RAMMB),
		"vm.heapSize":             "768M",
		"disk.dataPartition.size": fmt.Sprintf("%dG", cfg.StorageGB),
		"hw.gpu.enabled":          "yes",
		"hw.gpu.mode":             "auto",
		"hw.keyboard":             "yes",
		"hw.audioInput":           "yes",
		"hw.audioOutput":          "yes",
		"hw.lcd.width":            lcdWidth,
		"hw.lcd.height":           lcdHeight,
		"hw.lcd.density":          lcdDensity,
		"hw.lcd.vsync":            fmt.Sprintf("%d", cfg.MaxFPS),
		"fastboot.forceFastBoot":  "yes",
		"fastboot.forceColdBoot":  "no",
		"PlayStore.enabled":       "true",
		"showDeviceFrame":         "no",
		"skin.dynamic":            "yes",
		"skin.name":               fmt.Sprintf("%sx%s", lcdWidth, lcdHeight),
		"skin.path":               "_no_skin",
		"runtime.network.latency": "none",
		"runtime.network.speed":   "full",
	}

	for k, v := range updates {
		if _, exists := kv[k]; !exists {
			order = append(order, k)
		}
		kv[k] = v
	}

	return writeINI(iniPath, kv, order)
}

func readINI(path string) (map[string]string, []string, error) {
	f, err := os.Open(path)
	if err != nil {
		return nil, nil, err
	}
	defer f.Close()

	kv := make(map[string]string)
	var order []string
	scanner := bufio.NewScanner(f)
	for scanner.Scan() {
		line := strings.TrimSpace(scanner.Text())
		if line == "" || strings.HasPrefix(line, "#") || strings.HasPrefix(line, ";") {
			continue
		}
		idx := strings.IndexByte(line, '=')
		if idx <= 0 {
			continue
		}
		k := strings.TrimSpace(line[:idx])
		v := strings.TrimSpace(line[idx+1:])
		if _, exists := kv[k]; !exists {
			order = append(order, k)
		}
		kv[k] = v
	}
	if err := scanner.Err(); err != nil {
		return nil, nil, err
	}
	return kv, order, nil
}

func writeINI(path string, kv map[string]string, order []string) error {
	if err := os.MkdirAll(filepath.Dir(path), 0o755); err != nil {
		return err
	}
	seen := make(map[string]bool, len(order))
	var b strings.Builder
	for _, k := range order {
		if seen[k] {
			continue
		}
		seen[k] = true
		b.WriteString(k)
		b.WriteByte('=')
		b.WriteString(kv[k])
		b.WriteByte('\n')
	}
	var extra []string
	for k := range kv {
		if !seen[k] {
			extra = append(extra, k)
		}
	}
	sort.Strings(extra)
	for _, k := range extra {
		b.WriteString(k)
		b.WriteByte('=')
		b.WriteString(kv[k])
		b.WriteByte('\n')
	}
	return os.WriteFile(path, []byte(b.String()), 0o644)
}
