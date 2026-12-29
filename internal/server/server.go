package server

import (
	"embed"
	"encoding/json"
	"fmt"
	"io"
	"io/fs"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"android-emulator-launcher/internal/config"
	"android-emulator-launcher/internal/emulator"
	"android-emulator-launcher/internal/env"
	"android-emulator-launcher/internal/installer"
	"android-emulator-launcher/internal/window"
)

//go:embed ui/*
var uiFS embed.FS

// LogBuffer keeps a bounded ring of recent Chinese log lines for the UI.
type LogBuffer struct {
	mu    sync.Mutex
	lines []string
	max   int
}

func NewLogBuffer(max int) *LogBuffer {
	return &LogBuffer{max: max}
}

func (b *LogBuffer) Add(line string) string {
	stamped := fmt.Sprintf("[%s] %s", time.Now().Format("15:04:05"), line)
	b.mu.Lock()
	b.lines = append(b.lines, stamped)
	if len(b.lines) > b.max {
		b.lines = b.lines[len(b.lines)-b.max:]
	}
	b.mu.Unlock()
	return stamped
}

func (b *LogBuffer) Lines() []string {
	b.mu.Lock()
	defer b.mu.Unlock()
	out := make([]string, len(b.lines))
	copy(out, b.lines)
	return out
}

// AppServer exposes the local JSON API + embedded WinUI 3 frontend.
type AppServer struct {
	cfgMgr    *config.Manager
	installer *installer.Manager
	runner    *emulator.Runner
	logs      *LogBuffer
	lifecycle *Lifecycle
	onClose   func()
}

func New(cfgMgr *config.Manager, onClose func()) *AppServer {
	logs := NewLogBuffer(400)
	s := &AppServer{
		cfgMgr:    cfgMgr,
		logs:      logs,
		lifecycle: NewLifecycle(90*time.Second, 8*time.Second, onClose),
		onClose:   onClose,
	}
	logFn := func(line string) {
		logs.Add(line)
	}
	s.installer = installer.NewManager(cfgMgr, logFn, nil)
	s.runner = emulator.NewRunner(cfgMgr, logFn, nil)
	logs.Add("启动器已就绪，数据目录：" + cfgMgr.Paths().DataDir)
	return s
}

func (s *AppServer) MarkBrowserExited() {
	s.lifecycle.MarkBrowserExited()
}

func (s *AppServer) Stop() {
	s.lifecycle.Stop()
}

func (s *AppServer) Runner() *emulator.Runner {
	return s.runner
}

func (s *AppServer) Handler() http.Handler {
	mux := http.NewServeMux()

	mux.HandleFunc("/api/events", s.handleEvents)
	mux.HandleFunc("/api/state", s.handleState)
	mux.HandleFunc("/api/config", s.handleConfig)
	mux.HandleFunc("/api/proxy/test", s.handleProxyTest)
	mux.HandleFunc("/api/install/start", s.handleInstallStart)
	mux.HandleFunc("/api/install/cancel", s.handleInstallCancel)
	mux.HandleFunc("/api/emulator/start", s.handleEmulatorStart)
	mux.HandleFunc("/api/emulator/stop", s.handleEmulatorStop)
	mux.HandleFunc("/api/emulator/apk", s.handleInstallAPK)
	mux.HandleFunc("/api/emulator/aehd", s.handleInstallAEHD)
	mux.HandleFunc("/api/folder/open", s.handleOpenFolder)
	mux.HandleFunc("/api/logs", s.handleLogs)
	mux.HandleFunc("/api/shutdown", s.handleShutdown)

	sub, _ := fs.Sub(uiFS, "ui")
	mux.Handle("/", http.FileServer(http.FS(sub)))
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/api/shutdown" && r.URL.Path != "/api/events" {
			s.lifecycle.TouchActivity()
		}
		mux.ServeHTTP(w, r)
	})
}

func (s *AppServer) handleEvents(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Content-Type", "text/event-stream")
	w.Header().Set("Cache-Control", "no-cache")
	w.Header().Set("Connection", "keep-alive")

	flusher, ok := w.(http.Flusher)

	s.lifecycle.StreamOpened()
	defer s.lifecycle.StreamClosed()

	if _, err := io.WriteString(w, ": connected\n\n"); err != nil {
		return
	}
	if ok {
		flusher.Flush()
	}

	ticker := time.NewTicker(15 * time.Second)
	defer ticker.Stop()

	for {
		select {
		case <-r.Context().Done():
			return
		case <-s.lifecycle.ShutdownCh():
			return
		case <-ticker.C:
			if _, err := io.WriteString(w, ": ping\n\n"); err != nil {
				return
			}
			if ok {
				flusher.Flush()
			}
		}
	}
}

func (s *AppServer) handleState(w http.ResponseWriter, r *http.Request) {
	runState, lastErr := s.runner.State()
	resp := map[string]any{
		"env":       env.Check(s.cfgMgr),
		"config":    s.cfgMgr.Get(),
		"install":   s.installer.Progress(),
		"runState":  runState,
		"lastError": lastErr,
	}
	writeJSON(w, http.StatusOK, resp)
}

