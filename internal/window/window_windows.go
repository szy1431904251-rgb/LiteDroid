//go:build windows

package window

import (
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"syscall"
)

// OpenAppWindow launches a chromeless native-looking app window using Windows built-in
// Microsoft Edge (or Chrome fallback) in --app mode, returning the child process if tracked.
func OpenAppWindow(url, profileDir string) (*exec.Cmd, error) {
	if absDir, err := filepath.Abs(profileDir); err == nil {
		profileDir = filepath.Clean(absDir)
	}
	_ = os.MkdirAll(profileDir, 0o755)

	candidates := []string{
		filepath.Join(os.Getenv("ProgramFiles(x86)"), "Microsoft", "Edge", "Application", "msedge.exe"),
		filepath.Join(os.Getenv("ProgramFiles"), "Microsoft", "Edge", "Application", "msedge.exe"),
		filepath.Join(os.Getenv("LocalAppData"), "Microsoft", "Edge", "Application", "msedge.exe"),
		filepath.Join(os.Getenv("ProgramFiles"), "Google", "Chrome", "Application", "chrome.exe"),
		filepath.Join(os.Getenv("ProgramFiles(x86)"), "Google", "Chrome", "Application", "chrome.exe"),
	}

	for _, exe := range candidates {
		if exe == "" {
			continue
		}
		if info, err := os.Stat(exe); err == nil && !info.IsDir() {
			cmd := exec.Command(
				exe,
				"--app="+url,
				"--new-window",
				"--window-size=1020,740",
				"--user-data-dir="+profileDir,
				"--no-first-run",
				"--no-default-browser-check",
				"--disable-extensions",
				"--no-proxy-server",
				"--disable-background-mode",
				"--disable-background-timer-throttling",
				"--disable-renderer-backgrounding",
				"--disable-features=msEdgeStartupBoost,msEdgeSleepingTabs",
			)
			if err := cmd.Start(); err == nil {
				return cmd, nil
			}
		}
	}

	// Fallback: open in user's default browser
	cmd := exec.Command("rundll32", "url.dll,FileProtocolHandler", url)
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	if err := cmd.Start(); err != nil {
		return nil, fmt.Errorf("无法打开启动器窗口: %w", err)
	}
	return nil, nil
}

// OpenFolder opens a directory in Windows File Explorer.
func OpenFolder(dir string) error {
	_ = os.MkdirAll(dir, 0o755)
	cmd := exec.Command("explorer.exe", dir)
	return cmd.Start()
}
