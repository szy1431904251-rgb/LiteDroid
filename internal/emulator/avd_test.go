package emulator

import (
	"os"
	"path/filepath"
	"strings"
	"testing"

	"android-emulator-launcher/internal/config"
)

func TestApplyAVDConfig(t *testing.T) {
	tmp := t.TempDir()
	mgr, err := config.NewManager(tmp)
	if err != nil {
		t.Fatalf("NewManager failed: %v", err)
	}

	iniPath := mgr.Paths().AVDConfigINI()
	if err := os.MkdirAll(filepath.Dir(iniPath), 0o755); err != nil {
		t.Fatalf("mkdir failed: %v", err)
	}
	initial := "AvdId=PlayPhone\nimage.sysdir.1=system-images\\android-34\\google_apis_playstore\\x86_64\\\n"
	if err := os.WriteFile(iniPath, []byte(initial), 0o644); err != nil {
		t.Fatalf("write initial ini failed: %v", err)
	}

	cfg := mgr.Get()
	cfg.Resolution = "720p"
	cfg.Orientation = "landscape"
	cfg.MaxFPS = 90
	cfg.PerformancePreset = "ultra"
	if err := mgr.Save(cfg); err != nil {
		t.Fatalf("save config failed: %v", err)
	}

	if err := ApplyAVDConfig(mgr.Paths(), mgr.Get()); err != nil {
		t.Fatalf("ApplyAVDConfig failed: %v", err)
	}

	raw, err := os.ReadFile(iniPath)
	if err != nil {
		t.Fatalf("read ini failed: %v", err)
	}
	text := string(raw)
	expected := []string{
		"AvdId=PlayPhone",
		"hw.cpu.ncore=8",
		"hw.ramSize=12288M",
		"hw.lcd.width=1280",
		"hw.lcd.height=720",
		"hw.lcd.vsync=90",
		"PlayStore.enabled=true",
	}
	for _, want := range expected {
		if !strings.Contains(text, want) {
			t.Errorf("expected %q in config.ini, got:\n%s", want, text)
		}
	}
}
