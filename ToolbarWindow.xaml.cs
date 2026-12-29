using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiteDroid.Services;
using Microsoft.Win32;

namespace LiteDroid;

public partial class ToolbarWindow : Window
{
    private const int MaxConsecutiveFollowFailures = 5;

    private readonly EmulatorRunner _runner;
    private readonly Action<string> _toast;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _detached;
    private int _followFailures;
    private nint _target;

    internal ToolbarWindow(EmulatorRunner runner, Action<string> toast)
    {
        InitializeComponent();
        _runner = runner;
        _toast = toast;
        _timer.Tick += (_, _) => Follow();
    }

    internal void Start()
    {
        _followFailures = 0;
        _timer.Start();
        Follow();
    }

    private void Follow()
    {
        try
        {
            _target = _runner.FindWindow();
            var handle = new WindowInteropHelper(this).EnsureHandle();
            var visible = WindowTracker.Track(_target, handle, _detached, Topmost);
            if (visible && !IsVisible)
            {
                Show();
                // Re-sync after Show so the HWND has its real rendered size and won't flash at (0,0).
                WindowTracker.Track(_target, handle, _detached, Topmost);
            }
            if (!visible && IsVisible) Hide();
            _followFailures = 0;
        }
        catch (Exception ex)
        {
            _followFailures++;
            if (_followFailures >= MaxConsecutiveFollowFailures)
            {
                _timer.Stop();
                _toast("工具栏定位失败：" + ex.Message);
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        if (Topmost) _runner.Pin(_target, false);
        base.OnClosed(e);
    }

    private void Grip_Down(object sender, MouseButtonEventArgs e)
    {
        _detached = e.ClickCount == 1;
        if (_detached && e.LeftButton == MouseButtonState.Pressed) DragMove();
        else Follow();
    }

    private async Task SendAsync(string[] paths)
    {
        foreach (var file in paths.Where(File.Exists))
        {
            try { _toast(await _runner.SendFileAsync(file)); }
            catch (Exception ex) { _toast(ex.Message); }
        }
    }

    private async void Files_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) await SendAsync(files);
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (e.Source is not Button button || button.Tag is not string action) return;
        button.IsEnabled = false;
        try
        {
            switch (action)
            {
                case "fold":
                    var expand = Tools.Visibility != Visibility.Visible;
                    Tools.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                    button.Content = expand ? "\uE70E" : "\uE70D";
                    Follow();
                    break;
                case "pin":
                    if (!_runner.Pin(_target, !Topmost)) throw new IOException("无法切换置顶");
                    Topmost = !Topmost;
                    button.Content = Topmost ? "\uE77A" : "\uE718";
                    button.ToolTip = Topmost ? "取消置顶" : "模拟器窗口置顶";
                    break;
                case "file":
                    var picker = new OpenFileDialog { Multiselect = true };
                    if (picker.ShowDialog(this) == true) await SendAsync(picker.FileNames);
                    break;
                case "shot":
                    var path = await _runner.ScreenshotAsync();
                    using (var stream = File.OpenRead(path))
                    {
                        var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                        Clipboard.SetImage(image);
                    }
                    _toast("已复制截屏并保存至 screenshots/" + Path.GetFileName(path));
                    break;
                default:
                    await _runner.ShortcutAsync(action, action == "paste" ? Clipboard.GetText() : "");
                    break;
            }
        }
        catch (Exception ex) { _toast(ex.Message); }
        finally { button.IsEnabled = true; }
    }
}
