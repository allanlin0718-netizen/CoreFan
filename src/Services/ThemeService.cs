using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace CoreFan.Services;

public static class ThemeService
{
    public static bool IsLightTheme { get; private set; }

    public static event Action<bool>? ThemeChanged;

    public static void ApplyTheme(bool isLight)
    {
        IsLightTheme = isLight;
        var res = System.Windows.Application.Current?.Resources;
        if (res is null)
            return;

        if (!isLight)
        {
            // 🌙 夜间模式（清淡低饱和石墨灰 + 雾钢蓝）
            SetBrush(res, "BgPrimary", "#13161B");
            SetBrush(res, "BgCard", "#1A1E25");
            SetBrush(res, "BgCardHover", "#20252E");
            SetBrush(res, "BgSubtle", "#151920");
            SetBrush(res, "BgCardItem", "#191E27");
            SetBrush(res, "BgCardItemHover", "#1F2530");
            SetBrush(res, "BgCardItemSelected", "#202A36");
            SetBrush(res, "BgInput", "#14171D");
            SetBrush(res, "BgPopup", "#1B2028");
            SetBrush(res, "BgBadge", "#20252F");

            SetBrush(res, "BorderBrushSubtle", "#262C36");
            SetBrush(res, "BorderSubtleInner", "#242A34");
            SetBrush(res, "BorderCardItem", "#262D38");
            SetBrush(res, "BorderCardItemHover", "#323B49");
            SetBrush(res, "BorderInput", "#2C3340");
            SetBrush(res, "BorderPopup", "#313947");
            SetBrush(res, "BorderBadge", "#2B323F");
            SetBrush(res, "BorderBrushActive", "#5C7D99");

            SetBrush(res, "TextPrimary", "#E6ECF2");
            SetBrush(res, "TextBody", "#CBD4DF");
            SetBrush(res, "TextSectionLabel", "#94A3B8");
            SetBrush(res, "TextSubMetric", "#A9BCD0");
            SetBrush(res, "TextSecondary", "#8A94A2");
            SetBrush(res, "TextMuted", "#646F7E");
            SetBrush(res, "TextBadge", "#A0ACB9");

            SetBrush(res, "AccentCpu", "#7CA1C2");
            SetBrush(res, "AccentGpu", "#7CA1C2");
            SetBrush(res, "AccentMem", "#849BB3");
            SetBrush(res, "AccentBar", "#728FA9");
            SetBrush(res, "ProgressTrack", "#242A34");
            SetBrush(res, "AccentWarn", "#D4AF73");
            SetBrush(res, "AccentDanger", "#D67E7E");

            SetBrush(res, "PillBtnBg", "#20252F");
            SetBrush(res, "PillBtnHover", "#272E3A");
            SetBrush(res, "PillBtnPressed", "#1C212A");
            SetBrush(res, "PillBtnBorder", "#2D3440");
            SetBrush(res, "PillBtnFg", "#C6D0DC");
            SetBrush(res, "PillBtnFgHover", "#E6ECF2");

            SetBrush(res, "RadioTrackBg", "#12151A");
            SetBrush(res, "RadioTrackBorder", "#1F242D");
            SetBrush(res, "RadioHoverBg", "#1C2129");
            SetBrush(res, "RadioHoverFg", "#D8E0E8");
            SetBrush(res, "RadioCheckedBg", "#27313E");
            SetBrush(res, "RadioCheckedBorder", "#354354");
            SetBrush(res, "RadioCheckedFg", "#ECF2F8");

            SetBrush(res, "WindowOuterBorder", "#282F3A");
            SetBrush(res, "ScrollThumbBrush", "#343D4B");
            SetBrush(res, "ScrollThumbHoverBrush", "#495668");
            SetBrush(res, "CaptionBtnHoverBg", "#232934");

            SetBrush(res, "BrandBadgeBg", "#1F252F");
            SetBrush(res, "BrandBadgeBorder", "#2F3846");
            SetBrush(res, "BrandBadgeFg", "#9AB0C6");

            SetBrush(res, "ClipStageBg", "#11141A");
            SetBrush(res, "ClipFooterBg", "#171C24");

            SetBrush(res, "ComboItemHoverBg", "#252C37");
            SetBrush(res, "ComboItemSelectedBg", "#2A3644");
            SetBrush(res, "ComboItemSelectedFg", "#EDF2F7");

            SetBrush(res, "WarningBannerBg", "#292115");
            SetBrush(res, "WarningBannerBorder", "#7A5A2B");
            SetBrush(res, "WarningBannerFg", "#E2C693");
        }
        else
        {
            // ☀ 白天模式（清爽宣纸灰白 + 低饱和雾蓝）
            SetBrush(res, "BgPrimary", "#F2F4F8");
            SetBrush(res, "BgCard", "#FFFFFF");
            SetBrush(res, "BgCardHover", "#F7F9FC");
            SetBrush(res, "BgSubtle", "#F4F6FA");
            SetBrush(res, "BgCardItem", "#FFFFFF");
            SetBrush(res, "BgCardItemHover", "#EEF2F7");
            SetBrush(res, "BgCardItemSelected", "#E4EEF8");
            SetBrush(res, "BgInput", "#FFFFFF");
            SetBrush(res, "BgPopup", "#FFFFFF");
            SetBrush(res, "BgBadge", "#EDF1F6");

            SetBrush(res, "BorderBrushSubtle", "#E1E6EE");
            SetBrush(res, "BorderSubtleInner", "#E6ECF2");
            SetBrush(res, "BorderCardItem", "#DCE3EC");
            SetBrush(res, "BorderCardItemHover", "#C2CEDC");
            SetBrush(res, "BorderInput", "#CFD7E2");
            SetBrush(res, "BorderPopup", "#CBD4E0");
            SetBrush(res, "BorderBadge", "#DAE2EC");
            SetBrush(res, "BorderBrushActive", "#5B82A6");

            SetBrush(res, "TextPrimary", "#1E2631");
            SetBrush(res, "TextBody", "#344152");
            SetBrush(res, "TextSectionLabel", "#5C6B7D");
            SetBrush(res, "TextSubMetric", "#47698A");
            SetBrush(res, "TextSecondary", "#6D7A8A");
            SetBrush(res, "TextMuted", "#8894A4");
            SetBrush(res, "TextBadge", "#4F5E70");

            SetBrush(res, "AccentCpu", "#567FA3");
            SetBrush(res, "AccentGpu", "#567FA3");
            SetBrush(res, "AccentMem", "#6384A3");
            SetBrush(res, "AccentBar", "#668CAE");
            SetBrush(res, "ProgressTrack", "#E3E8F0");
            SetBrush(res, "AccentWarn", "#B5791E");
            SetBrush(res, "AccentDanger", "#C24646");

            SetBrush(res, "PillBtnBg", "#F4F6FA");
            SetBrush(res, "PillBtnHover", "#E8EEF5");
            SetBrush(res, "PillBtnPressed", "#DCE4EE");
            SetBrush(res, "PillBtnBorder", "#D2DBE6");
            SetBrush(res, "PillBtnFg", "#384554");
            SetBrush(res, "PillBtnFgHover", "#1B232E");

            SetBrush(res, "RadioTrackBg", "#EAEFF5");
            SetBrush(res, "RadioTrackBorder", "#E1E7F0");
            SetBrush(res, "RadioHoverBg", "#E1E8F0");
            SetBrush(res, "RadioHoverFg", "#24303F");
            SetBrush(res, "RadioCheckedBg", "#FFFFFF");
            SetBrush(res, "RadioCheckedBorder", "#D5DEE9");
            SetBrush(res, "RadioCheckedFg", "#1D354E");

            SetBrush(res, "WindowOuterBorder", "#CFD7E3");
            SetBrush(res, "ScrollThumbBrush", "#CBD4E1");
            SetBrush(res, "ScrollThumbHoverBrush", "#AAB7C8");
            SetBrush(res, "CaptionBtnHoverBg", "#E4EAF1");

            SetBrush(res, "BrandBadgeBg", "#E8EFF7");
            SetBrush(res, "BrandBadgeBorder", "#CEDAE7");
            SetBrush(res, "BrandBadgeFg", "#3B5B7A");

            SetBrush(res, "ClipStageBg", "#E6ECF2");
            SetBrush(res, "ClipFooterBg", "#F3F6FA");

            SetBrush(res, "ComboItemHoverBg", "#EEF2F7");
            SetBrush(res, "ComboItemSelectedBg", "#DCE8F5");
            SetBrush(res, "ComboItemSelectedFg", "#1C354E");

            SetBrush(res, "WarningBannerBg", "#FDF6E7");
            SetBrush(res, "WarningBannerBorder", "#E2C48A");
            SetBrush(res, "WarningBannerFg", "#7C5416");
        }

        ThemeChanged?.Invoke(isLight);
    }

    public static void ApplyWindowTitleBarTheme(Window window, bool isLight)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int useDark = isLight ? 0 : 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
        }
        catch { }
    }

    private static void SetBrush(ResourceDictionary dict, string key, string hex)
    {
        var color = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        dict[key] = brush;
    }

    public static WpfBrush FrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(WpfColor.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
