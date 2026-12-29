package config

import (
	"encoding/json"
	"fmt"
	"net/url"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
)

const (
	DefaultAVDName = "PlayPhone"
	DataDirName    = "AndroidEmulatorData"
)

// Config holds user-facing launcher preferences saved next to the executable.
type Config struct {
	// Android API level to install (34 = Android 14, 33 = Android 13)
	APILevel int `json:"apiLevel"`

	// Performance profile tuned for 32GB AMD hosts (5900X+7800XT / AI Max 392+):
	// "quiet" (4c/6G), "gaming" (6c/8G), "ultra" (8c/12G), "custom"
	PerformancePreset string `json:"performancePreset"`
	CPUCores          int    `json:"cpuCores"`
	RAMMB             int    `json:"ramMB"`
	StorageGB         int    `json:"storageGB"`

	// Resolution: "1080p" or "720p"
	Resolution string `json:"resolution"`
	// Orientation: "portrait" (竖屏) or "landscape" (横屏)
	Orientation string `json:"orientation"`
	// MaxFPS: 30, 60, 90, 120
	MaxFPS int `json:"maxFps"`

	// GPU rendering mode: "host" (recommended for RX 7800 XT / AI Max 392+),
	// "angle_indirect" (AMD compatibility fallback), "swiftshader_indirect" (software)
	GPUMode string `json:"gpuMode"`

	// Proxy settings shared by both SDK download and emulator runtime
	ProxyEnabled bool   `json:"proxyEnabled"`
	ProxyAddress string `json:"proxyAddress"` // e.g. "127.0.0.1:7890"
}

// Paths holds all portable directories located under <exeDir>/AndroidEmulatorData.
type Paths struct {
	BaseDir     string
	DataDir     string
	ConfigFile  string
	JDKDir      string
	SDKDir      string
	AVDHome     string
	TempDir     string
	EdgeProfile string
}

// Manager provides thread-safe access to Config and Paths.
type Manager struct {
	mu    sync.RWMutex
	cfg   Config
	paths Paths
}

// DefaultConfig returns defaults tuned for 32GB AMD machines (5900X+7800XT / AI Max 392+).
func DefaultConfig() Config {
	return Config{
		APILevel:          34,
		PerformancePreset: "gaming",
		CPUCores:          6,
		RAMMB:             8192,
		StorageGB:         32,
		Resolution:        "1080p",
		Orientation:       "portrait",
		MaxFPS:            60,
		GPUMode:           "host",
		ProxyEnabled:      false,
		ProxyAddress:      "127.0.0.1:7890",
	}
}

// ResolveBaseDir determines the portable root directory next to the running binary.
func ResolveBaseDir() (string, error) {
	if custom := os.Getenv("ANDROID_LAUNCHER_HOME"); custom != "" {
		return filepath.Abs(custom)
	}
	exe, err := os.Executable()
	if err != nil {
		return os.Getwd()
	}
	dir := filepath.Dir(exe)
	if strings.Contains(strings.ToLower(dir), "go-build") {
		return os.Getwd()
	}
	return dir, nil
}

// NewManager initializes portable paths and loads or creates config.json.
func NewManager(baseDir string) (*Manager, error) {
	dataDir := filepath.Join(baseDir, DataDirName)
	paths := Paths{
		BaseDir:     baseDir,
		DataDir:     dataDir,
		ConfigFile:  filepath.Join(dataDir, "config.json"),
		JDKDir:      filepath.Join(dataDir, "jdk"),
		SDKDir:      filepath.Join(dataDir, "sdk"),
		AVDHome:     filepath.Join(dataDir, "avd"),
		TempDir:     filepath.Join(dataDir, "tmp"),
		EdgeProfile: filepath.Join(dataDir, "edge-profile"),
	}

	if err := os.MkdirAll(dataDir, 0o755); err != nil {
		return nil, fmt.Errorf("创建数据目录失败: %w", err)
	}

	m := &Manager{
		cfg:   DefaultConfig(),
		paths: paths,
	}

	if data, err := os.ReadFile(paths.ConfigFile); err == nil {
		var loaded Config
		if err := json.Unmarshal(data, &loaded); err == nil {
			m.cfg = normalizeConfig(loaded)
		}
	} else {
		_ = m.Save(m.cfg)
	}

	return m, nil
}

