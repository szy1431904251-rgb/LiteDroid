//go:build !windows

package window

import (
	"fmt"
	"os/exec"
)

// OpenAppWindow prints the local URL on non-Windows environments (used for development/testing).
func OpenAppWindow(url, profileDir string) (*exec.Cmd, error) {
	fmt.Printf("Launcher UI available at %s\n", url)
	return nil, nil
}

// OpenFolder is a best-effort helper on non-Windows platforms.
func OpenFolder(dir string) error {
	return exec.Command("xdg-open", dir).Start()
}
