using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CoreFan.Models;
using CoreFan.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace CoreFan.Controls;

public sealed class FanCurveEditor : FrameworkElement
{
    private const double MinTemp = 20.0;
    private const double MaxTemp = 100.0;
    private const double MinPwm = 0.0;
    private const double MaxPwm = 100.0;

    private const double MarginLeft = 42;
    private const double MarginRight = 16;
    private const double MarginTop = 25;
    private const double MarginBottom = 26;
    private const double PointHitRadius = 11;

    private List<CurvePoint> _points = FanChannelConfig.DefaultBalancedCurve();
    private int _dragIndex = -1;
    private int _hoverIndex = -1;
    private bool _isReadOnly = true;
    private double? _liveTempC;
    private double? _liveTargetPwm;
    private string _readOnlyBadge = "当前为预设模式（切换「自定义」可拖拽编辑）";

    public event Action<List<CurvePoint>>? CurveChanged;

    public FanCurveEditor()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    public bool IsReadOnly
    {
        get => _isReadOnly;
        set
        {
            if (_isReadOnly == value) return;
            _isReadOnly = value;
            _dragIndex = -1;
            _hoverIndex = -1;
            Cursor = System.Windows.Input.Cursors.Arrow;
            InvalidateVisual();
        }
    }

    public string ReadOnlyBadge
    {
        get => _readOnlyBadge;
        set
        {
            _readOnlyBadge = value;
            InvalidateVisual();
        }
    }

    public void SetPoints(IEnumerable<CurvePoint> points)
    {
        _points = points.Select(p => p.Clone()).OrderBy(p => p.Temperature).ToList();
        if (_points.Count < 2)
            _points = FanChannelConfig.DefaultBalancedCurve();
        InvalidateVisual();
    }

    public void SetLiveValues(double? tempC, double? targetPwm)
    {
        _liveTempC = tempC;
        _liveTargetPwm = targetPwm;
        InvalidateVisual();
    }

    private Rect GetPlotRect()
    {
        double w = Math.Max(10, ActualWidth - MarginLeft - MarginRight);
        double h = Math.Max(10, ActualHeight - MarginTop - MarginBottom);
        return new Rect(MarginLeft, MarginTop, w, h);
    }

    private WpfPoint DataToScreen(double temp, double pwm, Rect plot)
    {
        double nx = Math.Clamp((temp - MinTemp) / (MaxTemp - MinTemp), 0, 1);
        double ny = Math.Clamp((pwm - MinPwm) / (MaxPwm - MinPwm), 0, 1);
        return new WpfPoint(
            plot.Left + nx * plot.Width,
            plot.Bottom - ny * plot.Height);
    }

    private (double temp, double pwm) ScreenToData(WpfPoint pt, Rect plot)
    {
        double nx = Math.Clamp((pt.X - plot.Left) / plot.Width, 0, 1);
        double ny = Math.Clamp((plot.Bottom - pt.Y) / plot.Height, 0, 1);
        double temp = Math.Round(MinTemp + nx * (MaxTemp - MinTemp));
        double pwm = Math.Round(MinPwm + ny * (MaxPwm - MinPwm));
        return (temp, pwm);
    }

    private int HitTestPoint(WpfPoint pos, Rect plot)
    {
        for (int i = 0; i < _points.Count; i++)
        {
            var sp = DataToScreen(_points[i].Temperature, _points[i].FanPercent, plot);
            if ((sp - pos).Length <= PointHitRadius)
                return i;
        }
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_isReadOnly) return;

        var pos = e.GetPosition(this);
        var plot = GetPlotRect();

        if (e.ClickCount == 2 && plot.Contains(pos))
        {
            var (temp, pwm) = ScreenToData(pos, plot);
            // Avoid adding duplicate temperature within 2°C
            if (_points.All(p => Math.Abs(p.Temperature - temp) >= 2.0) && _points.Count < 10)
            {
                _points.Add(new CurvePoint(temp, pwm));
                _points = _points.OrderBy(p => p.Temperature).ToList();
                NotifyChanged();
                InvalidateVisual();
            }
            return;
        }