func normalizeConfig(c Config) Config {
	def := DefaultConfig()
	if c.APILevel != 33 && c.APILevel != 34 && c.APILevel != 35 {
		c.APILevel = def.APILevel
	}
	switch c.PerformancePreset {
	case "quiet":
		c.CPUCores = 4
		c.RAMMB = 6144
	case "gaming":
		c.CPUCores = 6
		c.RAMMB = 8192
	case "ultra":
		c.CPUCores = 8
		c.RAMMB = 12288
	case "custom":
		if c.CPUCores < 2 || c.CPUCores > 16 {
			c.CPUCores = def.CPUCores
		}
		if c.RAMMB < 2048 || c.RAMMB > 16384 {
			c.RAMMB = def.RAMMB
		}
	default:
		c.PerformancePreset = def.PerformancePreset
		c.CPUCores = def.CPUCores
		c.RAMMB = def.RAMMB
	}
	if c.StorageGB < 16 || c.StorageGB > 128 {
		c.StorageGB = def.StorageGB
	}
	if c.Resolution != "1080p" && c.Resolution != "720p" {
		c.Resolution = def.Resolution
	}
	if c.Orientation != "portrait" && c.Orientation != "landscape" {
		c.Orientation = def.Orientation
	}
	switch c.MaxFPS {
	case 30, 60, 90, 120:
	default:
		c.MaxFPS = def.MaxFPS
	}
	if c.GPUMode != "host" && c.GPUMode != "angle_indirect" && c.GPUMode != "swiftshader_indirect" {
		c.GPUMode = def.GPUMode
	}
	c.ProxyAddress = strings.TrimSpace(c.ProxyAddress)
	if c.ProxyAddress == "" {
		c.ProxyAddress = def.ProxyAddress
	}
	return c
}

// Get returns a copy of the current configuration.
func (m *Manager) Get() Config {
	m.mu.RLock()
	defer m.mu.RUnlock()
	return m.cfg
}

// Save normalizes and persists the configuration to disk.
func (m *Manager) Save(c Config) error {
	c = normalizeConfig(c)
	m.mu.Lock()
	m.cfg = c
	m.mu.Unlock()

	data, err := json.MarshalIndent(c, "", "  ")
	if err != nil {
		return err
	}
	return os.WriteFile(m.paths.ConfigFile, data, 0o644)
}

// Paths returns the portable directory layout.
func (m *Manager) Paths() Paths {
	return m.paths
}

// SystemImagePackage returns the sdkmanager package ID for the configured Google Play image.
func (c Config) SystemImagePackage() string {
	return fmt.Sprintf("system-images;android-%d;google_apis_playstore;x86_64", c.APILevel)
}

// Dimensions returns LCD width, height, and DPI for the configured 1080p/720p resolution & orientation.
func (c Config) Dimensions() (width, height, dpi int) {
	if c.Resolution == "720p" {
		if c.Orientation == "landscape" {
			return 1280, 720, 240
		}
		return 720, 1280, 320
	}
	// Default: 1080p
	if c.Orientation == "landscape" {
		return 1920, 1080, 320
	}
	return 1080, 1920, 420
}

// ParseProxy extracts host, port, and full http URL from ProxyAddress.
func ParseProxy(raw string) (host string, port string, fullURL string, err error) {
	s := strings.TrimSpace(raw)
	if s == "" {
		return "", "", "", fmt.Errorf("代理地址不能为空")
	}
	if !strings.Contains(s, "://") {
		s = "http://" + s
	}
	u, err := url.Parse(s)
	if err != nil {
		return "", "", "", fmt.Errorf("代理地址格式不正确，请填写如 127.0.0.1:7890")
	}
	host = u.Hostname()
	port = u.Port()
	if host == "" || port == "" {
		return "", "", "", fmt.Errorf("代理地址需要包含 IP 和端口，例如 127.0.0.1:7890")
	}
	return host, port, fmt.Sprintf("http://%s:%s", host, port), nil
}

