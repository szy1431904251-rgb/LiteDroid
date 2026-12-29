//go:build windows

package proc

import (
	"os/exec"
	"syscall"
)

// HideWindow prevents console flashing when launching helper commands on Windows.
func HideWindow(cmd *exec.Cmd) {
	if cmd.SysProcAttr == nil {
		cmd.SysProcAttr = &syscall.SysProcAttr{}
	}
	cmd.SysProcAttr.HideWindow = true
}
