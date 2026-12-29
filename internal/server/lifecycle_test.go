package server

import (
	"bufio"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"android-emulator-launcher/internal/config"
)

func TestLifecycleEdgeProcessHandoff(t *testing.T) {
	var idleCount atomic.Int32
	lc := NewLifecycle(200*time.Millisecond, 80*time.Millisecond, func() {
		idleCount.Add(1)
	})
	defer lc.Stop()

	// Edge launcher process exits immediately after handoff.
	lc.MarkBrowserExited()
	time.Sleep(40 * time.Millisecond)
	if idleCount.Load() != 0 {
		t.Fatalf("expected server to stay alive after immediate browser exit, got %d", idleCount.Load())
	}

	// UI connects via SSE.
	lc.StreamOpened()
	time.Sleep(240 * time.Millisecond)
	if idleCount.Load() != 0 {
		t.Fatalf("expected server to stay alive while SSE stream is open, got %d", idleCount.Load())
	}

	// UI closes SSE stream -> server exits after disconnectGrace.
	lc.StreamClosed()
	time.Sleep(30 * time.Millisecond)
	if idleCount.Load() != 0 {
		t.Fatalf("expected grace period before shutdown, got %d", idleCount.Load())
	}
	time.Sleep(120 * time.Millisecond)
	if idleCount.Load() != 1 {
		t.Fatalf("expected shutdown after disconnect grace, got %d", idleCount.Load())
	}
}

func TestLifecyclePageRefresh(t *testing.T) {
	var idleCount atomic.Int32
	lc := NewLifecycle(200*time.Millisecond, 100*time.Millisecond, func() {
		idleCount.Add(1)
	})
	defer lc.Stop()

	lc.StreamOpened()
	lc.StreamClosed()
	time.Sleep(35 * time.Millisecond)
	lc.StreamOpened()
	time.Sleep(160 * time.Millisecond)

	if idleCount.Load() != 0 {
		t.Fatalf("expected page refresh not to trigger shutdown, got %d", idleCount.Load())
	}
}

func TestLifecycleStartupFailure(t *testing.T) {
	var idleCount atomic.Int32
	lc := NewLifecycle(90*time.Millisecond, 60*time.Millisecond, func() {
		idleCount.Add(1)
	})
	defer lc.Stop()

	lc.MarkBrowserExited()
	time.Sleep(40 * time.Millisecond)
	if idleCount.Load() != 0 {
		t.Fatalf("expected server to wait for initialTimeout, got %d", idleCount.Load())
	}
	time.Sleep(120 * time.Millisecond)
	if idleCount.Load() != 1 {
		t.Fatalf("expected shutdown after initialTimeout when UI never connected, got %d", idleCount.Load())
	}
}

func TestLifecycleSlowBrowserStartup(t *testing.T) {
	var idleCount atomic.Int32
	lc := NewLifecycle(80*time.Millisecond, 60*time.Millisecond, func() {
		idleCount.Add(1)
	})
	defer lc.Stop()

	// Wait past initialTimeout while browser process is still alive.
	time.Sleep(150 * time.Millisecond)
	if idleCount.Load() != 0 {
		t.Fatalf("expected server to stay alive while browser process has not exited, got %d", idleCount.Load())
	}

	lc.MarkBrowserExited()
	time.Sleep(30 * time.Millisecond)
	if idleCount.Load() != 1 {
		t.Fatalf("expected immediate shutdown when browser exits after initialTimeout, got %d", idleCount.Load())
	}
}

func TestEventsEndpoint(t *testing.T) {
	cfgMgr, err := config.NewManager(t.TempDir())
	if err != nil {
		t.Fatalf("config.NewManager failed: %v", err)
	}
	app := New(cfgMgr, nil)
	ts := httptest.NewServer(app.Handler())
	defer ts.Close()

	respCh := make(chan *http.Response, 1)
	errCh := make(chan error, 1)
	go func() {
		resp, err := http.Get(ts.URL + "/api/events")
		if err != nil {
			errCh <- err
			return
		}
		respCh <- resp
	}()

	var resp *http.Response
	select {
	case err := <-errCh:
		t.Fatalf("GET /api/events failed: %v", err)
	case resp = <-respCh:
	case <-time.After(2 * time.Second):
		t.Fatal("timed out waiting for /api/events response")
	}
	defer resp.Body.Close()

	if ct := resp.Header.Get("Content-Type"); !strings.HasPrefix(ct, "text/event-stream") {
		t.Fatalf("expected text/event-stream Content-Type, got %q", ct)
	}

	reader := bufio.NewReader(resp.Body)
	line, err := reader.ReadString('\n')
	if err != nil {
		t.Fatalf("failed reading SSE line: %v", err)
	}
	if strings.TrimSpace(line) != ": connected" {
		t.Fatalf("expected ': connected', got %q", line)
	}

	done := make(chan error, 1)
	go func() {
		_, err := reader.ReadString('\n')
		if err != nil {
			done <- err
			return
		}
		// Drain until EOF when server closes stream on Stop().
		for {
			if _, err := reader.ReadString('\n'); err != nil {
				done <- err
				return
			}
		}
	}()

	app.Stop()
	select {
	case <-done:
	case <-time.After(2 * time.Second):
		t.Fatal("expected /api/events stream to unblock and close after app.Stop()")
	}
}
