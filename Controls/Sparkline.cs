using System.Windows;
using System.Windows.Media;

namespace GlassMonitor.Controls;

/// <summary>实时折线图（带渐变填充），自绘，60 个采样点。</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(double[]), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxValueProperty = DependencyProperty.Register(
        nameof(MaxValue), typeof(double), typeof(Sparkline),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeBrushProperty = DependencyProperty.Register(
        nameof(StrokeBrush), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x8F, 0xE3, 0xFF)),
            FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double[]? Values
    {
        get => (double[]?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public double MaxValue
    {
        get => (double)GetValue(MaxValueProperty);
        set => SetValue(MaxValueProperty, value);
    }

    public Brush StrokeBrush
    {
        get => (Brush)GetValue(StrokeBrushProperty);
        set => SetValue(StrokeBrushProperty, value);
    }

    public Brush? FillBrush
    {
        get => (Brush?)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        var values = Values;
        if (values is null || values.Length < 2)
            return;

        int count = values.Length;
        double max = Math.Max(MaxValue, 1);
        // 有多少点就用多少宽度铺满，而不是固定在 60 点的坐标系里从右侧生长
        double stepX = count > 1 ? w / (count - 1) : w;

        var points = new Point[count];
        for (int i = 0; i < count; i++)
        {
            double v = Math.Clamp(values[i], 0, max);
            double y = h - (v / max) * (h - 4) - 2;
            points[i] = new Point(i * stepX, y);
        }

        // 填充区域
        var fillBrush = FillBrush;
        if (fillBrush is not null)
        {
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(new Point(points[0].X, h), true, true);
                foreach (var p in points)
                    ctx.LineTo(p, true, false);
                ctx.LineTo(new Point(points[^1].X, h), true, false);
            }
            area.Freeze();
            dc.DrawGeometry(fillBrush, null, area);
        }

        // 折线
        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(points[0], false, false);
            for (int i = 1; i < count; i++)
                ctx.LineTo(points[i], true, false);
        }
        line.Freeze();

        var pen = new Pen(StrokeBrush, 2.0)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        dc.DrawGeometry(null, pen, line);

        // 末端高亮圆点
        dc.DrawEllipse(StrokeBrush, null, points[^1], 2.6, 2.6);
    }
}
