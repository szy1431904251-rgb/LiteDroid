using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using LiteDroid.Models;
using LiteDroid.Services;

namespace LiteDroid;

public partial class MainWindow : Window
{
    private readonly ConfigManager _cfgMgr;
    private readonly OneClickInstaller _installer;
    private readonly EmulatorRunner _runner;
    private readonly object _logLock = new();
    private readonly List<string> _logs = new(400);
    private readonly DispatcherTimer _toastTimer;

    private EnvStatus _env = new();
    private InstallProgress _installProgress = new(false, 0, string.Empty, string.Empty);
    private RunState _runState = RunState.Stopped;
    private string? _lastError;
    private bool _suppressUiEvents;

    public MainWindow()
    {
        InitializeComponent();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.Visibility = Visibility.Collapsed;
        };

        var baseDir = LauncherPaths.ResolveBaseDir();
        _cfgMgr = new ConfigManager(baseDir);

        _installer = new OneClickInstaller(
            _cfgMgr,
            AppendLog,
            progress => Dispatcher.Invoke(() =>
            {
                _installProgress = progress;
                UpdateUiState();
                if (!progress.Active && progress.Percent == 100 && string.IsNullOrEmpty(progress.Error))
                {
                    _ = RefreshEnvAsync();
                }
            }));

        _runner = new EmulatorRunner(
            _cfgMgr,
            AppendLog,
            (state, err) => Dispatcher.Invoke(() =>
            {
                _runState = state;
                UpdateHostWindow();
                _lastError = err;
                UpdateUiState();
            }));

        NavDataDirText.Text = _cfgMgr.Paths.DataDir;
        NavDataDirText.ToolTip = _cfgMgr.Paths.DataDir;

