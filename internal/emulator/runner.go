package emulator

import (
	"bufio"
	"context"
	"fmt"
	"io"
	"os"
	"os/exec"
	"runtime"
	"strings"
	"sync"
	"time"

	"android-emulator-launcher/internal/config"
	"android-emulator-launcher/internal/proc"
)

// RunState describes the emulator lifecycle.
type RunState string

const (
	StateStopped  RunState = "stopped"
	StateStarting RunState = "starting"
	StateRunning  RunState = "running"
	StateStopping RunState = "stopping"
)

// LaunchOptions controls optional recovery modes when booting the emulator.
type LaunchOptions struct {
	ColdBoot bool `json:"coldBoot"`
	WipeData bool `json:"wipeData"`
}

// Runner manages starting, stopping, APK installation, and driver setup for the AVD.
type Runner struct {
	cfgMgr *config.Manager
	logFn  func(string)

	mu        sync.Mutex
	state     RunState
	cmd       *exec.Cmd
	lastError string
	onChange  func(RunState)
}

func NewRunner(cfgMgr *config.Manager, logFn func(string), onChange func(RunState)) *Runner {
	return &Runner{
		cfgMgr:   cfgMgr,
		logFn:    logFn,
		state:    StateStopped,
		onChange: onChange,
	}
}

func (r *Runner) State() (RunState, string) {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.state, r.lastError
}

func (r *Runner) setState(st RunState, errMsg string) {
	r.mu.Lock()
	r.state = st
	r.lastError = errMsg
	r.mu.Unlock()
	if r.onChange != nil {
		r.onChange(st)
	}
}

func (r *Runner) log(format string, args ...any) {
	if r.logFn != nil {
		r.logFn(fmt.Sprintf(format, args...))
	}
}

// Start applies the latest user config to config.ini and boots the emulator.
func (r *Runner) Start(opts LaunchOptions) error {
	r.mu.Lock()
	if r.state == StateRunning || r.state == StateStarting {
		r.mu.Unlock()
		return fmt.Errorf("模拟器已经在运行中了")
	}
	r.state = StateStarting
	r.lastError = ""
	r.mu.Unlock()
	if r.onChange != nil {
		r.onChange(StateStarting)
	}

	cfg := r.cfgMgr.Get()
	p := r.cfgMgr.Paths()

	if _, err := os.Stat(p.EmulatorPath()); err != nil {
		r.setState(StateStopped, "未找到模拟器程序，请先执行「一键安装环境」")
		return fmt.Errorf("未找到模拟器程序，请先执行「一键安装环境」")
	}

	if err := ApplyAVDConfig(p, cfg); err != nil {
		r.setState(StateStopped, err.Error())
		return err
	}

	args := []string{
		"-avd", config.DefaultAVDName,
		"-gpu", cfg.GPUMode,
		"-no-boot-anim",
		"-netdelay", "none",
		"-netspeed", "full",
	}

	if cfg.ProxyEnabled {
		_, _, fullURL, err := config.ParseProxy(cfg.ProxyAddress)
		if err != nil {
			r.setState(StateStopped, err.Error())
			return err
		}
		args = append(args, "-http-proxy", fullURL)
		r.log("[启动] 已启用代理转发: %s", fullURL)
	}

	w, h, _ := cfg.Dimensions()
	if opts.WipeData {
		args = append(args, "-wipe-data", "-no-snapshot-load")
		r.log("[启动] 正在以「恢复出厂设置」模式重新初始化手机...")
	} else if opts.ColdBoot {
		args = append(args, "-no-snapshot-load")
		r.log("[启动] 正在以「冷启动修复」模式开机（%dx%d @ %d FPS）...", w, h, cfg.MaxFPS)
	} else {
		r.log("[启动] 正在启动 Google Play 模拟器（%dx%d @ %d FPS | 显卡: %s | %d核 / %dMB）...", w, h, cfg.MaxFPS, cfg.GPUMode, cfg.CPUCores, cfg.RAMMB)
	}

	cmd := exec.Command(p.EmulatorPath(), args...)
	cmd.Env = p.BuildEnv()
	proc.HideWindow(cmd)

	stdout, _ := cmd.StdoutPipe()
	stderr, _ := cmd.StderrPipe()

	if err := cmd.Start(); err != nil {
		r.setState(StateStopped, fmt.Sprintf("启动模拟器进程失败: %v", err))
		return err
	}

	r.mu.Lock()
	r.cmd = cmd
	r.mu.Unlock()

	stream := func(rd io.Reader) {
		if rd == nil {
			return
		}
		sc := bufio.NewScanner(rd)
		for sc.Scan() {
			line := strings.TrimSpace(sc.Text())
			if line != "" {
				r.log("  [QEMU] %s", line)
			}
		}
	}
	go stream(stdout)
	go stream(stderr)

	// Sync Android peak/min refresh rate cap once ADB comes online
	go r.syncRefreshRateAsync(p, cfg.MaxFPS)

	// Transition to running shortly if process stays alive
	go func() {
		time.Sleep(2500 * time.Millisecond)
		r.mu.Lock()
		if r.state == StateStarting && r.cmd == cmd {
			r.state = StateRunning
			r.mu.Unlock()
			if r.onChange != nil {
				r.onChange(StateRunning)
			}
			return
		}
		r.mu.Unlock()
	}()

	// Monitor exit
	go func() {
		err := cmd.Wait()
		r.mu.Lock()
		wasStopping := r.state == StateStopping
		r.cmd = nil
		r.mu.Unlock()

		if err != nil && !wasStopping {
			msg := fmt.Sprintf("模拟器已退出（提示: %v）。若刚启动就闪退，建议尝试切到「兼容模式」显卡或点击「冷启动修复」。", err)
			r.log("[退出] %s", msg)
			r.setState(StateStopped, msg)
		} else {
			r.log("[退出] 模拟器已安全关闭")
			r.setState(StateStopped, "")
		}
	}()

	return nil
}

