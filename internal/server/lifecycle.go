package server

import (
	"sync"
	"time"
)

// Lifecycle coordinates graceful shutdown of the local HTTP server based on
// actual UI connectivity rather than the lifetime of the spawned browser process
// (Edge on Windows frequently hands off to an existing process and exits immediately).
type Lifecycle struct {
	mu              sync.Mutex
	onIdle          func()
	initialTimeout  time.Duration
	disconnectGrace time.Duration
	startedAt       time.Time
	everConnected   bool
	activeStreams   int
	lastActivity    time.Time
	browserExited   bool
	stopped         bool
	timer           *time.Timer
	shutdownCh      chan struct{}
}

// NewLifecycle creates a Lifecycle tracker and schedules the initial connection check.
func NewLifecycle(initialTimeout, disconnectGrace time.Duration, onIdle func()) *Lifecycle {
	if initialTimeout <= 0 {
		initialTimeout = 90 * time.Second
	}
	if disconnectGrace <= 0 {
		disconnectGrace = 8 * time.Second
	}
	l := &Lifecycle{
		onIdle:          onIdle,
		initialTimeout:  initialTimeout,
		disconnectGrace: disconnectGrace,
		startedAt:       time.Now(),
		shutdownCh:      make(chan struct{}),
	}
	l.scheduleLocked(initialTimeout)
	return l
}

func (l *Lifecycle) stopTimerLocked() {
	if l.timer != nil {
		l.timer.Stop()
		l.timer = nil
	}
}

func (l *Lifecycle) scheduleLocked(d time.Duration) {
	l.stopTimerLocked()
	l.timer = time.AfterFunc(d, l.checkIdle)
}

func (l *Lifecycle) triggerLocked() func() {
	if l.stopped {
		return nil
	}
	l.stopped = true
	l.stopTimerLocked()
	close(l.shutdownCh)
	return l.onIdle
}

func (l *Lifecycle) checkIdle() {
	var fn func()
	l.mu.Lock()
	if l.stopped || l.activeStreams > 0 {
		l.mu.Unlock()
		return
	}
	if !l.everConnected {
		if !l.browserExited {
			l.mu.Unlock()
			return
		}
		fn = l.triggerLocked()
		l.mu.Unlock()
		if fn != nil {
			fn()
		}
		return
	}
	elapsed := time.Since(l.lastActivity)
	if elapsed < l.disconnectGrace {
		l.scheduleLocked(l.disconnectGrace - elapsed)
		l.mu.Unlock()
		return
	}
	fn = l.triggerLocked()
	l.mu.Unlock()
	if fn != nil {
		fn()
	}
}

// MarkBrowserExited records that the spawned browser launcher process has exited.
// It does not immediately shut down the server before the initial timeout elapses
// so that handed-off Edge/Chrome windows can still connect.
func (l *Lifecycle) MarkBrowserExited() {
	var fn func()
	l.mu.Lock()
	l.browserExited = true
	if !l.stopped {
		if !l.everConnected {
			if time.Since(l.startedAt) >= l.initialTimeout {
				fn = l.triggerLocked()
			}
		} else if l.activeStreams == 0 {
			elapsed := time.Since(l.lastActivity)
			if elapsed >= l.disconnectGrace {
				fn = l.triggerLocked()
			} else {
				l.scheduleLocked(l.disconnectGrace - elapsed)
			}
		}
	}
	l.mu.Unlock()
	if fn != nil {
		fn()
	}
}

// TouchActivity records HTTP activity from the UI.
func (l *Lifecycle) TouchActivity() {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.stopped {
		return
	}
	l.everConnected = true
	l.lastActivity = time.Now()
	if l.activeStreams > 0 {
		l.stopTimerLocked()
	} else {
		l.scheduleLocked(l.disconnectGrace)
	}
}

// StreamOpened records a newly opened UI SSE connection.
func (l *Lifecycle) StreamOpened() {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.stopped {
		return
	}
	l.everConnected = true
	l.activeStreams++
	l.lastActivity = time.Now()
	l.stopTimerLocked()
}

// StreamClosed records that a UI SSE connection has closed.
func (l *Lifecycle) StreamClosed() {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.activeStreams > 0 {
		l.activeStreams--
	}
	l.lastActivity = time.Now()
	if !l.stopped && l.activeStreams == 0 {
		l.scheduleLocked(l.disconnectGrace)
	}
}

// ShutdownCh returns a channel that is closed when the server should stop.
func (l *Lifecycle) ShutdownCh() <-chan struct{} {
	return l.shutdownCh
}

// Stop marks the lifecycle tracker stopped, cancels pending timers, and closes ShutdownCh.
func (l *Lifecycle) Stop() {
	l.mu.Lock()
	defer l.mu.Unlock()
	if !l.stopped {
		l.stopped = true
		l.stopTimerLocked()
		close(l.shutdownCh)
	}
}
