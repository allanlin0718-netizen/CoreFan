// UI code recovered from the published CoreFan 5d2a8eb assembly and adapted for AXIS.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CoreFan.Models;
using CoreFan.Services;

namespace AxisStudio;

public sealed class FanCurveEditor : FrameworkElement
{
    private const double MinTemp = 20.0;

    private const double MaxTemp = 100.0;

    private const double MinPwm = 0.0;

    private const double MaxPwm = 100.0;

    private const double MarginLeft = 44.0;

    private const double MarginRight = 18.0;

    private const double MarginTop = 18.0;

    private const double MarginBottom = 30.0;

    private const double PointHitRadius = 11.0;

    private List<CurvePoint> _points = FanChannelConfig.DefaultBalancedCurve();

    private int _dragIndex = -1;

    private int _hoverIndex = -1;

    private bool _isReadOnly = true;

    private double? _liveTempC;

    private double? _liveTargetPwm;

    private string _readOnlyBadge = "当前为预设模式（切换「自定义」可拖拽编辑）";

    public bool IsReadOnly
    {
        get
        {
            return _isReadOnly;
        }
        set
        {
            if (_isReadOnly != value)
            {
                _isReadOnly = value;
                _dragIndex = -1;
                _hoverIndex = -1;
                base.Cursor = Cursors.Arrow;
                InvalidateVisual();
            }
        }
    }

    public string ReadOnlyBadge
    {
        get
        {
            return _readOnlyBadge;
        }
        set
        {
            _readOnlyBadge = value;
            InvalidateVisual();
        }
    }

    public event Action<List<CurvePoint>>? CurveChanged;

    public FanCurveEditor()
    {
        base.Focusable = true;
        base.ClipToBounds = true;
    }

    public void SetPoints(IEnumerable<CurvePoint> points)
    {
        _points = (from p in points
            select p.Clone() into p
            orderby p.Temperature
            select p).ToList();
        if (_points.Count < 2)
        {
            _points = FanChannelConfig.DefaultBalancedCurve();
        }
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
        double width = Math.Max(10.0, base.ActualWidth - 44.0 - 18.0);
        double height = Math.Max(10.0, base.ActualHeight - 18.0 - 30.0);
        return new Rect(44.0, 18.0, width, height);
    }

    private Point DataToScreen(double temp, double pwm, Rect plot)
    {
        double num = Math.Clamp((temp - 20.0) / 80.0, 0.0, 1.0);
        double num2 = Math.Clamp((pwm - 0.0) / 100.0, 0.0, 1.0);
        return new Point(plot.Left + num * plot.Width, plot.Bottom - num2 * plot.Height);
    }

    private (double temp, double pwm) ScreenToData(Point pt, Rect plot)
    {
        double num = Math.Clamp((pt.X - plot.Left) / plot.Width, 0.0, 1.0);
        double num2 = Math.Clamp((plot.Bottom - pt.Y) / plot.Height, 0.0, 1.0);
        double item = Math.Round(20.0 + num * 80.0);
        double item2 = Math.Round(0.0 + num2 * 100.0);
        return (temp: item, pwm: item2);
    }