// JavaHome locates the bundled portable JDK directory.
func (p Paths) JavaHome() string {
	entries, err := os.ReadDir(p.JDKDir)
	if err == nil {
		for _, e := range entries {
			if e.IsDir() {
				candidate := filepath.Join(p.JDKDir, e.Name())
				if fileExists(filepath.Join(candidate, "bin", javaExeName())) {
					return candidate
				}
			}
		}
	}
	if fileExists(filepath.Join(p.JDKDir, "bin", javaExeName())) {
		return p.JDKDir
	}
	return ""
}

func javaExeName() string {
	if runtime.GOOS == "windows" {
		return "java.exe"
	}
	return "java"
}

func (p Paths) SDKManagerPath() string {
	name := "sdkmanager"
	if runtime.GOOS == "windows" {
		name = "sdkmanager.bat"
	}
	return filepath.Join(p.SDKDir, "cmdline-tools", "latest", "bin", name)
}

func (p Paths) AVDManagerPath() string {
	name := "avdmanager"
	if runtime.GOOS == "windows" {
		name = "avdmanager.bat"
	}
	return filepath.Join(p.SDKDir, "cmdline-tools", "latest", "bin", name)
}

func (p Paths) EmulatorPath() string {
	name := "emulator"
	if runtime.GOOS == "windows" {
		name = "emulator.exe"
	}
	return filepath.Join(p.SDKDir, "emulator", name)
}

func (p Paths) EmulatorCheckPath() string {
	name := "emulator-check"
	if runtime.GOOS == "windows" {
		name = "emulator-check.exe"
	}
	return filepath.Join(p.SDKDir, "emulator", name)
}

func (p Paths) ADBPath() string {
	name := "adb"
	if runtime.GOOS == "windows" {
		name = "adb.exe"
	}
	return filepath.Join(p.SDKDir, "platform-tools", name)
}

func (p Paths) SystemImageDir(apiLevel int) string {
	return filepath.Join(p.SDKDir, "system-images", fmt.Sprintf("android-%d", apiLevel), "google_apis_playstore", "x86_64")
}

func (p Paths) AVDDir() string {
	return filepath.Join(p.AVDHome, DefaultAVDName+".avd")
}

func (p Paths) AVDConfigINI() string {
	return filepath.Join(p.AVDDir(), "config.ini")
}

func (p Paths) AEHDInstallerPath() string {
	return filepath.Join(p.SDKDir, "extras", "google", "Android_Emulator_Hypervisor_Driver", "silent_install.bat")
}

// BuildEnv returns process environment variables isolated to the portable SDK & AVD directories.
func (p Paths) BuildEnv() []string {
	env := os.Environ()
	javaHome := p.JavaHome()

	overrides := map[string]string{
		"ANDROID_SDK_ROOT": p.SDKDir,
		"ANDROID_HOME":     p.SDKDir,
		"ANDROID_AVD_HOME": p.AVDHome,
	}
	if javaHome != "" {
		overrides["JAVA_HOME"] = javaHome
	}

	result := make([]string, 0, len(env)+len(overrides))
	for _, kv := range env {
		idx := strings.IndexByte(kv, '=')
		if idx <= 0 {
			continue
		}
		k := kv[:idx]
		upper := strings.ToUpper(k)
		if _, replaced := overrides[upper]; replaced {
			continue
		}
		if upper == "PATH" && javaHome != "" {
			sep := string(os.PathListSeparator)
			javaBin := filepath.Join(javaHome, "bin")
			ptBin := filepath.Join(p.SDKDir, "platform-tools")
			kv = k + "=" + javaBin + sep + ptBin + sep + kv[idx+1:]
		}
		result = append(result, kv)
	}
	for k, v := range overrides {
		result = append(result, k+"="+v)
	}
	return result
}

func fileExists(path string) bool {
	info, err := os.Stat(path)
	return err == nil && !info.IsDir()
}