        AppendLog("LiteDroid 已就绪（原生 Windows 桌面版），数据目录：" + _cfgMgr.Paths.DataDir);
        LoadConfigToUi();
        UpdateUiState();
        _ = RefreshEnvAsync();
    }

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        string snapshot;
        lock (_logLock)
        {
            _logs.Add(line);
            if (_logs.Count > 400) _logs.RemoveAt(0);
            snapshot = string.Join(Environment.NewLine, _logs);
        }

        Dispatcher.BeginInvoke(() =>
        {
            LogTextBox.Text = snapshot;
            LogTextBox.ScrollToEnd();
        });
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private async Task RefreshEnvAsync()
    {
        try
        {
            _env = await EnvChecker.CheckAsync(_cfgMgr);
            UpdateUiState();
        }
        catch (Exception ex)
        {
            AppendLog("[检测] 环境检测异常: " + ex.Message);
        }
    }

    private void LoadConfigToUi()
    {
        _suppressUiEvents = true;
        try
        {
            var cfg = _cfgMgr.Get();

            Res1080.IsChecked = cfg.Resolution != "720p";
            Res720.IsChecked = cfg.Resolution == "720p";

            OriPortrait.IsChecked = cfg.Orientation != "landscape";
            OriLandscape.IsChecked = cfg.Orientation == "landscape";

            Fps30.IsChecked = cfg.MaxFps == 30;
            Fps60.IsChecked = cfg.MaxFps == 60;
            Fps90.IsChecked = cfg.MaxFps == 90;
            Fps120.IsChecked = cfg.MaxFps == 120;

            PresetQuiet.IsChecked = cfg.PerformancePreset == "quiet";
            PresetGaming.IsChecked = cfg.PerformancePreset == "gaming";
            PresetUltra.IsChecked = cfg.PerformancePreset == "ultra";

            SelectComboByTag(GpuModeCombo, cfg.GpuMode);
            SelectComboByTag(StorageCombo, cfg.StorageGb.ToString());
            SelectComboByTag(ApiLevelCombo, cfg.ApiLevel.ToString());

            SyncModes(cfg);
            AutoToolbar.IsChecked = cfg.AutoToolbar;
            ProxyAddressBox.Text = cfg.ProxyAddress;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void ApplyBadge(string bgKey, string fgKey, string text)
    {
        StatusBadge.Background = (Brush)FindResource(bgKey);
        StatusBadgeText.Foreground = (Brush)FindResource(fgKey);
        StatusBadgeText.Text = text;
    }

    private void ApplyInfoBar(Border bar, TextBlock label, string bgKey, string fgKey, string text)
    {
        bar.Background = (Brush)FindResource(bgKey);
        label.Foreground = (Brush)FindResource(fgKey);
        label.Text = text;
    }

    private void UpdateUiState()
    {
        var cfg = _cfgMgr.Get();

        BtnInstall.Visibility = Visibility.Collapsed;
        BtnStart.Visibility = Visibility.Collapsed;
        BtnStop.Visibility = Visibility.Collapsed;

        if (_installer.IsRunning || _installProgress.Active)
        {
            ApplyBadge("AppInfoBgBrush", "AppInfoFgBrush", "正在安装");
        }
        else if (!_env.AllReady)
        {
            ApplyBadge("AppWarnBgBrush", "AppWarnFgBrush", "尚未安装");
            BtnInstall.Visibility = Visibility.Visible;
        }
        else if (_runState == RunState.Running)
        {
            ApplyBadge("AppSuccessBgBrush", "AppSuccessFgBrush", "运行中");
            BtnStop.Visibility = Visibility.Visible;
        }
        else if (_runState == RunState.Starting)
        {
            ApplyBadge("AppInfoBgBrush", "AppInfoFgBrush", "正在开机...");
            BtnStop.Visibility = Visibility.Visible;
        }
        else if (_runState == RunState.Stopping)
        {
            ApplyBadge("AppWarnBgBrush", "AppWarnFgBrush", "正在保存并关机...");
        }
        else
        {
            ApplyBadge("AppSuccessBgBrush", "AppSuccessFgBrush", "准备就绪");
            BtnStart.Visibility = Visibility.Visible;
        }

        var resLabel = cfg.Resolution == "720p" ? "720P" : "1080P";
        var oriLabel = cfg.Orientation == "landscape" ? "横屏" : "竖屏";
        var gpuLabel = cfg.GpuMode switch
        {
            "angle_indirect" => "兼容模式",
            "swiftshader_indirect" => "软件渲染",
            _ => "硬件加速",
        };
        var androidVer = cfg.ApiLevel switch { 33 => "13", 35 => "15", _ => "14" };
        HeroSummaryText.Text =
            $"Android {androidVer} (Google Play) · {resLabel} {oriLabel} · {cfg.MaxFps} FPS · {cfg.CpuCores}核 / {cfg.RamMb / 1024}GB · {gpuLabel}";

        // Install Progress Card
        if (_installProgress.Active || !string.IsNullOrEmpty(_installProgress.Error) ||
            (_installProgress.Percent == 100 && _installProgress.Stage == "安装完成"))
        {
            InstallCard.Visibility = Visibility.Visible;
            InstallStageText.Text = _installProgress.Stage;
            InstallPctText.Text = $"{_installProgress.Percent}%";
            InstallProgressBar.Value = _installProgress.Percent;
            InstallDetailText.Text = !string.IsNullOrEmpty(_installProgress.Error)
                ? "错误：" + _installProgress.Error
                : _installProgress.Detail;
            BtnCancelInstall.Visibility = _installProgress.Active ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            InstallCard.Visibility = Visibility.Collapsed;
        }

        // Virtualization InfoBar
        var (accelBg, accelFg) = _env.AccelStatus switch
        {
            "ok" => ("AppSuccessBgBrush", "AppSuccessFgBrush"),
            "warn" => ("AppWarnBgBrush", "AppWarnFgBrush"),
            _ => ("AppInfoBgBrush", "AppInfoFgBrush"),
        };
        ApplyInfoBar(AccelBar, AccelText, accelBg, accelFg, _env.AccelMessage);
        BtnQuickAehd.Visibility = _env.AccelStatus == "warn" && _env.AehdInstalled
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Error InfoBar
        if (!string.IsNullOrEmpty(_lastError))
        {
            ErrorBar.Visibility = Visibility.Visible;
            ErrorText.Text = _lastError;
        }
        else
        {
            ErrorBar.Visibility = Visibility.Collapsed;
        }

        // Proxy hint
        HomeProxyDesc.Text = cfg.ProxyMode switch
        {
            "system" => "跟随主机代理 · 无可用 HTTP 代理时使用默认路由",
            "manual" => "手动代理 · " + cfg.ProxyAddress,
            _ => "关闭 · 使用默认路由"
        };

        BtnColdBoot.IsEnabled = _env.AllReady && _runState == RunState.Stopped;
    }

    private void SaveCurrentUiSettings(string toastMsg = "设置已保存")
    {
        if (_suppressUiEvents) return;

        var cfg = _cfgMgr.Get();
        cfg.Resolution = Res720.IsChecked == true ? "720p" : "1080p";
        cfg.Orientation = OriLandscape.IsChecked == true ? "landscape" : "portrait";
        cfg.MaxFps = Fps30.IsChecked == true ? 30 : Fps90.IsChecked == true ? 90 : Fps120.IsChecked == true ? 120 : 60;
        cfg.PerformancePreset = PresetQuiet.IsChecked == true ? "quiet" : PresetUltra.IsChecked == true ? "ultra" : "gaming";

        if (GpuModeCombo.SelectedItem is ComboBoxItem gpuItem && gpuItem.Tag is string gpuTag)
            cfg.GpuMode = gpuTag;
        if (StorageCombo.SelectedItem is ComboBoxItem stItem && int.TryParse(stItem.Tag?.ToString(), out var stGb))
            cfg.StorageGb = stGb;
        if (ApiLevelCombo.SelectedItem is ComboBoxItem apiItem && int.TryParse(apiItem.Tag?.ToString(), out var api))
            cfg.ApiLevel = api;

        _cfgMgr.Save(cfg);
        var saved = _cfgMgr.Get();

        if (File.Exists(_cfgMgr.Paths.AvdConfigIni))
        {
            try { AvdConfigurator.Apply(_cfgMgr.Paths, saved); } catch { }
        }

        var (w, h, _) = saved.GetDimensions();
        AppendLog($"已保存配置：{saved.CpuCores}核/{saved.RamMb}MB | {w}x{h} @ {saved.MaxFps} FPS | 显卡:{saved.GpuMode}");
        UpdateUiState();
        ShowToast(toastMsg);
    }

    // ==================== Navigation ====================
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHome is null) return;
        PageHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PagePerf.Visibility = NavPerf.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageProxy.Visibility = NavProxy.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavProxy.IsChecked == true) _ = RefreshHostAsync();
        PageTools.Visibility = NavTools.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== Settings Events ====================
    private void SettingChanged(object sender, RoutedEventArgs e) => SaveCurrentUiSettings();

    private void ComboSettingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        var msg = sender == ApiLevelCombo
            ? "系统版本已切换，如未安装该版本请回首页点一键安装"
            : "设置已保存";
        SaveCurrentUiSettings(msg);
        if (sender == ApiLevelCombo) _ = RefreshEnvAsync();
    }

    // ==================== Main Actions ====================
    private void BtnInstall_Click(object sender, RoutedEventArgs e)
    {
        var consent = MessageBox.Show(
            this,
            "「一键安装环境」将从官方渠道下载并安装以下第三方上游组件（约 2GB）：\n\n" +
            "• Eclipse Temurin OpenJDK 17（Adoptium）\n" +
            "  适用许可：GPLv2 with Classpath Exception\n" +
            "• Google Android SDK 命令行工具、Platform-Tools、Emulator 与 Google Play 系统镜像\n" +
            "  适用许可：Google Android SDK License Agreement\n" +
            "• 可选：Google AEHD 硬件加速驱动包（仅预下载，不会自动提权安装；如需安装会再次弹窗由你确认）\n\n" +
            "点击「是」表示你已知晓并同意上述上游组件的许可协议，并开始下载安装。\n" +
            "（安装过程中的下载文件会在解压前校验官方哈希值。）",
            "确认同意上游许可协议",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information,
            MessageBoxResult.No);

        if (consent != MessageBoxResult.Yes) return;

        AppendLog("[协议] 用户已确认同意上游开源与 Android SDK 许可协议");
        _lastError = null;
        _ = _installer.StartAsync();
        ShowToast("已开始一键安装，请耐心等待下载完成");
        UpdateUiState();
    }

    private void BtnCancelInstall_Click(object sender, RoutedEventArgs e)
    {
        _installer.Cancel();
        ShowToast("正在取消安装...");
    }

    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _lastError = null;
            await _runner.StartAsync(coldBoot: false, wipeData: false);
            ShowToast("正在启动模拟器...");
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    private async void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ShowToast("正在保存快照并关闭模拟器...");
            await _runner.StopAsync();
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    private async void BtnColdBoot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _lastError = null;
            await _runner.StartAsync(coldBoot: true, wipeData: false);
            ShowToast("正在以冷启动修复模式开机...");
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    // ==================== Proxy ====================
    private EmulatorHostWindow? _hostWindow;
    private bool _detachedForCurrentSession;

    private void Toolbar_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _cfgMgr.Get();
        cfg.AutoToolbar = AutoToolbar.IsChecked == true;
        _cfgMgr.Save(cfg);
        if (cfg.AutoToolbar)
        {
            _detachedForCurrentSession = false;
            UpdateHostWindow();
        }
        else
        {
            _hostWindow?.DetachAndClose(notifyCallback: false);
        }
    }

    private void UpdateHostWindow()
    {
        switch (_runState)
        {
            case RunState.Stopped:
                _detachedForCurrentSession = false;
                _hostWindow?.NotifyStopped();
                break;
            case RunState.Stopping:
                _hostWindow?.NotifyStopping();
                break;
            case RunState.Starting:
            case RunState.Running:
                if (_cfgMgr.Get().AutoToolbar && !_detachedForCurrentSession && _hostWindow is null)
                {
                    _hostWindow = new EmulatorHostWindow(
                        _runner,
                        _cfgMgr.Get(),
                        BringMainWindowToFront,
                        OnHostWindowDetached,
                        ShowToast);
                    _hostWindow.Closed += (_, _) => _hostWindow = null;
                    _hostWindow.Show();
                }
                break;
        }
    }

    private void BringMainWindowToFront()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void OnHostWindowDetached()
    {
        _detachedForCurrentSession = true;
        ShowToast("已弹出为独立模拟器窗口（已恢复官方侧边栏）");
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_hostWindow is not null)
        {
            if (_runner.State == RunState.Stopping)
            {
                _hostWindow.NotifyStopped();
            }
            else
            {
                _hostWindow.DetachAndClose(notifyCallback: false);
            }
        }
        base.OnClosed(e);
    }

    private void SyncModes(LauncherConfig cfg)
    {
        foreach (var option in new[] { HomeOff, HomeSystem, HomeManual, NetOff, NetSystem, NetManual })
            option.IsChecked = (string)option.Tag == cfg.ProxyMode;
    }

    private async Task<EffectiveProxy> RefreshHostAsync()
    {
        HostStatus.Text = "正在检测主机代理…";
        var proxy = await ProxyResolver.ResolveAsync(new LauncherConfig { ProxyMode = "system" });
        HostStatus.Text = proxy.Enabled ? "主机代理 · " + proxy.FullUrl : "未检测到可用 HTTP 代理 · 直连 / TUN";
        return proxy;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshHostAsync();
        if (_cfgMgr.Get().ProxyMode == "system") await ApplyLiveAsync();
    }

    private async Task ApplyLiveAsync()
    {
        if (_runner.State != RunState.Running) return;
        try
        {
            await _runner.ApplyProxyLiveAsync();
            ShowToast("安卓代理已同步，少数不读取系统代理的应用可冷启动一次");
        }
        catch (Exception ex) { ShowToast("代理同步失败：" + ex.Message); }
    }

    private async void SetProxyMode(string mode, string? address = null)
    {
        var cfg = _cfgMgr.Get();
        if (address != null) cfg.ProxyAddress = address.Trim();
        cfg.ProxyMode = mode;
        if (mode == "manual" && !LauncherConfig.TryParseProxy(cfg.ProxyAddress, out _, out _, out _, out var error))
        {
            SyncModes(_cfgMgr.Get());
            ShowToast(error);
            return;
        }
        _cfgMgr.Save(cfg);
        SyncModes(cfg);
        UpdateUiState();
        ShowToast("代理设置已保存");
        if (mode == "system") _ = RefreshHostAsync();
        await ApplyLiveAsync();
    }

    private void Mode_Click(object sender, RoutedEventArgs e) => SetProxyMode((string)((RadioButton)sender).Tag);

    private void BtnSaveProxy_Click(object sender, RoutedEventArgs e) => SetProxyMode("manual", ProxyAddressBox.Text);

    private void ProxyPreset_Click(object sender, RoutedEventArgs e)
    {
        ProxyAddressBox.Text = (string)((Button)sender).Tag;
        SetProxyMode("manual", ProxyAddressBox.Text);
    }

    private async void BtnTestProxy_Click(object sender, RoutedEventArgs e)
    {
        var addr = ProxyAddressBox.Text.Trim();
        ProxyResultBar.Visibility = Visibility.Visible;
        ApplyInfoBar(ProxyResultBar, ProxyResultText, "AppInfoBgBrush", "AppInfoFgBrush", "正在测试网络连通性…");
        BtnTestProxy.IsEnabled = false;

        try
        {
            var mode = _cfgMgr.Get().ProxyMode;
            var proxy = mode == "system" ? await RefreshHostAsync() : null;
            var res = mode == "manual" ? await EnvChecker.TestProxyAsync(addr)
                : proxy?.Enabled == true ? await EnvChecker.TestProxyAsync(proxy.FullUrl)
                : await EnvChecker.TestDirectAsync();
            if (res.Ok)
            {
                ApplyInfoBar(ProxyResultBar, ProxyResultText, "AppSuccessBgBrush", "AppSuccessFgBrush", res.Message);
            }
            else
            {
                ApplyInfoBar(ProxyResultBar, ProxyResultText, "AppDangerBgBrush", "AppDangerFgBrush", res.Message);
            }
        }
        finally
        {
            BtnTestProxy.IsEnabled = true;
        }
    }

    // ==================== APK Drag & Drop / Browse ====================
    private void ApkDropZone_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            ApkDropBorder.Stroke = (Brush)FindResource("AppAccentBrush");
            ApkDropBg.Background = (Brush)FindResource("AppInfoBgBrush");
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void ApkDropZone_DragLeave(object sender, DragEventArgs e)
    {
        ApkDropBorder.Stroke = (Brush)FindResource("AppTextTertiaryBrush");
        ApkDropBg.Background = (Brush)FindResource("AppDropBgBrush");
    }

    private async void ApkDropZone_Drop(object sender, DragEventArgs e)
    {
        ApkDropBorder.Stroke = (Brush)FindResource("AppTextTertiaryBrush");
        ApkDropBg.Background = (Brush)FindResource("AppDropBgBrush");

        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            await InstallApkFileAsync(files[0]);
        }
    }

    private async void ApkDropZone_Click(object sender, MouseButtonEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要安装的 APK 文件",
            Filter = "Android 安装包 (*.apk)|*.apk",
        };
        if (dialog.ShowDialog(this) == true)
        {
            await InstallApkFileAsync(dialog.FileName);
        }
    }

    private async Task InstallApkFileAsync(string apkPath)
    {
        if (!apkPath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            ShowToast("请选择 .apk 格式的安装包文件");
            return;
        }

        ApkHintText.Text = $"正在安装 {Path.GetFileName(apkPath)}，请稍候...";
        try
        {
            var msg = await _runner.InstallApkAsync(apkPath);
            ApkHintText.Text = msg;
            ShowToast(msg);
        }
        catch (Exception ex)
        {
            ApkHintText.Text = ex.Message;
            ShowToast(ex.Message);
        }
    }

    // ==================== Tools ====================
    private async void BtnInstallAehd_Click(object sender, RoutedEventArgs e)
    {
        string validatedPath;
        try
        {
            validatedPath = EmulatorRunner.ValidateAehdInstallerPath(_cfgMgr.Paths);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            "即将以 Windows 管理员权限（UAC）运行 Google AEHD 硬件加速驱动安装脚本：\n\n" +
            $"{validatedPath}\n\n" +
            "已校验该路径位于便携 SDK 目录内且不包含符号链接或异常字符。\n" +
            "确认继续并请求管理员权限吗？",
            "确认提权安装 AEHD 驱动",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes) return;

        ShowToast("请在弹出的系统窗口中点击「是」允许安装驱动");
        try
        {
            await _runner.InstallAehdAsync();
            ShowToast("AEHD 驱动安装流程已执行完毕");
            await RefreshEnvAsync();
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_cfgMgr.Paths.DataDir);
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(_cfgMgr.Paths.DataDir);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            ShowToast("打开文件夹失败: " + ex.Message);
        }
    }

    private async void BtnWipeData_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            "确定要恢复出厂设置吗？\n\n这会清空模拟器里已安装的所有游戏、App 和登录账号，但不会删除模拟器本身。",
            "确认恢复出厂设置",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            _lastError = null;
            await _runner.StartAsync(coldBoot: true, wipeData: true);
            ShowToast("正在清空数据并重新初始化手机...");
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    private void BtnCopyLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(LogTextBox.Text);
            ShowToast("日志已复制到剪贴板");
        }
        catch
        {
            ShowToast("复制失败，请手动选中复制");
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_installer.IsRunning)
        {
            var confirm = MessageBox.Show(
                this,
                "当前正在下载或安装环境组件。\n\n关闭窗口将取消本次安装任务（已下载的部分文件会在下次继续尝试续传或跳过）。确定要退出吗？",
                "确认取消安装并退出",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _installer.Cancel();
            return;
        }

        if (_runner.State is RunState.Running or RunState.Starting)
        {
            var message = _hostWindow is not null
                ? "模拟器仍在一体化窗口中运行。\n\n关闭启动器主窗口会先将模拟器弹出为独立窗口并恢复官方侧边栏，不会强制关机。\n如果只想隐藏启动器，建议改为最小化窗口。\n\n确定要退出启动器吗？"
                : "模拟器仍在运行中。\n\n关闭启动器窗口不会强制关机，模拟器会继续在独立窗口中运行。确定要退出启动器吗？";

            var confirm = MessageBox.Show(
                this,
                message,
                "确认退出启动器",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes)
            {
                e.Cancel = true;
            }
        }
    }
}