// Stop gracefully saves Quick Boot snapshot via adb emu kill before falling back to kill.
func (r *Runner) Stop() error {
	r.mu.Lock()
	cmd := r.cmd
	if r.state == StateStopped || cmd == nil {
		r.state = StateStopped
		r.mu.Unlock()
		return nil
	}
	r.state = StateStopping
	r.mu.Unlock()
	if r.onChange != nil {
		r.onChange(StateStopping)
	}

	p := r.cfgMgr.Paths()
	r.log("[关闭] 正在通知模拟器保存快照并关机...")

	// Try graceful shutdown via adb first
	ctx, cancel := context.WithTimeout(context.Background(), 6*time.Second)
	defer cancel()
	adbCmd := exec.CommandContext(ctx, p.ADBPath(), "emu", "kill")
	adbCmd.Env = p.BuildEnv()
	proc.HideWindow(adbCmd)
	_ = adbCmd.Run()

	// Wait briefly for graceful exit, then force terminate if needed
	deadline := time.Now().Add(6 * time.Second)
	for time.Now().Before(deadline) {
		st, _ := r.State()
		if st == StateStopped {
			return nil
		}
		time.Sleep(300 * time.Millisecond)
	}

	if cmd.Process != nil {
		r.log("[关闭] 等待超时，正在结束模拟器进程...")
		_ = cmd.Process.Kill()
	}
	return nil
}

// InstallAPK installs a local .apk file into the running emulator via adb.
func (r *Runner) InstallAPK(ctx context.Context, apkPath string) (string, error) {
	st, _ := r.State()
	if st != StateRunning && st != StateStarting {
		return "", fmt.Errorf("请先点击「启动模拟器」，等手机进入桌面后再安装 APK")
	}

	p := r.cfgMgr.Paths()
	r.log("[装软件] 正在安装 APK: %s", apkPath)

	cmd := exec.CommandContext(ctx, p.ADBPath(), "install", "-r", apkPath)
	cmd.Env = p.BuildEnv()
	proc.HideWindow(cmd)
	out, err := cmd.CombinedOutput()
	text := strings.TrimSpace(string(out))
	if text != "" {
		r.log("  [ADB] %s", text)
	}

	if err != nil {
		return text, fmt.Errorf("%s", explainADBError(text, err))
	}
	if strings.Contains(text, "Success") {
		r.log("[装软件] 安装成功！请到模拟器桌面查看新应用")
		return "安装成功！请回到模拟器桌面查看新应用", nil
	}
	return text, nil
}

