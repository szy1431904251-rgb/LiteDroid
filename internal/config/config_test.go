package config

import (
	"path/filepath"
	"testing"
)

func TestPresetsAndDimensions(t *testing.T) {
	tmp := t.TempDir()
	mgr, err := NewManager(tmp)
	if err != nil {
		t.Fatalf("NewManager failed: %v", err)
	}

	def := mgr.Get()
	if def.PerformancePreset != "gaming" || def.CPUCores != 6 || def.RAMMB != 8192 {
		t.Fatalf("unexpected default gaming preset: %+v", def)
	}
	if def.Resolution != "1080p" || def.MaxFPS != 60 {
		t.Fatalf("unexpected default display settings: %+v", def)
	}

	cases := []struct {
		res, ori     string
		w, h, dpi    int
	}{
		{"1080p", "portrait", 1080, 1920, 420},
		{"1080p", "landscape", 1920, 1080, 320},
		{"720p", "portrait", 720, 1280, 320},
		{"720p", "landscape", 1280, 720, 240},
	}
	for _, tc := range cases {
		c := def
		c.Resolution = tc.res
		c.Orientation = tc.ori
		w, h, dpi := c.Dimensions()
		if w != tc.w || h != tc.h || dpi != tc.dpi {
			t.Errorf("%s/%s: got %dx%d@%d, want %dx%d@%d", tc.res, tc.ori, w, h, dpi, tc.w, tc.h, tc.dpi)
		}
	}

	// Verify ultra preset normalization and persistence
	def.PerformancePreset = "ultra"
	def.MaxFPS = 120
	if err := mgr.Save(def); err != nil {
		t.Fatalf("Save failed: %v", err)
	}

	mgr2, err := NewManager(tmp)
	if err != nil {
		t.Fatalf("reload NewManager failed: %v", err)
	}
	reloaded := mgr2.Get()
	if reloaded.CPUCores != 8 || reloaded.RAMMB != 12288 || reloaded.MaxFPS != 120 {
		t.Fatalf("reloaded config mismatch: %+v", reloaded)
	}
	if reloaded.SystemImagePackage() != "system-images;android-34;google_apis_playstore;x86_64" {
		t.Fatalf("unexpected system image package: %s", reloaded.SystemImagePackage())
	}
	if filepath.Dir(mgr2.Paths().ConfigFile) != mgr2.Paths().DataDir {
		t.Fatalf("config file not inside portable data dir")
	}
}

func TestParseProxy(t *testing.T) {
	host, port, full, err := ParseProxy("127.0.0.1:7890")
	if err != nil || host != "127.0.0.1" || port != "7890" || full != "http://127.0.0.1:7890" {
		t.Fatalf("unexpected ParseProxy result: %s %s %s %v", host, port, full, err)
	}

	if _, _, _, err := ParseProxy("invalid-no-port"); err == nil {
		t.Fatalf("expected error for proxy without port")
	}
}
