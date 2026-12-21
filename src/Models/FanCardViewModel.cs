using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using CoreFan.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace CoreFan.Models;

public sealed class FanCardViewModel : INotifyPropertyChanged
{
    private static readonly WpfBrush DarkControlledBg = Freeze(new SolidColorBrush(WpfColor.FromRgb(35, 46, 58)));
    private static readonly WpfBrush DarkAutoBg = Freeze(new SolidColorBrush(WpfColor.FromRgb(31, 36, 45)));
    private static readonly WpfBrush DarkControlledFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(166, 190, 212)));
    private static readonly WpfBrush DarkAutoFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(138, 148, 162)));
    private static readonly WpfBrush DarkAccent = Freeze(new SolidColorBrush(WpfColor.FromRgb(120, 154, 184)));

    private static readonly WpfBrush LightControlledBg = Freeze(new SolidColorBrush(WpfColor.FromRgb(220, 233, 246)));
    private static readonly WpfBrush LightAutoBg = Freeze(new SolidColorBrush(WpfColor.FromRgb(236, 240, 246)));
    private static readonly WpfBrush LightControlledFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(34, 76, 115)));
    private static readonly WpfBrush LightAutoFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(94, 107, 122)));
    private static readonly WpfBrush LightAccent = Freeze(new SolidColorBrush(WpfColor.FromRgb(92, 132, 168)));

    private string _displayName = string.Empty;
    private string _statusText = string.Empty;
    private WpfBrush _statusBg = DarkAutoBg;
    private WpfBrush _statusFg = DarkAutoFg;
    private string _rpmText = "-- RPM";
    private string _pwmText = "--%";
    private double _pwmValue;
    private WpfBrush _accentBrush = DarkAccent;
    private bool _isSoftwareControlled;

    public string ControlId { get; }

    public FanCardViewModel(FanChannelStatus initial)
    {
        ControlId = initial.ControlId;
        UpdateFrom(initial);
    }

    public string DisplayName { get => _displayName; private set => SetField(ref _displayName, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public WpfBrush StatusBg { get => _statusBg; private set => SetField(ref _statusBg, value); }
    public WpfBrush StatusFg { get => _statusFg; private set => SetField(ref _statusFg, value); }
    public string RpmText { get => _rpmText; private set => SetField(ref _rpmText, value); }
    public string PwmText { get => _pwmText; private set => SetField(ref _pwmText, value); }
    public double PwmValue { get => _pwmValue; private set => SetField(ref _pwmValue, value); }
    public WpfBrush AccentBrush { get => _accentBrush; private set => SetField(ref _accentBrush, value); }

    public void UpdateFrom(FanChannelStatus fan)
    {
        _isSoftwareControlled = fan.IsSoftwareControlled;
        DisplayName = fan.DisplayName;
        string autoLabel = fan.IsGpuFan ? "VBIOS 自动" : "BIOS 自动";
        StatusText = !fan.HasControl ? "仅监控" : (fan.IsSoftwareControlled ? "软件接管" : autoLabel);
        RpmText = fan.Rpm.HasValue ? $"{fan.Rpm.Value:0} RPM" : "-- RPM";

        float? pwm = fan.TargetPwmPercent ?? fan.CurrentPwmPercent;
        PwmText = pwm.HasValue ? $"{pwm.Value:0}%" : "--%";
        PwmValue = Math.Clamp(pwm ?? 0, 0, 100);
        RefreshTheme();
    }

    public void RefreshTheme()
    {
        bool isLight = ThemeService.IsLightTheme;
        if (isLight)
        {
            StatusBg = _isSoftwareControlled ? LightControlledBg : LightAutoBg;
            StatusFg = _isSoftwareControlled ? LightControlledFg : LightAutoFg;
            AccentBrush = LightAccent;
        }
        else
        {
            StatusBg = _isSoftwareControlled ? DarkControlledBg : DarkAutoBg;
            StatusFg = _isSoftwareControlled ? DarkControlledFg : DarkAutoFg;
            AccentBrush = DarkAccent;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    private static WpfBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
