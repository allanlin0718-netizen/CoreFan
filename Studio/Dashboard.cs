using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CoreFan.Models;

namespace AxisStudio;

public partial class MainWindow
{
    private readonly Trend[] _trends = [new("CPU 温度", "°C"), new("GPU 温度", "°C"),
        new("内存占用", "%"), new("帧率", " FPS")];
    private readonly Trend _fanTrend = new("风扇转速", " RPM");
    private string? _trendFan;

    private void OnNavigate(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents) Navigate();
    }

    private void Navigate()
    {
        foreach (var (tab, view) in new (RadioButton, FrameworkElement)[] {
            (MonitorNav, MonitorPage), (FanNav, FanPage), (RecordNav, RecordPage), (SettingsNav, SettingsPage) })
        {
            bool selected = tab.IsChecked == true;
            view.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            if (selected) TitleText.Text = tab.Tag.ToString();
        }
        Modes.Visibility = MonitorNav.IsChecked == true || FanNav.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;
        Body.ScrollToTop();
        ShowTrend();
    }

    private void OnToggleRail(object sender, RoutedEventArgs e) =>
        Rail.Visibility = Rail.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private void OnMetricChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents) ShowTrend();
    }

    private void ShowTrend()
    {
        var trend = _trends[GpuTab.IsChecked == true ? 1 : MemTab.IsChecked == true ? 2 : FpsTab.IsChecked == true ? 3 : 0];
        TrendTitle.Text = trend.Title;
        History.Draw(trend.Samples);
        string Format(double? value) => value is double n ? $"{n:0.#}{trend.Unit}" : "—";
        Current.Text = Format(trend.Current);
        Low.Text = Format(trend.Samples.Min());
        High.Text = Format(trend.Samples.Max());
        Mean.Text = Format(trend.Samples.Average());
    }

    private void UpdateTrends(HardwareSnapshot snap)
    {
        double? memory = snap.MemLoadPercent;
        if (memory == null && snap.MemUsedGB is float used && snap.MemTotalGB is > 0)
            memory = 100.0 * used / snap.MemTotalGB.Value;
        _trends[0].Add(snap.CpuTempC);
        _trends[1].Add(snap.GpuTempC);
        _trends[2].Add(memory);
        _trends[3].Add(snap.Fps.IsEtwActive ? snap.Fps.Fps : null);
        CpuSparkline.Draw(_trends[0].Samples);
        GpuSparkline.Draw(_trends[1].Samples);
        MemSparkline.Draw(_trends[2].Samples);
        var fan = snap.Fans.FirstOrDefault(f => f.ControlId == _selectedControlId)
                  ?? snap.Fans.FirstOrDefault(f => f.Rpm.HasValue);
        if (fan?.ControlId != _trendFan)
        {
            _trendFan = fan?.ControlId;
            _fanTrend.Samples.Clear();
        }
        _fanTrend.Add(fan?.Rpm);
        FanSparkline.Draw(_fanTrend.Samples);
        FanRpm.Text = fan?.Rpm is float rpm ? $"{rpm:0} RPM" : "— RPM";
        FanRpm.ToolTip = fan?.DisplayName;
        BoardTemps.Text = string.Join("    ", snap.MotherboardTemps.Select(t => $"{t.Name}  {t.TempC:0}°C"));
        ShowTrend();
    }
}

public sealed class TrendChart : FrameworkElement
{
    public bool Detailed { get; set; }
    private IReadOnlyList<double?> _samples = Array.Empty<double?>();

    public void Draw(IReadOnlyList<double?> samples)
    {
        _samples = samples;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth - 8, height = ActualHeight - 12;
        if (width < 1 || height < 1) return;
        if (Detailed)
        {
            var gridPen = new Pen((Brush)FindResource("Line"), 1);
            for (int i = 0; i <= 4; ++i)
                dc.DrawLine(gridPen, new Point(4, 6 + i * height / 4), new Point(width + 4, 6 + i * height / 4));
        }
        if (_samples.Min() is not double min || _samples.Max() is not double max)
        {
            if (Detailed)
            {
                var msg = new FormattedText("等待传感器数据", CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), 14,
                    (Brush)FindResource("Muted"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(msg, new Point((ActualWidth - msg.Width) / 2, (ActualHeight - msg.Height) / 2 - 16));
            }
            return;
        }
        var ink = (Brush)FindResource("Accent");
        var pen = new Pen(ink, Detailed ? 1.9 : 1.4);
        double center = (max + min) / 2, range = Math.Max(6, (max - min) * 1.2);
        Point? previous = null;
        for (int i = 0; i < _samples.Count; i++)
        {
            if (_samples[i] is not double sample)
            {
                previous = null; // Leave gaps when the sensor is unavailable.
                continue;
            }
            Point pt = new(4 + (60 - _samples.Count + i) * width / 59,
                           6 + height * (.5 - (sample - center) / range));
            if (previous is Point from) dc.DrawLine(pen, from, pt);
            if (i == _samples.Count - 1 || previous == null)
            {
                double radius = Detailed ? 2.8 : 1.4;
                dc.DrawEllipse(ink, null, pt, radius, radius);
            }
            previous = pt;
        }
    }
}