// InstallAEHD triggers the official Google AEHD silent installer with UAC elevation on Windows.
func (r *Runner) InstallAEHD() error {
	if runtime.GOOS != "windows" {
		return fmt.Errorf("仅 Windows 系统需要安装 AEHD 驱动")
	}
	p := r.cfgMgr.Paths()
	bat := p.AEHDInstallerPath()
	if _, err := os.Stat(bat); err != nil {
		return fmt.Errorf("未找到 AEHD 驱动包，请先完成「一键安装环境」")
	}
	r.log("[驱动] 正在请求管理员权限安装 Google AEHD 硬件加速驱动...")
	cmd := exec.Command("powershell", "-NoProfile", "-Command",
		fmt.Sprintf(`Start-Process -FilePath "cmd.exe" -ArgumentList '/c "%s"' -Verb RunAs -Wait`, bat))
	proc.HideWindow(cmd)
	if err := cmd.Run(); err != nil {
		return fmt.Errorf("驱动安装未完成（可能取消了管理员授权，或电脑已启用 Hyper-V/WHPX）: %w", err)
	}
	r.log("[驱动] AEHD 加速驱动安装流程已执行完毕")
	return nil
}

func explainADBError(output string, err error) string {
	lower := strings.ToLower(output)
	switch {
	case strings.Contains(lower, "no devices") || strings.Contains(lower, "device offline"):
		return "模拟器还在开机中，请等安卓桌面完全显示后再点安装"
	case strings.Contains(lower, "install_failed_no_matching_abis"):
		return "该 APK 架构不兼容，请尽量下载 arm64-v8a / 通用版本，或直接在 Google Play 商店内安装"
	case strings.Contains(lower, "install_failed_version_downgrade"):
		return "模拟器里已安装更新版本的该应用，请先在模拟器内卸载旧版"
	case strings.Contains(lower, "install_failed_insufficient_storage"):
		return "模拟器存储空间不足，可在设置中调大存储空间后重试"
	default:
		if output != "" {
			return "安装失败：" + output
		}
		return fmt.Sprintf("安装失败：%v", err)
	}
}

// syncRefreshRateAsync waits for the emulator to finish booting and sets Android's peak_refresh_rate
// so games and system animations respect the user's configured FPS cap.
func (r *Runner) syncRefreshRateAsync(p config.Paths, maxFPS int) {
	ctx, cancel := context.WithTimeout(context.Background(), 90*time.Second)
	defer cancel()

	waitCmd := exec.CommandContext(ctx, p.ADBPath(), "wait-for-device")
	waitCmd.Env = p.BuildEnv()
	proc.HideWindow(waitCmd)
	if err := waitCmd.Run(); err != nil {
		return
	}

	// Give sys.boot_completed a moment before updating settings
	for i := 0; i < 20; i++ {
		if ctx.Err() != nil {
			return
		}
		check := exec.CommandContext(ctx, p.ADBPath(), "shell", "getprop", "sys.boot_completed")
		check.Env = p.BuildEnv()
		proc.HideWindow(check)
		out, err := check.Output()
		if err == nil && strings.TrimSpace(string(out)) == "1" {
			break
		}
		time.Sleep(2 * time.Second)
	}

	fpsStr := fmt.Sprintf("%.1f", float64(maxFPS))
	for _, key := range []string{"peak_refresh_rate", "min_refresh_rate"} {
		setCmd := exec.CommandContext(ctx, p.ADBPath(), "shell", "settings", "put", "system", key, fpsStr)
		setCmd.Env = p.BuildEnv()
		proc.HideWindow(setCmd)
		_ = setCmd.Run()
	}
	r.log("[画面] 已同步帧率上限至 %d FPS", maxFPS)
}
