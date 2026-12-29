using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiteDroid.Models;
using LiteDroid.Services;
using Microsoft.Win32;

namespace LiteDroid;

public partial class EmulatorHostWindow : Window
{
    private const double SidebarWidthDip = 48;

    private readonly EmulatorRunner _runner;
    private readonly Action _onShowMainWindow;
    private readonly Action _onDetachedToStandalone;
    private readonly Action<string> _onLogOrToast;
    private readonly DispatcherTimer _guardTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly HashSet<nint> _hiddenToolWindows = new();
    private readonly string _defaultFooterText;

    private DateTime _attachStartedAt = DateTime.UtcNow;
    private bool _attachedOnce;
    private bool _allowImmediateClose;
    private bool _isShuttingDown;
    private bool _isDetaching;
    private bool _isClosed;
    private bool _sidebarExpanded = true;
    private bool _fallbackShown;

    internal EmulatorHostWindow(
        EmulatorRunner runner,
        LauncherConfig config,
        Action onShowMainWindow,
        Action onDetachedToStandalone,
        Action<string> onLogOrToast)
    {
        InitializeComponent();

        _runner = runner;
        _onShowMainWindow = onShowMainWindow;
        _onDetachedToStandalone = onDetachedToStandalone;
        _onLogOrToast = onLogOrToast;

        var (lcdW, lcdH, _) = config.GetDimensions();
        var workArea = SystemParameters.WorkArea;
        var (hostW, hostH) = WindowTracker.ComputeInitialHostSize(lcdW, lcdH, workArea.Width, workArea.Height);
        Width = hostW;
        Height = hostH;

        var resLabel = config.Resolution == "720p" ? "720P" : "1080P";
        var oriLabel = config.Orientation == "landscape" ? "横屏" : "竖屏";
        _defaultFooterText = $"{LauncherPaths.DefaultAvdName} · {resLabel} {oriLabel} · {config.MaxFps} FPS · 拖文件到右侧栏可装 APK / 传图";
        FooterStatusText.Text = _defaultFooterText;

        _guardTimer.Tick += (_, _) => TickGuard();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            RestoreFooterStatus();
        };