        int hit = HitTestPoint(pos, plot);
        if (hit >= 0)
        {
            _dragIndex = hit;
            CaptureMouse();
            InvalidateVisual();
        }
    }

    protected override void OnMouseMove(WpfMouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_isReadOnly) return;

        var pos = e.GetPosition(this);
        var plot = GetPlotRect();

        if (_dragIndex >= 0 && _dragIndex < _points.Count)
        {
            var (temp, pwm) = ScreenToData(pos, plot);
            double minAllowedT = _dragIndex > 0 ? _points[_dragIndex - 1].Temperature + 2 : MinTemp;
            double maxAllowedT = _dragIndex < _points.Count - 1 ? _points[_dragIndex + 1].Temperature - 2 : MaxTemp;
            temp = Math.Clamp(temp, minAllowedT, maxAllowedT);
            pwm = Math.Clamp(pwm, 0, 100);

            _points[_dragIndex].Temperature = temp;
            _points[_dragIndex].FanPercent = pwm;
            NotifyChanged();
            InvalidateVisual();
            return;
        }

        int hit = HitTestPoint(pos, plot);
        if (hit != _hoverIndex)
        {
            _hoverIndex = hit;
            Cursor = hit >= 0 ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragIndex >= 0)
        {
            _dragIndex = -1;
            ReleaseMouseCapture();
            InvalidateVisual();
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (_isReadOnly || _points.Count <= 2) return;

        var pos = e.GetPosition(this);
        var plot = GetPlotRect();
        int hit = HitTestPoint(pos, plot);
        if (hit >= 0)
        {
            _points.RemoveAt(hit);
            _hoverIndex = -1;
            NotifyChanged();
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(WpfMouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_dragIndex < 0 && _hoverIndex >= 0)
        {
            _hoverIndex = -1;
            Cursor = System.Windows.Input.Cursors.Arrow;
            InvalidateVisual();
        }
    }

    private void NotifyChanged()
    {
        CurveChanged?.Invoke(_points.Select(p => p.Clone()).ToList());
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 80 || ActualHeight < 80) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        bool isLight = ThemeService.IsLightTheme;
        var typeface = new Typeface(new System.Windows.Media.FontFamily("Segoe UI, Microsoft YaHei UI"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        // Outer container (R=6 concentric with outer R=12 card)
        var bgBrush = new SolidColorBrush(isLight ? WpfColor.FromRgb(249, 250, 252) : WpfColor.FromRgb(20, 23, 29));
        var borderPen = new WpfPen(new SolidColorBrush(isLight ? WpfColor.FromRgb(226, 232, 240) : WpfColor.FromRgb(38, 44, 54)), 1);
        bgBrush.Freeze();
        borderPen.Freeze();
        dc.DrawRoundedRectangle(bgBrush, borderPen, new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1), 6, 6);

        var plot = GetPlotRect();
        var gridPen = new WpfPen(new SolidColorBrush(isLight
            ? WpfColor.FromArgb(46, 148, 163, 184)
            : WpfColor.FromArgb(32, 148, 163, 184)), 1);
        gridPen.Freeze();
        var labelBrush = new SolidColorBrush(isLight ? WpfColor.FromRgb(98, 110, 124) : WpfColor.FromRgb(139, 148, 158));
        labelBrush.Freeze();

        // Horizontal grid lines (0%, 20%, ..., 100%)
        for (int pwm = 0; pwm <= 100; pwm += 20)
        {
            var pt = DataToScreen(MinTemp, pwm, plot);
            dc.DrawLine(gridPen, new WpfPoint(plot.Left, pt.Y), new WpfPoint(plot.Right, pt.Y));

            var ft = new FormattedText($"{pwm}%", CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                typeface, 10.5, labelBrush, dpi);
            dc.DrawText(ft, new WpfPoint(plot.Left - ft.Width - 7, pt.Y - ft.Height / 2));
        }

        // Vertical grid lines (20°C .. 100°C step 10°C)
        for (int temp = 20; temp <= 100; temp += 10)
        {
            var pt = DataToScreen(temp, 0, plot);
            dc.DrawLine(gridPen, new WpfPoint(pt.X, plot.Top), new WpfPoint(pt.X, plot.Bottom));

            var ft = new FormattedText($"{temp}°", CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                typeface, 10.5, labelBrush, dpi);
            dc.DrawText(ft, new WpfPoint(pt.X - ft.Width / 2, plot.Bottom + 6));
        }

        if (_points.Count >= 2)
        {
            var accent = isLight
                ? (_isReadOnly ? WpfColor.FromRgb(116, 144, 170) : WpfColor.FromRgb(78, 120, 158))
                : (_isReadOnly ? WpfColor.FromRgb(112, 138, 163) : WpfColor.FromRgb(128, 163, 194));

            // Build full polyline including clamped extensions to MinTemp and MaxTemp
            var curvePts = new List<WpfPoint>();
            curvePts.Add(DataToScreen(MinTemp, _points[0].FanPercent, plot));
            foreach (var p in _points)
                curvePts.Add(DataToScreen(p.Temperature, p.FanPercent, plot));
            curvePts.Add(DataToScreen(MaxTemp, _points[^1].FanPercent, plot));

            var fillGeo = new StreamGeometry();
            using (var ctx = fillGeo.Open())
            {
                ctx.BeginFigure(new WpfPoint(plot.Left, plot.Bottom), true, true);
                foreach (var cp in curvePts)
                    ctx.LineTo(cp, false, false);
                ctx.LineTo(new WpfPoint(plot.Right, plot.Bottom), false, false);
            }
            fillGeo.Freeze();

            var lineGeo = new StreamGeometry();
            using (var ctx = lineGeo.Open())
            {
                ctx.BeginFigure(curvePts[0], false, false);
                for (int i = 1; i < curvePts.Count; i++)
                    ctx.LineTo(curvePts[i], true, true);
            }
            lineGeo.Freeze();

            var fillBrush = new LinearGradientBrush(
                WpfColor.FromArgb(46, accent.R, accent.G, accent.B),
                WpfColor.FromArgb(2, accent.R, accent.G, accent.B),
                new WpfPoint(0, 0), new WpfPoint(0, 1));
            fillBrush.Freeze();

            var curvePen = new WpfPen(new SolidColorBrush(accent), 2.0)
            {
                LineJoin = PenLineJoin.Round
            };
            curvePen.Freeze();

            dc.DrawGeometry(fillBrush, null, fillGeo);
            dc.DrawGeometry(null, curvePen, lineGeo);

            // Draw control points
            var handleFill = new SolidColorBrush(isLight ? WpfColor.FromRgb(255, 255, 255) : WpfColor.FromRgb(14, 17, 23));
            handleFill.Freeze();
            var handlePen = new WpfPen(new SolidColorBrush(accent), 2.2);
            handlePen.Freeze();
            var activeFill = new SolidColorBrush(accent);
            activeFill.Freeze();

            for (int i = 0; i < _points.Count; i++)
            {
                var sp = DataToScreen(_points[i].Temperature, _points[i].FanPercent, plot);
                bool active = (i == _dragIndex || i == _hoverIndex) && !_isReadOnly;
                double radius = active ? 6.5 : 4.8;

                if (active)
                {
                    var glow = new SolidColorBrush(WpfColor.FromArgb(65, accent.R, accent.G, accent.B));
                    glow.Freeze();
                    dc.DrawEllipse(glow, null, sp, 12, 12);
                }

                dc.DrawEllipse(active ? activeFill : handleFill, handlePen, sp, radius, radius);

                // Tooltip when hovering/dragging
                if (active)
                {
                    var text = $"{_points[i].Temperature:0}°C → {_points[i].FanPercent:0}%";
                    var ft = new FormattedText(text, CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                        typeface, 11, System.Windows.Media.Brushes.White, dpi);
                    double boxW = ft.Width + 14;
                    double boxH = ft.Height + 8;
                    double bx = Math.Clamp(sp.X - boxW / 2, plot.Left + 2, plot.Right - boxW - 2);
                    double by = sp.Y - boxH - 12;
                    if (by < plot.Top + 2) by = sp.Y + 12;

                    var tipBg = new SolidColorBrush(WpfColor.FromArgb(235, 30, 41, 59));
                    tipBg.Freeze();
                    var tipPen = new WpfPen(new SolidColorBrush(accent), 1);
                    tipPen.Freeze();
                    dc.DrawRoundedRectangle(tipBg, tipPen, new Rect(bx, by, boxW, boxH), 5, 5);
                    dc.DrawText(ft, new WpfPoint(bx + 7, by + 4));
                }
            }
        }

        // Live temperature & duty indicator
        if (_liveTempC.HasValue)
        {
            double t = Math.Clamp(_liveTempC.Value, MinTemp, MaxTemp);
            double pwm = _liveTargetPwm ?? ConfigService.EvaluateCurve(_points, t);
            var livePt = DataToScreen(t, pwm, plot);

            var liveColor = isLight
                ? (t >= 80 ? WpfColor.FromRgb(194, 70, 70) : (t >= 65 ? WpfColor.FromRgb(181, 121, 30) : WpfColor.FromRgb(46, 125, 96)))
                : (t >= 80 ? WpfColor.FromRgb(214, 126, 126) : (t >= 65 ? WpfColor.FromRgb(212, 175, 115) : WpfColor.FromRgb(134, 179, 160)));

            var vPen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(140, liveColor.R, liveColor.G, liveColor.B)), 1.3)
            {
                DashStyle = DashStyles.Dash
            };
            vPen.Freeze();
            dc.DrawLine(vPen, new WpfPoint(livePt.X, plot.Top), new WpfPoint(livePt.X, plot.Bottom));

            var halo = new SolidColorBrush(WpfColor.FromArgb(65, liveColor.R, liveColor.G, liveColor.B));
            halo.Freeze();
            var dot = new SolidColorBrush(liveColor);
            dot.Freeze();
            dc.DrawEllipse(halo, null, livePt, 10, 10);
            dc.DrawEllipse(dot, null, livePt, 4.5, 4.5);

            var liveText = $"当前 {_liveTempC.Value:0.0}°C · 目标 {pwm:0}%";
            var ft = new FormattedText(liveText, CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                typeface, 10.5, dot, dpi);
            dc.DrawText(ft, new WpfPoint(plot.Left, 5));
        }

        // Top-right hint or read-only badge (placed cleanly in top margin, never overlapping 0%-20% grid lines!)
        var hintText = _isReadOnly
            ? _readOnlyBadge
            : "拖拽节点调速 · 双击空白处加点 · 右键节点删点";
        var hintBrush = new SolidColorBrush(isLight
            ? WpfColor.FromArgb(200, 105, 118, 134)
            : WpfColor.FromArgb(175, 138, 148, 162));
        hintBrush.Freeze();
        var hintFt = new FormattedText(hintText, CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
            typeface, 10.5, hintBrush, dpi);
        double hx = Math.Max(plot.Left + 150, plot.Right - hintFt.Width);
        dc.DrawText(hintFt, new WpfPoint(hx, 5));
    }
}
