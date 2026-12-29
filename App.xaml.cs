using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace PlayEmulatorLauncher;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ApplyAdaptivePalette(IsDarkTheme());

        SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category == UserPreferenceCategory.General)
            {
                Dispatcher.Invoke(() => ApplyAdaptivePalette(IsDarkTheme()));
            }
        };
    }

    private static bool IsDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            if (value is int intVal)
            {
                return intVal == 0;
            }
        }
        catch
        {
            // Default to light theme if registry key cannot be read.
        }
        return false;
    }

    private void ApplyAdaptivePalette(bool dark)
    {
        void SetBrush(string key, string hex)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            Resources[key] = new SolidColorBrush(color);
        }

        if (dark)
        {
            SetBrush("AppMicaBrush", "#202020");
            SetBrush("AppNavBrush", "#1C1C1C");
            SetBrush("AppCardBrush", "#2B2B2B");
            SetBrush("AppCardBorderBrush", "#18FFFFFF");
            SetBrush("AppSubtleBrush", "#12FFFFFF");
            SetBrush("AppTextPrimaryBrush", "#FFFFFF");
            SetBrush("AppTextSecondaryBrush", "#C5C5C5");
            SetBrush("AppTextTertiaryBrush", "#9E9E9E");
            SetBrush("AppAccentBrush", "#60CDFF");
            SetBrush("AppAccentTextBrush", "#000000");
            SetBrush("AppSuccessBgBrush", "#243D23");
            SetBrush("AppSuccessFgBrush", "#6CCB5F");
            SetBrush("AppWarnBgBrush", "#433519");
            SetBrush("AppWarnFgBrush", "#FCE100");
            SetBrush("AppDangerBgBrush", "#442726");
            SetBrush("AppDangerFgBrush", "#FF99A4");
            SetBrush("AppInfoBgBrush", "#1D3649");
            SetBrush("AppInfoFgBrush", "#60CDFF");
            SetBrush("AppLogBgBrush", "#181818");
            SetBrush("AppDropBgBrush", "#262626");
        }
        else
        {
            SetBrush("AppMicaBrush", "#F3F3F3");
            SetBrush("AppNavBrush", "#EEEEEE");
            SetBrush("AppCardBrush", "#FFFFFF");
            SetBrush("AppCardBorderBrush", "#12000000");
            SetBrush("AppSubtleBrush", "#0C000000");
            SetBrush("AppTextPrimaryBrush", "#1A1A1A");
            SetBrush("AppTextSecondaryBrush", "#5D5D5D");
            SetBrush("AppTextTertiaryBrush", "#767676");
            SetBrush("AppAccentBrush", "#0067C0");
            SetBrush("AppAccentTextBrush", "#FFFFFF");
            SetBrush("AppSuccessBgBrush", "#DFF6DD");
            SetBrush("AppSuccessFgBrush", "#0F7B0F");
            SetBrush("AppWarnBgBrush", "#FFF4CE");
            SetBrush("AppWarnFgBrush", "#9D5D00");
            SetBrush("AppDangerBgBrush", "#FDE7E9");
            SetBrush("AppDangerFgBrush", "#C42B1C");
            SetBrush("AppInfoBgBrush", "#E5F1FB");
            SetBrush("AppInfoFgBrush", "#005A9E");
            SetBrush("AppLogBgBrush", "#FAFAFA");
            SetBrush("AppDropBgBrush", "#FBFBFB");
        }
    }
}
