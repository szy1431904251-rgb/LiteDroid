using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiteDroid.Services;
using Microsoft.Win32;

namespace LiteDroid;

public partial class EmulatorDockWindow : Window
{
    private const double ExpandedWidthDip = 46;
    private const double CollapsedWidthDip = 18;

    private readonly EmulatorRunner _runner;
    private readonly Action _onShowMainWindow;
    private readonly Action<string> _onFallbackToast;
    private readonly WindowTracker.WinEventDelegate _winEventCallback;
    private readonly DispatcherTimer _discoveryTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.8) };
    private readonly HashSet<nint> _hiddenToolWindows = new();

    private nint _dockHwnd;
    private nint _targetHwnd;
    private uint _hookedProcessId;
    private nint _processHook;
    private nint _foregroundHook;
    private bool _inSync;
    private bool _collapsed;
    private bool _showOfficialBar;
    private bool _pinned;
    private bool _isClosed;
    private DockLayout? _lastLayout;
    private DockSide _currentSide = DockSide.Right;

    internal EmulatorDockWindow(
        EmulatorRunner runner,
        Action onShowMainWindow,
        Action<string> onFallbackToast)
    {
        InitializeComponent();
        _runner = runner;
        _onShowMainWindow = onShowMainWindow;
        _onFallbackToast = onFallbackToast;
        // Keep delegate instance rooted for the entire lifetime of the WinEvent hooks.
        _winEventCallback = OnWinEvent;

        _discoveryTimer.Tick += (_, _) => TickDiscovery();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastPopup.IsOpen = false;
        };
    }

    internal void Start()
    {
        if (_isClosed) return;
        _dockHwnd = new WindowInteropHelper(this).EnsureHandle();
        WindowTracker.ApplyDockWindowStyles(_dockHwnd);
        if (_foregroundHook == 0)
        {
            _foregroundHook = WindowTracker.HookForegroundEvents(_winEventCallback);
        }

        _discoveryTimer.Interval = TimeSpan.FromMilliseconds(200);
        _discoveryTimer.Start();
        TickDiscovery();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _discoveryTimer.Stop();
        _toastTimer.Stop();
        ToastPopup.IsOpen = false;

        WindowTracker.UnhookEvents(_processHook);
        _processHook = 0;
        _hookedProcessId = 0;

        WindowTracker.UnhookEvents(_foregroundHook);
        _foregroundHook = 0;

        if (_pinned && _targetHwnd != 0)
        {
            _runner.Pin(_targetHwnd, false);
        }

        RestoreOfficialToolWindows();
        base.OnClosed(e);
    }

    private void EnsureProcessHook(uint processId)
    {
        if (processId == 0 || _hookedProcessId == processId) return;
        WindowTracker.UnhookEvents(_processHook);
        _processHook = WindowTracker.HookProcessEvents(processId, _winEventCallback);
        _hookedProcessId = processId;
    }

    private void TickDiscovery()
    {
        if (_isClosed) return;

        var windows = _runner.FindWindows(_targetHwnd != 0 && WindowTracker.IsValidWindow(_targetHwnd) ? _targetHwnd : 0);
        if (!_showOfficialBar)
        {
            SuppressToolWindows(windows.ToolWindows);
        }

        if (windows.DisplayWindow != 0)
        {
            if (_targetHwnd != windows.DisplayWindow)
            {
                _targetHwnd = windows.DisplayWindow;
                _lastLayout = null;
                EnsureProcessHook(WindowTracker.GetWindowProcessId(_targetHwnd));
                _discoveryTimer.Interval = TimeSpan.FromMilliseconds(600);
            }
            SyncPosition(forceZOrder: false);
        }
        else if (_targetHwnd != 0 && !WindowTracker.IsValidWindow(_targetHwnd))
        {
            _targetHwnd = 0;
            _lastLayout = null;
            if (IsVisible)
            {
                ToastPopup.IsOpen = false;
                Hide();
            }
        }
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_isClosed || idObject != WindowTracker.ObjIdWindow || idChild != WindowTracker.ChildIdSelf)
            return;

        switch (eventType)
        {
            case WindowTracker.EventObjectLocationChange:
                if (hwnd == _targetHwnd)
                    SyncPosition(forceZOrder: false);
                break;

            case WindowTracker.EventSystemMoveSizeEnd:
            case WindowTracker.EventSystemMinimizeStart:
            case WindowTracker.EventSystemMinimizeEnd:
                if (hwnd == _targetHwnd)
                    SyncPosition(forceZOrder: true);
                break;

            case WindowTracker.EventSystemForeground:
                if (_targetHwnd != 0)
                    SyncPosition(forceZOrder: true, forceTopOfTarget: hwnd == _targetHwnd);
                break;

            case WindowTracker.EventObjectShow:
                if (!_showOfficialBar && hwnd != _targetHwnd && hwnd != _dockHwnd && _targetHwnd != 0)
                {
                    var windows = _runner.FindWindows(_targetHwnd);
                    SuppressToolWindows(windows.ToolWindows);
                }
                break;

            case WindowTracker.EventObjectDestroy:
                if (hwnd == _targetHwnd)
                {
                    _targetHwnd = 0;
                    _lastLayout = null;
                    if (IsVisible)
                    {
                        ToastPopup.IsOpen = false;
                        Hide();
                    }
                }
                break;
        }
    }

    private void SyncPosition(bool forceZOrder, bool forceTopOfTarget = false)
    {
        if (_isClosed || _inSync || _dockHwnd == 0) return;

        _inSync = true;
        try
        {
            var barWidthDip = _collapsed ? CollapsedWidthDip : ExpandedWidthDip;
            if (!WindowTracker.TryComputeDockSync(_targetHwnd, _dockHwnd, barWidthDip, out var layout))
            {
                if (IsVisible)
                {
                    ToastPopup.IsOpen = false;
                    Hide();
                }
                return;
            }

            if (_currentSide != layout.Side)
            {
                _currentSide = layout.Side;
                ApplySideAppearance(layout.Side);
            }

            if (!IsVisible)
            {
                // Position before Show and re-sync after so the dock never flashes at (0,0).
                WindowTracker.ApplyDockPlacement(_targetHwnd, _dockHwnd, layout, _pinned, forceTopOfTarget);
                Show();
                WindowTracker.ApplyDockPlacement(_targetHwnd, _dockHwnd, layout, _pinned, forceTopOfTarget: true);
                _lastLayout = layout;
            }
            else if (forceZOrder || _lastLayout != layout)
            {
                WindowTracker.ApplyDockPlacement(_targetHwnd, _dockHwnd, layout, _pinned, forceTopOfTarget);
                _lastLayout = layout;
            }
        }
        finally
        {
            _inSync = false;
        }
    }

    private void ApplySideAppearance(DockSide side)
    {
        switch (side)
        {
            case DockSide.Right:
                DockRoot.CornerRadius = new CornerRadius(0, 8, 8, 0);
                DockRoot.BorderThickness = new Thickness(0, 1, 1, 1);
                ToastPopup.Placement = PlacementMode.Left;
                ToastPopup.HorizontalOffset = -8;
                BtnCollapse.Content = "\uE76B";
                CollapsedGlyph.Text = "\uE76C";
                break;
            case DockSide.Left:
                DockRoot.CornerRadius = new CornerRadius(8, 0, 0, 8);
                DockRoot.BorderThickness = new Thickness(1, 1, 0, 1);
                ToastPopup.Placement = PlacementMode.Right;
                ToastPopup.HorizontalOffset = 8;
                BtnCollapse.Content = "\uE76C";
                CollapsedGlyph.Text = "\uE76B";
                break;
            case DockSide.OverlayRight:
                DockRoot.CornerRadius = new CornerRadius(8, 0, 0, 8);
                DockRoot.BorderThickness = new Thickness(1, 1, 0, 1);
                ToastPopup.Placement = PlacementMode.Left;
                ToastPopup.HorizontalOffset = -8;
                BtnCollapse.Content = "\uE76C";
                CollapsedGlyph.Text = "\uE76B";
                break;
        }
    }

    private void SuppressToolWindows(IReadOnlyList<nint> toolWindows)
    {
        foreach (var hwnd in toolWindows)
        {
            if (hwnd == 0 || hwnd == _targetHwnd || hwnd == _dockHwnd) continue;
            WindowTracker.SetToolWindowVisible(hwnd, false);
            _hiddenToolWindows.Add(hwnd);
        }
    }

    private void RestoreOfficialToolWindows()
    {
        foreach (var hwnd in _hiddenToolWindows)
        {
            WindowTracker.SetToolWindowVisible(hwnd, true);
        }
        _hiddenToolWindows.Clear();
    }

    private void ShowDockToast(string message, bool isError = false)
    {
        if (!IsVisible)
        {
            _onFallbackToast(message);
            return;
        }

        ToastBorder.Background = (Brush)FindResource(isError ? "AppDangerBgBrush" : "AppCardBrush");
        ToastBorder.BorderBrush = (Brush)FindResource(isError ? "AppDangerFgBrush" : "AppCardBorderBrush");
        ToastText.Foreground = (Brush)FindResource(isError ? "AppDangerFgBrush" : "AppTextPrimaryBrush");
        ToastText.Text = message;
        ToastPopup.IsOpen = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ToggleCollapse_Click(object sender, RoutedEventArgs e)
    {
        _collapsed = !_collapsed;
        ExpandedPanel.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapsedPanel.Visibility = _collapsed ? Visibility.Visible : Visibility.Collapsed;
        _lastLayout = null;
        SyncPosition(forceZOrder: true);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DockRoot.BorderBrush = (Brush)FindResource("AppAccentBrush");
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        DockRoot.BorderBrush = (Brush)FindResource("AppCardBorderBrush");
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        DockRoot.BorderBrush = (Brush)FindResource("AppCardBorderBrush");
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
                ShowDockToast(await _runner.SendFileAsync(file));
            }
            catch (Exception ex)
            {
                ShowDockToast(ex.Message, isError: true);
            }
        }
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (e.Source is not Button button || button.Tag is not string action) return;

        switch (action)
        {
            case "pin":
            {
                var nextPinned = !_pinned;
                if (_targetHwnd == 0 || !_runner.Pin(_targetHwnd, nextPinned))
                {
                    ShowDockToast("无法切换窗口置顶", isError: true);
                    return;
                }
                _pinned = nextPinned;
                Topmost = _pinned;
                BtnPin.Content = _pinned ? "\uE77A" : "\uE718";
                BtnPin.ToolTip = _pinned ? "取消置顶" : "窗口置顶";
                BtnPin.Background = _pinned ? (Brush)FindResource("AppInfoBgBrush") : Brushes.Transparent;
                BtnPin.Foreground = _pinned ? (Brush)FindResource("AppAccentBrush") : (Brush)FindResource("AppTextPrimaryBrush");
                SyncPosition(forceZOrder: true);
                ShowDockToast(_pinned ? "模拟器窗口已置顶" : "已取消置顶");
                return;
            }
            case "official":
                _showOfficialBar = !_showOfficialBar;
                BtnOfficialBar.Background = _showOfficialBar ? (Brush)FindResource("AppInfoBgBrush") : Brushes.Transparent;
                BtnOfficialBar.Foreground = _showOfficialBar ? (Brush)FindResource("AppAccentBrush") : (Brush)FindResource("AppTextPrimaryBrush");
                if (_showOfficialBar)
                {
                    RestoreOfficialToolWindows();
                    ShowDockToast("已显示官方侧边栏（再次点击可隐藏）");
                }
                else
                {
                    var windows = _runner.FindWindows(_targetHwnd);
                    SuppressToolWindows(windows.ToolWindows);
                    ShowDockToast("已隐藏官方侧边栏");
                }
                return;
            case "main":
                _onShowMainWindow();
                return;
        }

        button.IsEnabled = false;
        try
        {
            switch (action)
            {
                case "file":
                    var picker = new OpenFileDialog { Multiselect = true };
                    // Omit owner because this window uses WS_EX_NOACTIVATE.
                    if (picker.ShowDialog() == true)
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
                    ShowDockToast("已复制截屏并保存至 screenshots/" + Path.GetFileName(path));
                    break;
                default:
                    await _runner.ShortcutAsync(action, action == "paste" ? Clipboard.GetText() : "");
                    if (action == "rotate")
                    {
                        await Task.Delay(250);
                        SyncPosition(forceZOrder: true);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowDockToast(ex.Message, isError: true);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}
