package main

import (
	"context"
	"fmt"
	"net"
	"net/http"
	"os"
	"os/signal"
	"syscall"
	"time"

	"android-emulator-launcher/internal/config"
	"android-emulator-launcher/internal/server"
	"android-emulator-launcher/internal/window"
)

func main() {
	baseDir, err := config.ResolveBaseDir()
	if err != nil {
		fmt.Fprintf(os.Stderr, "无法定位程序目录: %v\n", err)
		os.Exit(1)
	}

	cfgMgr, err := config.NewManager(baseDir)
	if err != nil {
		fmt.Fprintf(os.Stderr, "初始化配置失败: %v\n", err)
		os.Exit(1)
	}

	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		fmt.Fprintf(os.Stderr, "启动本地界面服务失败: %v\n", err)
		os.Exit(1)
	}
	url := fmt.Sprintf("http://%s/", ln.Addr().String())

	done := make(chan struct{}, 1)
	triggerExit := func() {
		select {
		case done <- struct{}{}:
		default:
		}
	}

	app := server.New(cfgMgr, triggerExit)
	httpServer := &http.Server{
		Handler: app.Handler(),
	}

	go func() {
		_ = httpServer.Serve(ln)
	}()

	winCmd, _ := window.OpenAppWindow(url, cfgMgr.Paths().EdgeProfile)
	if winCmd != nil {
		go func() {
			_ = winCmd.Wait()
			app.MarkBrowserExited()
		}()
	} else {
		app.MarkBrowserExited()
	}

	sigCh := make(chan os.Signal, 1)
	signal.Notify(sigCh, os.Interrupt, syscall.SIGTERM)

	select {
	case <-done:
	case <-sigCh:
	}

	app.Stop()
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	_ = httpServer.Shutdown(ctx)
}
