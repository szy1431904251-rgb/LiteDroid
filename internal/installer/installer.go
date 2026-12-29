package installer

import (
	"bufio"
	"context"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"
	"strings"
	"sync"

	"android-emulator-launcher/internal/config"
	"android-emulator-launcher/internal/emulator"
	"android-emulator-launcher/internal/proc"
)

// ProgressEvent communicates live installation status to the UI.
type ProgressEvent struct {
	Active  bool   `json:"active"`
	Percent int    `json:"percent"`
	Stage   string `json:"stage"`
	Detail  string `json:"detail"`
	Error   string `json:"error,omitempty"`
}

// Logger receives human-readable log lines.
type Logger func(line string)

// Manager orchestrates the one-click portable installation.
type Manager struct {
	cfgMgr *config.Manager
	logFn  Logger

	mu       sync.Mutex
	running  bool
	cancel   context.CancelFunc
	progress ProgressEvent
	onUpdate func(ProgressEvent)
}

func NewManager(cfgMgr *config.Manager, logFn Logger, onUpdate func(ProgressEvent)) *Manager {
	return &Manager{
		cfgMgr:   cfgMgr,
		logFn:    logFn,
		onUpdate: onUpdate,
	}
}

func (m *Manager) Progress() ProgressEvent {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.progress
}

func (m *Manager) IsRunning() bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.running
}

func (m *Manager) setProgress(active bool, pct int, stage, detail, errMsg string) {
	ev := ProgressEvent{
		Active:  active,
		Percent: pct,
		Stage:   stage,
		Detail:  detail,
		Error:   errMsg,
	}
	m.mu.Lock()
	m.progress = ev
	m.mu.Unlock()
	if m.onUpdate != nil {
		m.onUpdate(ev)
	}
}

func (m *Manager) log(format string, args ...any) {
	if m.logFn != nil {
		m.logFn(fmt.Sprintf(format, args...))
	}
}

// Cancel stops an ongoing installation.
func (m *Manager) Cancel() {
	m.mu.Lock()
	cancel := m.cancel
	m.mu.Unlock()
	if cancel != nil {
		cancel()
	}
}

// Start runs the full installation pipeline asynchronously.
func (m *Manager) Start() error {
	m.mu.Lock()
	if m.running {
		m.mu.Unlock()
		return fmt.Errorf("安装任务正在进行中")
	}
	ctx, cancel := context.WithCancel(context.Background())
	m.running = true
	m.cancel = cancel
	m.mu.Unlock()

	go func() {
		defer func() {
			m.mu.Lock()
			m.running = false
			m.cancel = nil
			m.mu.Unlock()
		}()

		if err := m.runPipeline(ctx); err != nil {
			m.log("[错误] 安装中断: %v", err)
			m.setProgress(false, m.Progress().Percent, "安装未完成", err.Error(), err.Error())
			return
		}
		m.log("[完成] 全部组件与 Google Play 模拟器安装就绪！")
		m.setProgress(false, 100, "安装完成", "现在可以点击「启动模拟器」直接开机使用了！", "")
	}()
	return nil
}

