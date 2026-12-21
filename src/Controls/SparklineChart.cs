using System.Windows;
using System.Windows.Media;
using CoreFan.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;

namespace CoreFan.Controls;

public sealed class SparklineChart : FrameworkElement
{
    private readonly List<double> _values = new(64);
    private const int MaxSamples = 60;

    public static readonly DependencyProperty AccentColorProperty =
        DependencyProperty.Register(
            nameof(AccentColor),
            typeof(WpfColor),
            typeof(SparklineChart),
            new FrameworkPropertyMetadata(WpfColor.FromRgb(120, 154, 184), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinValueProperty =
        DependencyProperty.Register(
            nameof(MinValue),
            typeof(double),
            typeof(SparklineChart),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxValueProperty =
        DependencyProperty.Register(
            nameof(MaxValue),
            typeof(double),
            typeof(SparklineChart),
            new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public WpfColor AccentColor
    {
        get => (WpfColor)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public double MinValue
    {
        get => (double)GetValue(MinValueProperty);
        set => SetValue(MinValueProperty, value);
    }

    public double MaxValue
    {
        get => (double)GetValue(MaxValueProperty);
        set => SetValue(MaxValueProperty, value);
    }

    public void AddSample(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return;
        _values.Add(value);
        while (_values.Count > MaxSamples)
            _values.RemoveAt(0);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        bool isLight = ThemeService.IsLightTheme;

        // Subtle background
        var bgBrush = new SolidColorBrush(isLight
            ? WpfColor.FromArgb(14, 15, 23, 42)
            : WpfColor.FromArgb(20, 255, 255, 255));
        bgBrush.Freeze();
        dc.DrawRoundedRectangle(bgBrush, null, new Rect(0, 0, w, h), 6, 6);

        // Subtle horizontal mid-line
        var gridPen = new WpfPen(new SolidColorBrush(isLight
            ? WpfColor.FromArgb(28, 100, 116, 139)
            : WpfColor.FromArgb(18, 255, 255, 255)), 1);
        gridPen.DashStyle = DashStyles.Dash;
        gridPen.Freeze();
        dc.DrawLine(gridPen, new WpfPoint(0, h * 0.5), new WpfPoint(w, h * 0.5));

        if (_values.Count < 2) return;

        double min = MinValue;
        double max = Math.Max(MaxValue, min + 1);
        double padY = 4;
        double usableH = Math.Max(1, h - padY * 2);

        var lineGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();

        double stepX = w / (MaxSamples - 1);
        double startOffset = (MaxSamples - _values.Count) * stepX;

        WpfPoint GetPoint(int idx)
        {
            double x = startOffset + idx * stepX;
            double norm = Math.Clamp((_values[idx] - min) / (max - min), 0, 1);
            double y = padY + (1.0 - norm) * usableH;
            return new WpfPoint(x, y);
        }

        using (var ctx = lineGeo.Open())
        {
            var first = GetPoint(0);
            ctx.BeginFigure(first, false, false);
            for (int i = 1; i < _values.Count; i++)
                ctx.LineTo(GetPoint(i), true, true);
        }
        lineGeo.Freeze();

        using (var ctx = fillGeo.Open())
        {
            var first = GetPoint(0);
            var last = GetPoint(_values.Count - 1);
            ctx.BeginFigure(new WpfPoint(first.X, h), true, true);
            ctx.LineTo(first, false, false);
            for (int i = 1; i < _values.Count; i++)
                ctx.LineTo(GetPoint(i), false, false);
            ctx.LineTo(new WpfPoint(last.X, h), false, false);
        }
        fillGeo.Freeze();

        var c = isLight ? WpfColor.FromRgb(86, 127, 163) : AccentColor;
        var fillBrush = new LinearGradientBrush(
            WpfColor.FromArgb(isLight ? (byte)40 : (byte)52, c.R, c.G, c.B),
            WpfColor.FromArgb(0, c.R, c.G, c.B),
            new WpfPoint(0, 0),
            new WpfPoint(0, 1));
        fillBrush.Freeze();

        var strokePen = new WpfPen(new SolidColorBrush(c), 1.6)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        strokePen.Freeze();

        dc.DrawGeometry(fillBrush, null, fillGeo);
        dc.DrawGeometry(null, strokePen, lineGeo);

        // Live trailing dot
        var endPt = GetPoint(_values.Count - 1);
        var dotBrush = new SolidColorBrush(c);
        dotBrush.Freeze();
        dc.DrawEllipse(dotBrush, null, endPt, 2.5, 2.5);
    }
}
