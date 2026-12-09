using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GlassMonitor.Controls;

/// <summary>环形百分比仪表盘（自绘，无第三方依赖）。</summary>
public sealed class DonutGauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(DonutGauge),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(DonutGauge),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(56, 255, 255, 255)),
            FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(DonutGauge),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x9A, 0xE8, 0xFF)),
            FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush), typeof(Brush), typeof(DonutGauge),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public Brush TextBrush
    {
        get => (Brush)GetValue(TextBrushProperty);
        set => SetValue(TextBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        double size = Math.Min(w, h);
        var center = new Point(w / 2, h / 2);
        double thickness = Math.Max(5, size * 0.085);
        double radius = (size - thickness) / 2 - 1;

        // 底环
        dc.DrawEllipse(null, new Pen(TrackBrush, thickness), center, radius, radius);

        // 进度弧
        double pct = Math.Clamp(Value, 0, 100);
        double sweep = pct / 100.0 * 359.9;
        if (sweep > 0.4)
        {
            var start = PointOnCircle(center, radius, -90);
            var end = PointOnCircle(center, radius, -90 + sweep);

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(start, false, false);
                ctx.ArcTo(end, new Size(radius, radius), 0,
                    sweep > 180, SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();

            var pen = new Pen(AccentBrush, thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            };
            dc.DrawGeometry(null, pen, geometry);
        }

        // 中心文字
        var typeface = new Typeface(new FontFamily("Microsoft YaHei UI"),
            FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        var text = new FormattedText(
            $"{pct:0}%",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            size * 0.26,
            TextBrush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

        dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
    }

    private static Point PointOnCircle(Point center, double radius, double angleDegrees)
    {
        double rad = angleDegrees * Math.PI / 180.0;
        return new Point(center.X + radius * Math.Cos(rad), center.Y + radius * Math.Sin(rad));
    }
}