func (m *Manager) runPipeline(ctx context.Context) error {
	cfg := m.cfgMgr.Get()
	p := m.cfgMgr.Paths()

	if err := os.MkdirAll(p.TempDir, 0o755); err != nil {
		return err
	}
	if err := os.MkdirAll(p.SDKDir, 0o755); err != nil {
		return err
	}
	if err := os.MkdirAll(p.AVDHome, 0o755); err != nil {
		return err
	}

	// Step 1: Portable JDK 17
	if p.JavaHome() == "" {
		m.log("[1/5] 正在下载便携版 Java 17 运行环境（不污染系统）...")
		m.setProgress(true, 5, "第 1/5 步：准备 Java 环境", "正在连接 Adoptium 下载便携版 OpenJDK 17...", "")
		jdkZip := filepath.Join(p.TempDir, "jdk17.zip")
		err := DownloadFile(ctx, cfg, AdoptiumJDK17WinURL, jdkZip, func(dl, total int64) {
			if total > 0 {
				pct := 5 + int(float64(dl)/float64(total)*12)
				m.setProgress(true, pct, "第 1/5 步：下载 Java 环境", fmt.Sprintf("已下载 %.1f MB / %.1f MB", float64(dl)/1048576, float64(total)/1048576), "")
			}
		})
		if err != nil {
			return fmt.Errorf("下载便携版 Java 失败: %w", err)
		}
		m.setProgress(true, 18, "第 1/5 步：解压 Java 环境", "正在解压便携版 Java...", "")
		if err := Unzip(jdkZip, p.JDKDir); err != nil {
			return fmt.Errorf("解压 Java 失败: %w", err)
		}
		_ = os.Remove(jdkZip)
		m.log("[1/5] 便携版 Java 17 已就绪: %s", p.JavaHome())
	} else {
		m.log("[1/5] 检测到便携版 Java 已存在，跳过下载")
	}

	// Step 2: Android Command-line Tools
	if _, err := os.Stat(p.SDKManagerPath()); err != nil {
		m.log("[2/5] 正在获取 Google 官方 Android 命令行工具...")
		m.setProgress(true, 22, "第 2/5 步：下载 Google 工具链", "正在查询最新版本下载地址...", "")
		cmdURL := ResolveCmdToolsURL(ctx, cfg)
		m.log("[2/5] 下载地址: %s", cmdURL)
		cmdZip := filepath.Join(p.TempDir, "cmdline-tools.zip")
		err := DownloadFile(ctx, cfg, cmdURL, cmdZip, func(dl, total int64) {
			if total > 0 {
				pct := 22 + int(float64(dl)/float64(total)*10)
				m.setProgress(true, pct, "第 2/5 步：下载 Google 工具链", fmt.Sprintf("已下载 %.1f MB / %.1f MB", float64(dl)/1048576, float64(total)/1048576), "")
			}
		})
		if err != nil {
			return fmt.Errorf("下载 Android 工具链失败: %w", err)
		}

		m.setProgress(true, 33, "第 2/5 步：解压 Google 工具链", "正在整理目录结构...", "")
		extractTmp := filepath.Join(p.TempDir, "cmdline-extract")
		_ = os.RemoveAll(extractTmp)
		if err := Unzip(cmdZip, extractTmp); err != nil {
			return fmt.Errorf("解压工具链失败: %w", err)
		}
		_ = os.Remove(cmdZip)

		// Move extracted cmdline-tools into <sdk>/cmdline-tools/latest
		targetLatest := filepath.Join(p.SDKDir, "cmdline-tools", "latest")
		_ = os.RemoveAll(targetLatest)
		if err := os.MkdirAll(filepath.Dir(targetLatest), 0o755); err != nil {
			return err
		}
		srcDir := filepath.Join(extractTmp, "cmdline-tools")
		if _, err := os.Stat(srcDir); err != nil {
			srcDir = extractTmp
		}
		if err := os.Rename(srcDir, targetLatest); err != nil {
			return fmt.Errorf("移动工具链目录失败: %w", err)
		}
		_ = os.RemoveAll(extractTmp)
		m.log("[2/5] Google 工具链安装完成")
	} else {
		m.log("[2/5] 检测到 Google 工具链已存在，跳过下载")
	}

	proxyArgs, err := sdkProxyArgs(cfg)
	if err != nil {
		return err
	}

	// Step 3: Accept licenses automatically
	m.log("[3/5] 正在自动确认 Google 官方软件许可协议...")
	m.setProgress(true, 38, "第 3/5 步：确认官方协议", "正在自动同意 Android SDK 许可协议...", "")
	licArgs := append([]string{"--sdk_root=" + p.SDKDir}, proxyArgs...)
	licArgs = append(licArgs, "--licenses")
	if err := m.runSDKCommand(ctx, p, p.SDKManagerPath(), licArgs, strings.Repeat("y\n", 20)); err != nil {
		m.log("[3/5] 协议确认返回提示（部分情况下可继续）: %v", err)
	}

	// Step 4: Download platform-tools, emulator, and Google Play system image
	sysImgPkg := cfg.SystemImagePackage()
	m.log("[4/5] 正在下载模拟器引擎与 Android %d (Google Play) 镜像，文件较大（约 2GB）请耐心等待...", apiToAndroidVersion(cfg.APILevel))
	m.setProgress(true, 45, "第 4/5 步：下载模拟器与 Play 镜像", "正在下载 QEMU 模拟器引擎和 Google Play 官方系统镜像（约 2GB）...", "")

	installArgs := append([]string{"--sdk_root=" + p.SDKDir}, proxyArgs...)
	installArgs = append(installArgs,
		"--install",
		"platform-tools",
		"emulator",
		sysImgPkg,
	)
	if err := m.runSDKCommandWithProgress(ctx, p, p.SDKManagerPath(), installArgs, 45, 86); err != nil {
		return fmt.Errorf("下载模拟器或 Google Play 镜像失败（若网络超时，请检查代理是否正常后重试）: %w", err)
	}

	// Best-effort download of Google AEHD driver on Windows (helpful for AMD/Intel when Hyper-V is off)
	if runtime.GOOS == "windows" {
		m.log("[4/5] 正在顺便获取 Google 官方硬件加速驱动包（AEHD）...")
		aehdArgs := append([]string{"--sdk_root=" + p.SDKDir}, proxyArgs...)
		aehdArgs = append(aehdArgs, "--install", "extras;google;Android_Emulator_Hypervisor_Driver")
		if err := m.runSDKCommand(ctx, p, p.SDKManagerPath(), aehdArgs, ""); err != nil {
			m.log("[提示] 预下载 AEHD 驱动包跳过（若电脑已启用 WHPX/Hyper-V 则无需此驱动）")
		}
	}

	// Step 5: Create & tune PlayPhone AVD
	m.log("[5/5] 正在创建带 Google Play 商店的虚拟手机并优化性能配置...")
	m.setProgress(true, 90, "第 5/5 步：创建虚拟手机", "正在创建 PlayPhone 并应用高性能与大存储调优...", "")

	createArgs := []string{
		"create", "avd",
		"--name", config.DefaultAVDName,
		"--package", sysImgPkg,
		"--device", "pixel_7",
		"--force",
	}
	if err := m.runSDKCommand(ctx, p, p.AVDManagerPath(), createArgs, "no\n"); err != nil {
		return fmt.Errorf("创建虚拟手机失败: %w", err)
	}

	if err := emulator.ApplyAVDConfig(p, cfg); err != nil {
		return fmt.Errorf("写入模拟器性能优化参数失败: %w", err)
	}

	m.log("[5/5] 虚拟手机 %s 已创建并完成调优（%d核 / %dMB 内存 / %dGB 存储）",
		config.DefaultAVDName, cfg.CPUCores, cfg.RAMMB, cfg.StorageGB)
	return nil
}