    private int HitTestPoint(Point pos, Rect plot)
    {
        for (int i = 0; i < _points.Count; i++)
        {
            if ((DataToScreen(_points[i].Temperature, _points[i].FanPercent, plot) - pos).Length <= 11.0)
            {
                return i;
            }
        }
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_isReadOnly)
        {
            return;
        }
        Point position = e.GetPosition(this);
        Rect plotRect = GetPlotRect();
        if (e.ClickCount == 2 && plotRect.Contains(position))
        {
            var (temp, fanPercent) = ScreenToData(position, plotRect);
            if (_points.All((CurvePoint p) => Math.Abs(p.Temperature - temp) >= 2.0) && _points.Count < 10)
            {
                _points.Add(new CurvePoint(temp, fanPercent));
                _points = _points.OrderBy((CurvePoint p) => p.Temperature).ToList();
                NotifyChanged();
                InvalidateVisual();
            }
        }
        else
        {
            int num = HitTestPoint(position, plotRect);
            if (num >= 0)
            {
                _dragIndex = num;
                CaptureMouse();
                InvalidateVisual();
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_isReadOnly)
        {
            return;
        }
        Point position = e.GetPosition(this);
        Rect plotRect = GetPlotRect();
        if (_dragIndex >= 0 && _dragIndex < _points.Count)
        {
            (double temp, double pwm) tuple = ScreenToData(position, plotRect);
            double item = tuple.temp;
            double item2 = tuple.pwm;
            double min = ((_dragIndex > 0) ? (_points[_dragIndex - 1].Temperature + 2.0) : 20.0);
            double max = ((_dragIndex < _points.Count - 1) ? (_points[_dragIndex + 1].Temperature - 2.0) : 100.0);
            item = Math.Clamp(item, min, max);
            item2 = Math.Clamp(item2, 0.0, 100.0);
            _points[_dragIndex].Temperature = item;
            _points[_dragIndex].FanPercent = item2;
            NotifyChanged();
            InvalidateVisual();
        }
        else
        {
            int num = HitTestPoint(position, plotRect);
            if (num != _hoverIndex)
            {
                _hoverIndex = num;
                base.Cursor = ((num >= 0) ? Cursors.Hand : Cursors.Arrow);
                InvalidateVisual();
            }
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
        if (!_isReadOnly && _points.Count > 2)
        {
            Point position = e.GetPosition(this);
            Rect plotRect = GetPlotRect();
            int num = HitTestPoint(position, plotRect);
            if (num >= 0)
            {
                _points.RemoveAt(num);
                _hoverIndex = -1;
                NotifyChanged();
                InvalidateVisual();
            }
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_dragIndex < 0 && _hoverIndex >= 0)
        {
            _hoverIndex = -1;
            base.Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    private void NotifyChanged()
    {
        this.CurveChanged?.Invoke(_points.Select((CurvePoint p) => p.Clone()).ToList());
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (base.ActualWidth < 80.0 || base.ActualHeight < 80.0)
        {
            return;
        }
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        Typeface typeface = new Typeface(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        SolidColorBrush solidColorBrush = new SolidColorBrush(Color.FromRgb(249, 250, 250));
        Pen pen = new Pen(new SolidColorBrush(Color.FromRgb(208, 211, 213)), 1.0);
        solidColorBrush.Freeze();
        pen.Freeze();
        dc.DrawRoundedRectangle(solidColorBrush, pen, new Rect(0.5, 0.5, base.ActualWidth - 1.0, base.ActualHeight - 1.0), 10.0, 10.0);
        Rect plotRect = GetPlotRect();
        Pen pen2 = new Pen(new SolidColorBrush(Color.FromArgb(32, 148, 163, 184)), 1.0);
        pen2.Freeze();
        SolidColorBrush solidColorBrush2 = new SolidColorBrush(Color.FromRgb(94, 100, 104));
        solidColorBrush2.Freeze();
        for (int i = 0; i <= 100; i += 20)
        {
            Point point = DataToScreen(20.0, i, plotRect);
            dc.DrawLine(pen2, new Point(plotRect.Left, point.Y), new Point(plotRect.Right, point.Y));
            FormattedText formattedText = new FormattedText($"{i}%", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, solidColorBrush2, pixelsPerDip);
            dc.DrawText(formattedText, new Point(plotRect.Left - formattedText.Width - 7.0, point.Y - formattedText.Height / 2.0));
        }
        for (int j = 20; j <= 100; j += 10)
        {
            Point point2 = DataToScreen(j, 0.0, plotRect);
            dc.DrawLine(pen2, new Point(point2.X, plotRect.Top), new Point(point2.X, plotRect.Bottom));
            FormattedText formattedText2 = new FormattedText($"{j}°", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, solidColorBrush2, pixelsPerDip);
            dc.DrawText(formattedText2, new Point(point2.X - formattedText2.Width / 2.0, plotRect.Bottom + 6.0));
        }
        if (_points.Count >= 2)
        {
            Color color = (_isReadOnly ? Color.FromRgb(101, 110, 115) : Color.FromRgb(48, 52, 57));
            List<Point> list = new List<Point>();
            list.Add(DataToScreen(20.0, _points[0].FanPercent, plotRect));
            foreach (CurvePoint point3 in _points)
            {
                list.Add(DataToScreen(point3.Temperature, point3.FanPercent, plotRect));
            }
            List<CurvePoint> points = _points;
            list.Add(DataToScreen(100.0, points[points.Count - 1].FanPercent, plotRect));
            StreamGeometry streamGeometry = new StreamGeometry();
            using (StreamGeometryContext streamGeometryContext = streamGeometry.Open())
            {
                streamGeometryContext.BeginFigure(new Point(plotRect.Left, plotRect.Bottom), isFilled: true, isClosed: true);
                foreach (Point item in list)
                {
                    streamGeometryContext.LineTo(item, isStroked: false, isSmoothJoin: false);
                }
                streamGeometryContext.LineTo(new Point(plotRect.Right, plotRect.Bottom), isStroked: false, isSmoothJoin: false);
            }
            streamGeometry.Freeze();
            StreamGeometry streamGeometry2 = new StreamGeometry();
            using (StreamGeometryContext streamGeometryContext2 = streamGeometry2.Open())
            {
                streamGeometryContext2.BeginFigure(list[0], isFilled: false, isClosed: false);
                for (int k = 1; k < list.Count; k++)
                {
                    streamGeometryContext2.LineTo(list[k], isStroked: true, isSmoothJoin: true);
                }
            }
            streamGeometry2.Freeze();
            LinearGradientBrush linearGradientBrush = new LinearGradientBrush(Color.FromArgb(34, color.R, color.G, color.B), Color.FromArgb(4, color.R, color.G, color.B), new Point(0.0, 0.0), new Point(0.0, 1.0));
            linearGradientBrush.Freeze();
            Pen pen3 = new Pen(new SolidColorBrush(color), 2.4)
            {
                LineJoin = PenLineJoin.Round
            };
            pen3.Freeze();
            dc.DrawGeometry(linearGradientBrush, null, streamGeometry);
            dc.DrawGeometry(null, pen3, streamGeometry2);
            SolidColorBrush solidColorBrush3 = new SolidColorBrush(Color.FromRgb(249, 250, 250));
            solidColorBrush3.Freeze();
            Pen pen4 = new Pen(new SolidColorBrush(color), 2.2);
            pen4.Freeze();
            SolidColorBrush solidColorBrush4 = new SolidColorBrush(color);
            solidColorBrush4.Freeze();
            for (int l = 0; l < _points.Count; l++)
            {
                Point center = DataToScreen(_points[l].Temperature, _points[l].FanPercent, plotRect);
                bool flag = (l == _dragIndex || l == _hoverIndex) && !_isReadOnly;
                double num = (flag ? 6.5 : 4.8);
                if (flag)
                {
                    SolidColorBrush solidColorBrush5 = new SolidColorBrush(Color.FromArgb(65, color.R, color.G, color.B));
                    solidColorBrush5.Freeze();
                    dc.DrawEllipse(solidColorBrush5, null, center, 12.0, 12.0);
                }
                dc.DrawEllipse(flag ? solidColorBrush4 : solidColorBrush3, pen4, center, num, num);
                if (flag)
                {
                    FormattedText formattedText3 = new FormattedText($"{_points[l].Temperature:0}°C → {_points[l].FanPercent:0}%", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11.0, Brushes.White, pixelsPerDip);
                    double num2 = formattedText3.Width + 14.0;
                    double num3 = formattedText3.Height + 8.0;
                    double num4 = Math.Clamp(center.X - num2 / 2.0, plotRect.Left + 2.0, plotRect.Right - num2 - 2.0);
                    double num5 = center.Y - num3 - 12.0;
                    if (num5 < plotRect.Top + 2.0)
                    {
                        num5 = center.Y + 12.0;
                    }
                    SolidColorBrush solidColorBrush6 = new SolidColorBrush(Color.FromArgb(235, 30, 41, 59));
                    solidColorBrush6.Freeze();
                    Pen pen5 = new Pen(new SolidColorBrush(color), 1.0);
                    pen5.Freeze();
                    dc.DrawRoundedRectangle(solidColorBrush6, pen5, new Rect(num4, num5, num2, num3), 5.0, 5.0);
                    dc.DrawText(formattedText3, new Point(num4 + 7.0, num5 + 4.0));
                }
            }
        }
        if (_liveTempC.HasValue)
        {
            double num6 = Math.Clamp(_liveTempC.Value, 20.0, 100.0);
            double num7 = _liveTargetPwm ?? ConfigService.EvaluateCurve(_points, num6);
            Point center2 = DataToScreen(num6, num7, plotRect);
            Color color2 = ((num6 >= 80.0) ? Color.FromRgb(169, 48, 39) : ((num6 >= 65.0) ? Color.FromRgb(136, 85, 10) : Color.FromRgb(49, 83, 70)));
            Pen pen6 = new Pen(new SolidColorBrush(Color.FromArgb(140, color2.R, color2.G, color2.B)), 1.3)
            {
                DashStyle = DashStyles.Dash
            };
            pen6.Freeze();
            dc.DrawLine(pen6, new Point(center2.X, plotRect.Top), new Point(center2.X, plotRect.Bottom));
            SolidColorBrush solidColorBrush7 = new SolidColorBrush(Color.FromArgb(65, color2.R, color2.G, color2.B));
            solidColorBrush7.Freeze();
            SolidColorBrush solidColorBrush8 = new SolidColorBrush(color2);
            solidColorBrush8.Freeze();
            dc.DrawEllipse(solidColorBrush7, null, center2, 10.0, 10.0);
            dc.DrawEllipse(solidColorBrush8, null, center2, 4.5, 4.5);
            FormattedText formattedText4 = new FormattedText($"当前 {_liveTempC.Value:0.0}°C · 目标 {num7:0}%", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, solidColorBrush8, pixelsPerDip);
            double num8 = Math.Clamp(center2.X + 8.0, plotRect.Left + 4.0, plotRect.Right - formattedText4.Width - 6.0);
            double num9 = plotRect.Top + 4.0;
            SolidColorBrush solidColorBrush9 = new SolidColorBrush(Color.FromArgb(230, 249, 250, 250));
            solidColorBrush9.Freeze();
            dc.DrawRoundedRectangle(solidColorBrush9, null, new Rect(num8 - 5.0, num9 - 2.0, formattedText4.Width + 10.0, formattedText4.Height + 4.0), 4.0, 4.0);
            dc.DrawText(formattedText4, new Point(num8, num9));
        }
        string textToFormat = (_isReadOnly ? _readOnlyBadge : "拖拽节点调速 · 双击空白处加点 · 右键节点删点");
        SolidColorBrush solidColorBrush10 = new SolidColorBrush(Color.FromArgb(230, 94, 100, 104));
        solidColorBrush10.Freeze();
        FormattedText formattedText5 = new FormattedText(textToFormat, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, solidColorBrush10, pixelsPerDip);
        dc.DrawText(formattedText5, new Point(plotRect.Left + 4.0, plotRect.Bottom - formattedText5.Height - 4.0));
    }
}
