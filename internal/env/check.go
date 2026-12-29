package env

import (
	"context"
	"fmt"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"time"

	"android-emulator-launcher/internal/config"
	"android-emulator-launcher/internal/proc"
)

// Status represents a full health check of the portable emulator environment.
type Status struct {
	OS              string `json:"os"`
	Arch            string `json:"arch"`
	DataDir         string `json:"dataDir"`
	JDKInstalled    bool   `json:"jdkInstalled"`
	CmdToolsReady   bool   `json:"cmdToolsReady"`
	ADBReady        bool   `json:"adbReady"`
	EmulatorReady   bool   `json:"emulatorReady"`
	PlayImageReady  bool   `json:"playImageReady"`
	AVDReady        bool   `json:"avdReady"`
	AllReady        bool   `json:"allReady"`
	APILevel        int    `json:"apiLevel"`
	AccelStatus     string `json:"accelStatus"`     // "ok", "warn", "unknown"
	AccelMessage    string `json:"accelMessage"`    // Friendly Chinese explanation
	AEHDInstalled   bool   `json:"aehdInstalled"`
	CPUCoresHost    int    `json:"cpuCoresHost"`
}

// ProxyTestResult describes the outcome of testing the user's proxy.
type ProxyTestResult struct {
	OK        bool   `json:"ok"`
	LatencyMS int64  `json:"latencyMs"`
	Message   string `json:"message"`
}

// Check inspects the portable installation and virtualization readiness.
func Check(mgr *config.Manager) Status {
	cfg := mgr.Get()
	p := mgr.Paths()

	st := Status{
		OS:             runtime.GOOS,
		Arch:           runtime.GOARCH,
		DataDir:        p.DataDir,
		JDKInstalled:   p.JavaHome() != "",
		CmdToolsReady:  fileExists(p.SDKManagerPath()),
		ADBReady:       fileExists(p.ADBPath()),
		EmulatorReady:  fileExists(p.EmulatorPath()),
		PlayImageReady: dirNonEmpty(p.SystemImageDir(cfg.APILevel)),
		AVDReady:       fileExists(p.AVDConfigINI()),
		APILevel:       cfg.APILevel,
		AEHDInstalled:  fileExists(p.AEHDInstallerPath()),
		CPUCoresHost:   runtime.NumCPU(),
		AccelStatus:    "unknown",
		AccelMessage:   "完成一键安装后将自动检测硬件虚拟化加速状态",
	}

	st.AllReady = st.JDKInstalled && st.CmdToolsReady && st.ADBReady && st.EmulatorReady && st.PlayImageReady && st.AVDReady

	if fileExists(p.EmulatorCheckPath()) {
		st.AccelStatus, st.AccelMessage = checkEmulatorAccel(p)
	} else if runtime.GOOS == "windows" {
		st.AccelStatus, st.AccelMessage = quickWindowsVirtHint()
	}

	return st
}

func checkEmulatorAccel(p config.Paths) (string, string) {
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	cmd := exec.CommandContext(ctx, p.EmulatorCheckPath(), "accel")
	cmd.Env = p.BuildEnv()
	proc.HideWindow(cmd)
	out, err := cmd.CombinedOutput()
	text := strings.TrimSpace(string(out))
	lower := strings.ToLower(text)

	if err == nil && (strings.Contains(lower, "is installed and usable") || strings.Contains(lower, "whpx") || strings.Contains(lower, "aehd") || strings.Contains(lower, "kvm")) {
		if strings.Contains(lower, "whpx") {
			return "ok", "硬件虚拟化已就绪（Windows WHPX 加速）"
		}
		if strings.Contains(lower, "aehd") {
			return "ok", "硬件虚拟化已就绪（Google AEHD 加速）"
		}
		return "ok", "硬件虚拟化加速已就绪"
	}

	if strings.Contains(lower, "not installed") || strings.Contains(lower, "haxm") || strings.Contains(lower, "aehd") || strings.Contains(lower, "hypervisor") {
		return "warn", "未检测到虚拟化加速驱动：可点击「安装加速驱动」或开启 Windows「虚拟机平台」功能（同时确认主板 BIOS 已开启 SVM/VT-x）"
	}

	if text != "" {
		return "warn", "虚拟化检测提示：" + firstLine(text)
	}
	return "unknown", "暂未能确认虚拟化状态，启动时会自动尝试硬件加速"
}

