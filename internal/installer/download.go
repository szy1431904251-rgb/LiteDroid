package installer

import (
	"archive/zip"
	"context"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"time"

	"android-emulator-launcher/internal/config"
)

const (
	AdoptiumJDK17WinURL = "https://api.adoptium.net/v3/binary/latest/17/ga/windows/x64/jdk/hotspot/normal/eclipse?project=jdk"
	GoogleRepoXMLURL    = "https://dl.google.com/android/repository/repository2-3.xml"
	FallbackCmdToolsURL = "https://dl.google.com/android/repository/commandlinetools-win-11076708_latest.zip"
)

var cmdToolsWinRegex = regexp.MustCompile(`commandlinetools-win-[0-9]+_latest\.zip`)

func newHTTPClient(cfg config.Config, timeout time.Duration) (*http.Client, error) {
	transport := &http.Transport{
		Proxy: http.ProxyFromEnvironment,
	}
	if cfg.ProxyEnabled {
		_, _, fullURL, err := config.ParseProxy(cfg.ProxyAddress)
		if err != nil {
			return nil, err
		}
		u, err := url.Parse(fullURL)
		if err != nil {
			return nil, err
		}
		transport.Proxy = http.ProxyURL(u)
	}
	return &http.Client{
		Transport: transport,
		Timeout:   timeout,
	}, nil
}

// ResolveCmdToolsURL queries Google's official repository XML for the latest Windows
// command-line tools ZIP and falls back to a known working URL if parsing fails.
func ResolveCmdToolsURL(ctx context.Context, cfg config.Config) string {
	client, err := newHTTPClient(cfg, 15*time.Second)
	if err != nil {
		return FallbackCmdToolsURL
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, GoogleRepoXMLURL, nil)
	if err != nil {
		return FallbackCmdToolsURL
	}
	resp, err := client.Do(req)
	if err != nil {
		return FallbackCmdToolsURL
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return FallbackCmdToolsURL
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, 4*1024*1024))
	if err != nil {
		return FallbackCmdToolsURL
	}
	matches := cmdToolsWinRegex.FindAllString(string(body), -1)
	if len(matches) == 0 {
		return FallbackCmdToolsURL
	}
	// The last match in repository XML is typically the newest revision.
	return "https://dl.google.com/android/repository/" + matches[len(matches)-1]
}

// DownloadFile downloads a URL to dstPath with streaming progress callbacks.
func DownloadFile(ctx context.Context, cfg config.Config, rawURL, dstPath string, onProgress func(downloaded, total int64)) error {
	client, err := newHTTPClient(cfg, 0) // no overall timeout for large downloads; ctx controls cancellation
	if err != nil {
		return err
	}

	if err := os.MkdirAll(filepath.Dir(dstPath), 0o755); err != nil {
		return err
	}

	req, err := http.NewRequestWithContext(ctx, http.MethodGet, rawURL, nil)
	if err != nil {
		return err
	}
	req.Header.Set("User-Agent", "AndroidEmulatorLauncher/1.0")

	resp, err := client.Do(req)
	if err != nil {
		return fmt.Errorf("下载请求失败（如无法直连 Google，请先在下方开启本机代理）: %w", err)
	}
	defer resp.Body.Close()

	if resp.StatusCode != http.StatusOK {
		return fmt.Errorf("下载失败，服务器返回 HTTP %d", resp.StatusCode)
	}

	tmpPath := dstPath + ".part"
	out, err := os.Create(tmpPath)
	if err != nil {
		return err
	}

	buf := make([]byte, 64*1024)
	var downloaded int64
	total := resp.ContentLength
	lastReport := time.Now()

	for {
		n, readErr := resp.Body.Read(buf)
		if n > 0 {
			if _, wErr := out.Write(buf[:n]); wErr != nil {
				_ = out.Close()
				_ = os.Remove(tmpPath)
				return wErr
			}
			downloaded += int64(n)
			if onProgress != nil && time.Since(lastReport) >= 200*time.Millisecond {
				onProgress(downloaded, total)
				lastReport = time.Now()
			}
		}
		if readErr == io.EOF {
			break
		}
		if readErr != nil {
			_ = out.Close()
			_ = os.Remove(tmpPath)
			return readErr
		}
	}

	if onProgress != nil {
		onProgress(downloaded, total)
	}

	if err := out.Close(); err != nil {
		_ = os.Remove(tmpPath)
		return err
	}
	return os.Rename(tmpPath, dstPath)
}

// Unzip safely extracts a ZIP archive into destDir, guarding against ZipSlip paths.
func Unzip(zipPath, destDir string) error {
	r, err := zip.OpenReader(zipPath)
	if err != nil {
		return err
	}
	defer r.Close()

	absDest, err := filepath.Abs(destDir)
	if err != nil {
		return err
	}
	if err := os.MkdirAll(absDest, 0o755); err != nil {
		return err
	}

	for _, f := range r.File {
		target := filepath.Join(absDest, f.Name)
		cleanTarget := filepath.Clean(target)
		if !strings.HasPrefix(cleanTarget, absDest+string(os.PathSeparator)) && cleanTarget != absDest {
			return fmt.Errorf("检测到不安全的压缩包路径: %s", f.Name)
		}

		if f.FileInfo().IsDir() {
			if err := os.MkdirAll(cleanTarget, 0o755); err != nil {
				return err
			}
			continue
		}

		if err := os.MkdirAll(filepath.Dir(cleanTarget), 0o755); err != nil {
			return err
		}

		rc, err := f.Open()
		if err != nil {
			return err
		}
		mode := f.Mode()
		if mode == 0 {
			mode = 0o644
		}
		out, err := os.OpenFile(cleanTarget, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, mode)
		if err != nil {
			_ = rc.Close()
			return err
		}
		_, copyErr := io.Copy(out, rc)
		closeErr := out.Close()
		_ = rc.Close()
		if copyErr != nil {
			return copyErr
		}
		if closeErr != nil {
			return closeErr
		}
	}
	return nil
}