func (s *AppServer) handleConfig(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodGet {
		writeJSON(w, http.StatusOK, s.cfgMgr.Get())
		return
	}
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	var incoming config.Config
	if err := json.NewDecoder(r.Body).Decode(&incoming); err != nil {
		writeError(w, http.StatusBadRequest, "配置格式无效: "+err.Error())
		return
	}
	if err := s.cfgMgr.Save(incoming); err != nil {
		writeError(w, http.StatusInternalServerError, "保存配置失败: "+err.Error())
		return
	}
	saved := s.cfgMgr.Get()
	// Also sync config.ini immediately if AVD already exists
	if _, err := os.Stat(s.cfgMgr.Paths().AVDConfigINI()); err == nil {
		_ = emulator.ApplyAVDConfig(s.cfgMgr.Paths(), saved)
	}
	wDim, hDim, _ := saved.Dimensions()
	s.logs.Add(fmt.Sprintf("已保存配置：%d核/%dMB | %dx%d @ %d FPS | 显卡:%s",
		saved.CPUCores, saved.RAMMB, wDim, hDim, saved.MaxFPS, saved.GPUMode))
	writeJSON(w, http.StatusOK, saved)
}

func (s *AppServer) handleProxyTest(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	var body struct {
		Address string `json:"address"`
	}
	_ = json.NewDecoder(r.Body).Decode(&body)
	if strings.TrimSpace(body.Address) == "" {
		body.Address = s.cfgMgr.Get().ProxyAddress
	}
	res := env.TestProxy(r.Context(), body.Address)
	writeJSON(w, http.StatusOK, res)
}

func (s *AppServer) handleInstallStart(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if err := s.installer.Start(); err != nil {
		writeError(w, http.StatusConflict, err.Error())
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (s *AppServer) handleInstallCancel(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	s.installer.Cancel()
	s.logs.Add("用户取消了安装任务")
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (s *AppServer) handleEmulatorStart(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	var opts emulator.LaunchOptions
	_ = json.NewDecoder(r.Body).Decode(&opts)
	if err := s.runner.Start(opts); err != nil {
		writeError(w, http.StatusBadRequest, err.Error())
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (s *AppServer) handleEmulatorStop(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if err := s.runner.Stop(); err != nil {
		writeError(w, http.StatusInternalServerError, err.Error())
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (s *AppServer) handleInstallAPK(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if err := r.ParseMultipartForm(64 << 20); err != nil {
		writeError(w, http.StatusBadRequest, "读取 APK 文件失败: "+err.Error())
		return
	}
	file, header, err := r.FormFile("apk")
	if err != nil {
		writeError(w, http.StatusBadRequest, "请选择有效的 .apk 文件")
		return
	}
	defer file.Close()

	if !strings.HasSuffix(strings.ToLower(header.Filename), ".apk") {
		writeError(w, http.StatusBadRequest, "仅支持安装 .apk 格式的安装包")
		return
	}

	tmpDir := s.cfgMgr.Paths().TempDir
	_ = os.MkdirAll(tmpDir, 0o755)
	dstPath := filepath.Join(tmpDir, fmt.Sprintf("upload_%d.apk", time.Now().UnixNano()))
	out, err := os.Create(dstPath)
	if err != nil {
		writeError(w, http.StatusInternalServerError, "创建临时文件失败")
		return
	}
	_, copyErr := io.Copy(out, file)
	_ = out.Close()
	defer os.Remove(dstPath)
	if copyErr != nil {
		writeError(w, http.StatusInternalServerError, "保存临时 APK 失败")
		return
	}

	msg, err := s.runner.InstallAPK(r.Context(), dstPath)
	if err != nil {
		writeError(w, http.StatusBadRequest, err.Error())
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "message": msg})
}

func (s *AppServer) handleInstallAEHD(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if err := s.runner.InstallAEHD(); err != nil {
		writeError(w, http.StatusBadRequest, err.Error())
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "message": "AEHD 驱动安装流程已完成"})
}

func (s *AppServer) handleOpenFolder(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if err := window.OpenFolder(s.cfgMgr.Paths().DataDir); err != nil {
		writeError(w, http.StatusInternalServerError, err.Error())
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (s *AppServer) handleLogs(w http.ResponseWriter, r *http.Request) {
	writeJSON(w, http.StatusOK, map[string]any{
		"lines": s.logs.Lines(),
	})
}

func (s *AppServer) handleShutdown(w http.ResponseWriter, r *http.Request) {
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
	if s.onClose != nil {
		go func() {
			time.Sleep(150 * time.Millisecond)
			s.onClose()
		}()
	}
}

func writeJSON(w http.ResponseWriter, code int, v any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(code)
	_ = json.NewEncoder(w).Encode(v)
}

func writeError(w http.ResponseWriter, code int, msg string) {
	writeJSON(w, code, map[string]any{"ok": false, "error": msg})
}