        Loaded += (_, _) =>
        {
            _attachStartedAt = DateTime.UtcNow;
            _guardTimer.Start();
            TickGuard();
        };
        Activated += (_, _) => SyncAndSuppress();
        SizeChanged += (_, _) => SyncAndSuppress();
        StateChanged += (_, _) => SyncAndSuppress();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        SyncAndSuppress();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowImmediateClose)
        {
            _guardTimer.Stop();
            _toastTimer.Stop();
            base.OnClosing(e);
            return;
        }

        if (_isShuttingDown)
        {
            e.Cancel = true;
            return;
        }

        if (_runner.State is RunState.Running or RunState.Starting)
        {
            e.Cancel = true;
            _isShuttingDown = true;
            NotifyStopping();
            _ = StopEmulatorAndCloseAsync();
            return;
        }

        _guardTimer.Stop();
        _toastTimer.Stop();
        ViewportHost.DetachForShutdown();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _guardTimer.Stop();
        _toastTimer.Stop();
        base.OnClosed(e);
    }

    private async Task StopEmulatorAndCloseAsync()
    {
        try
        {
            await _runner.StopAsync();
        }
        catch (Exception ex)
        {
            _onLogOrToast("关闭模拟器时出错：" + ex.Message);
        }
        finally
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _allowImmediateClose = true;
                if (!_isClosed) Close();
            });
        }
    }

    internal void NotifyStopping()
    {
        _guardTimer.Stop();
        ViewportHost.DetachForShutdown();
        ViewportHost.Visibility = Visibility.Hidden;
        StatusOverlay.Visibility = Visibility.Visible;
        OverlayTitleText.Text = "正在保存快照并关机...";
        OverlaySubText.Text = "请稍候，完成后窗口将自动关闭";
        BtnOverlayDetach.Visibility = Visibility.Collapsed;
        SidebarPanel.IsEnabled = false;
        StatusDot.Fill = (Brush)FindResource("AppWarnFgBrush");
        FooterStatusText.Text = "正在保存快照并关机...";
    }

    internal void NotifyStopped()
    {
        _guardTimer.Stop();
        ViewportHost.DetachForShutdown();
        _allowImmediateClose = true;
        if (!_isClosed) Close();
    }

    internal void DetachAndClose(bool notifyCallback)
    {
        if (_isDetaching) return;
        _isDetaching = true;

        _guardTimer.Stop();
        _toastTimer.Stop();
        ViewportHost.DetachToStandalone();

        foreach (var hwnd in _hiddenToolWindows)
        {
            WindowTracker.SetToolWindowVisible(hwnd, true);
        }
        _hiddenToolWindows.Clear();

        _allowImmediateClose = true;
        if (!_isClosed) Close();
        if (notifyCallback) _onDetachedToStandalone();
    }

    private void TickGuard()
    {
        if (_isShuttingDown || _isDetaching || _isClosed) return;

        if (!ViewportHost.IsEmbedded)
        {
            if (_attachedOnce && _runner.State == RunState.Stopped)
            {
                NotifyStopped();
                return;
            }

            var windows = _runner.FindWindows();
            HideToolWindows(windows.ToolWindows);

            if (windows.DisplayWindow != 0 && ViewportHost.ContainerHandle != 0)
            {
                if (ViewportHost.TryEmbed(windows.DisplayWindow))
                {
                    _attachedOnce = true;
                    ViewportHost.Visibility = Visibility.Visible;
                    StatusOverlay.Visibility = Visibility.Collapsed;
                    _guardTimer.Interval = TimeSpan.FromMilliseconds(400);
                    StatusDot.Fill = (Brush)FindResource("AppSuccessFgBrush");
                    RestoreFooterStatus();
                    _ = PostEmbedSettleAsync();
                    return;
                }
            }

            if (!_fallbackShown
                && (DateTime.UtcNow - _attachStartedAt).TotalSeconds >= 20
                && _runner.State == RunState.Running)
            {
                _fallbackShown = true;
                OverlaySubText.Text = "暂未自动捕获到画面窗口；若模拟器已在独立窗口打开，可点击下方按钮切回独立模式";
                BtnOverlayDetach.Visibility = Visibility.Visible;
            }
            return;
        }

        if (!WindowTracker.IsValidWindow(ViewportHost.EmbeddedHandle) && _runner.State == RunState.Stopped)
        {
            NotifyStopped();
            return;
        }

        SuppressToolWindows();
    }

    private async Task PostEmbedSettleAsync()
    {
        await Task.Delay(200);
        if (_isShuttingDown || _isDetaching || _isClosed) return;
        await Dispatcher.InvokeAsync(SyncAndSuppress);
    }

    private void SyncAndSuppress()
    {
        if (_isShuttingDown || _isDetaching || _isClosed || !ViewportHost.IsEmbedded) return;
        ViewportHost.SyncEmbeddedBounds();
        SuppressToolWindows();
    }

    private void SuppressToolWindows()
    {
        var windows = _runner.FindWindows(ViewportHost.EmbeddedHandle);
        HideToolWindows(windows.ToolWindows);
    }

    private void HideToolWindows(IReadOnlyList<nint> toolWindows)
    {
        foreach (var hwnd in toolWindows)
        {
            if (hwnd == 0) continue;
            WindowTracker.SetToolWindowVisible(hwnd, false);
            _hiddenToolWindows.Add(hwnd);
        }
    }

    private void RestoreFooterStatus()
    {
        FooterBar.Background = (Brush)FindResource("AppNavBrush");
        FooterStatusText.Foreground = (Brush)FindResource("AppTextSecondaryBrush");
        FooterStatusText.Text = _defaultFooterText;
    }

    private void ShowFooterToast(string message, bool isError = false)
    {
        FooterBar.Background = (Brush)FindResource(isError ? "AppDangerBgBrush" : "AppInfoBgBrush");
        FooterStatusText.Foreground = (Brush)FindResource(isError ? "AppDangerFgBrush" : "AppInfoFgBrush");
        FooterStatusText.Text = message;
        _toastTimer.Stop();
        _toastTimer.Start();
        if (!IsVisible) _onLogOrToast(message);
    }

    private void BtnToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarExpanded = !_sidebarExpanded;
        SidebarPanel.Visibility = _sidebarExpanded ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleSidebar.Content = _sidebarExpanded ? "\uE76C" : "\uE76B";
        BtnToggleSidebar.ToolTip = _sidebarExpanded ? "收起右侧快捷栏" : "展开右侧快捷栏";

        if (WindowState == WindowState.Normal)
        {
            if (_sidebarExpanded)
            {
                Width += SidebarWidthDip;
                var work = SystemParameters.WorkArea;
                if (Left + Width > work.Right)
                {
                    Left = Math.Max(work.Left, work.Right - Width);
                }
            }
            else
            {
                Width = Math.Max(MinWidth, Width - SidebarWidthDip);
            }
        }

        ViewportHost.SyncEmbeddedBounds();
    }

    private void BtnShowMain_Click(object sender, RoutedEventArgs e) => _onShowMainWindow();

    private void OverlayDetach_Click(object sender, RoutedEventArgs e) => DetachAndClose(notifyCallback: true);

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            SidebarPanel.BorderBrush = (Brush)FindResource("AppAccentBrush");
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        SidebarPanel.BorderBrush = (Brush)FindResource("AppCardBorderBrush");
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        SidebarPanel.BorderBrush = (Brush)FindResource("AppCardBorderBrush");
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            await SendAsync(files);
        }
    }

    private async Task SendAsync(string[] paths)
    {
        foreach (var file in paths.Where(File.Exists))
        {
            try
            {
                ShowFooterToast(await _runner.SendFileAsync(file));
            }
            catch (Exception ex)
            {
                ShowFooterToast(ex.Message, isError: true);
            }
        }
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (e.Source is not Button button || button.Tag is not string action) return;

        if (action == "detach")
        {
            DetachAndClose(notifyCallback: true);
            return;
        }

        if (action == "pin")
        {
            Topmost = !Topmost;
            BtnPin.Content = Topmost ? "\uE77A" : "\uE718";
            BtnPin.ToolTip = Topmost ? "取消置顶" : "窗口置顶";
            BtnPin.Background = Topmost ? (Brush)FindResource("AppInfoBgBrush") : Brushes.Transparent;
            BtnPin.Foreground = Topmost ? (Brush)FindResource("AppAccentBrush") : (Brush)FindResource("AppTextPrimaryBrush");
            ShowFooterToast(Topmost ? "窗口已置顶" : "已取消置顶");
            return;
        }

        button.IsEnabled = false;
        try
        {
            switch (action)
            {
                case "file":
                    var picker = new OpenFileDialog { Multiselect = true };
                    if (picker.ShowDialog(this) == true)
                    {
                        await SendAsync(picker.FileNames);
                    }
                    break;
                case "shot":
                    var path = await _runner.ScreenshotAsync();
                    using (var stream = File.OpenRead(path))
                    {
                        var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                        Clipboard.SetImage(image);
                    }
                    ShowFooterToast("已复制截屏并保存至 screenshots/" + Path.GetFileName(path));
                    break;
                default:
                    await _runner.ShortcutAsync(action, action == "paste" ? Clipboard.GetText() : "");
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowFooterToast(ex.Message, isError: true);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}