func sdkProxyArgs(cfg config.Config) ([]string, error) {
	if !cfg.ProxyEnabled {
		return nil, nil
	}
	host, port, _, err := config.ParseProxy(cfg.ProxyAddress)
	if err != nil {
		return nil, err
	}
	return []string{"--proxy=http", "--proxy_host=" + host, "--proxy_port=" + port}, nil
}

func (m *Manager) runSDKCommand(ctx context.Context, p config.Paths, bin string, args []string, stdinText string) error {
	cmd := buildBatchAwareCmd(ctx, bin, args)
	cmd.Env = p.BuildEnv()
	proc.HideWindow(cmd)
	if stdinText != "" {
		cmd.Stdin = strings.NewReader(stdinText)
	}
	out, err := cmd.CombinedOutput()
	for _, line := range strings.Split(string(out), "\n") {
		line = strings.TrimSpace(line)
		if line != "" {
			m.log("  %s", line)
		}
	}
	return err
}

func (m *Manager) runSDKCommandWithProgress(ctx context.Context, p config.Paths, bin string, args []string, startPct, endPct int) error {
	cmd := buildBatchAwareCmd(ctx, bin, args)
	cmd.Env = p.BuildEnv()
	proc.HideWindow(cmd)
	cmd.Stdin = strings.NewReader(strings.Repeat("y\n", 10))

	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return err
	}
	stderr, err := cmd.StderrPipe()
	if err != nil {
		return err
	}
	if err := cmd.Start(); err != nil {
		return err
	}

	pctRegex := regexp.MustCompile(`(\d{1,3})%`)
	var wg sync.WaitGroup
	readStream := func(r io.Reader) {
		defer wg.Done()
		scanner := bufio.NewScanner(r)
		scanner.Split(scanLinesOrCR)
		for scanner.Scan() {
			line := strings.TrimSpace(scanner.Text())
			if line == "" {
				continue
			}
			if matches := pctRegex.FindStringSubmatch(line); len(matches) == 2 {
				var sub int
				fmt.Sscanf(matches[1], "%d", &sub)
				if sub > 100 {
					sub = 100
				}
				mapped := startPct + (endPct-startPct)*sub/100
				m.setProgress(true, mapped, "第 4/5 步：下载模拟器与 Play 镜像", line, "")
			} else {
				m.log("  %s", line)
			}
		}
	}

	wg.Add(2)
	go readStream(stdout)
	go readStream(stderr)
	wg.Wait()
	return cmd.Wait()
}

func buildBatchAwareCmd(ctx context.Context, bin string, args []string) *exec.Cmd {
	if runtime.GOOS == "windows" && strings.HasSuffix(strings.ToLower(bin), ".bat") {
		all := append([]string{"/C", bin}, args...)
		return exec.CommandContext(ctx, "cmd.exe", all...)
	}
	return exec.CommandContext(ctx, bin, args...)
}

func scanLinesOrCR(data []byte, atEOF bool) (advance int, token []byte, err error) {
	if atEOF && len(data) == 0 {
		return 0, nil, nil
	}
	for i, b := range data {
		if b == '\n' || b == '\r' {
			return i + 1, data[:i], nil
		}
	}
	if atEOF {
		return len(data), data, nil
	}
	return 0, nil, nil
}

func apiToAndroidVersion(api int) int {
	switch api {
	case 33:
		return 13
	case 34:
		return 14
	case 35:
		return 15
	default:
		return 14
	}
}