func quickWindowsVirtHint() (string, string) {
	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
	defer cancel()

	cmd := exec.CommandContext(ctx, "powershell", "-NoProfile", "-Command",
		"(Get-CimInstance -ClassName Win32_Processor | Select-Object -First 1).VirtualizationFirmwareEnabled")
	proc.HideWindow(cmd)
	out, err := cmd.CombinedOutput()
	if err != nil {
		return "unknown", "点击「一键安装环境」后将自动配置并检测虚拟化加速"
	}
	val := strings.TrimSpace(strings.ToLower(string(out)))
	if val == "true" {
		return "ok", "主板 BIOS 虚拟化已开启，可以流畅运行模拟器"
	}
	if val == "false" {
		return "warn", "检测到主板 BIOS 虚拟化（AMD SVM / Intel VT-x）可能未开启，建议在 BIOS 中打开以获得流畅帧率"
	}
	return "unknown", "点击「一键安装环境」后将自动配置并检测虚拟化加速"
}

// TestProxy verifies TCP reachability of the proxy port and an HTTP probe to Google.
func TestProxy(ctx context.Context, rawAddr string) ProxyTestResult {
	host, port, fullURL, err := config.ParseProxy(rawAddr)
	if err != nil {
		return ProxyTestResult{OK: false, Message: err.Error()}
	}

	start := time.Now()
	conn, err := net.DialTimeout("tcp", net.JoinHostPort(host, port), 3*time.Second)
	if err != nil {
		return ProxyTestResult{
			OK:      false,
			Message: fmt.Sprintf("无法连接到本机代理端口 %s:%s，请确认代理软件已打开且端口号正确", host, port),
		}
	}
	_ = conn.Close()

	proxyURL, _ := url.Parse(fullURL)
	client := &http.Client{
		Timeout: 8 * time.Second,
		Transport: &http.Transport{
			Proxy: http.ProxyURL(proxyURL),
		},
	}

	req, _ := http.NewRequestWithContext(ctx, http.MethodGet, "https://dl.google.com/android/repository/repository2-3.xml", nil)
	req.Header.Set("User-Agent", "AndroidEmulatorLauncher/1.0")
	resp, err := client.Do(req)
	latency := time.Since(start).Milliseconds()
	if err != nil {
		return ProxyTestResult{
			OK:        false,
			LatencyMS: latency,
			Message:   fmt.Sprintf("代理端口已连通，但访问 Google 失败：%v", err),
		}
	}
	_ = resp.Body.Close()

	if resp.StatusCode >= 200 && resp.StatusCode < 400 {
		return ProxyTestResult{
			OK:        true,
			LatencyMS: latency,
			Message:   fmt.Sprintf("代理正常！访问 Google 成功（延迟 %d ms）", latency),
		}
	}

	return ProxyTestResult{
		OK:        false,
		LatencyMS: latency,
		Message:   fmt.Sprintf("代理返回状态码 %d，请检查代理节点是否可用", resp.StatusCode),
	}
}

func fileExists(path string) bool {
	info, err := os.Stat(path)
	return err == nil && !info.IsDir()
}

func dirNonEmpty(path string) bool {
	entries, err := os.ReadDir(path)
	if err != nil {
		return false
	}
	for _, e := range entries {
		if !strings.HasPrefix(e.Name(), ".") {
			return filepath.Base(e.Name()) != ""
		}
	}
	return false
}

func firstLine(s string) string {
	for _, line := range strings.Split(s, "\n") {
		line = strings.TrimSpace(line)
		if line != "" {
			return line
		}
	}
	return s
}
