using System.Windows;
using System.Windows.Media;

namespace Ferry.App.Controls;

/// <summary>
/// A lightweight throughput chart: a filled, smoothed primary series (download) and a line for
/// the secondary series (upload), scaled together, with faint horizontal guides.
/// </summary>
public sealed class SparklineChart : FrameworkElement
{
    const double MinimumScale = 1024 * 1024;

    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(SparklineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SecondaryValuesProperty = DependencyProperty.Register(
        nameof(SecondaryValues), typeof(IReadOnlyList<double>), typeof(SparklineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(SparklineChart),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(SparklineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SecondaryStrokeProperty = DependencyProperty.Register(
        nameof(SecondaryStroke), typeof(Brush), typeof(SparklineChart),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(SparklineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public IReadOnlyList<double>? SecondaryValues
    {
        get => (IReadOnlyList<double>?)GetValue(SecondaryValuesProperty);
        set => SetValue(SecondaryValuesProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public Brush? Fill
    {
        get => (Brush?)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public Brush SecondaryStroke
    {
        get => (Brush)GetValue(SecondaryStrokeProperty);
        set => SetValue(SecondaryStrokeProperty, value);
    }

    public Brush? GridBrush
    {
        get => (Brush?)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    protected override void OnRender(DrawingContext context)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width < 4 || height < 4) return;

        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        if (GridBrush is { } gridBrush)
        {
            var gridPen = new Pen(gridBrush, 1) { DashStyle = new DashStyle([3, 4], 0) };
            gridPen.Freeze();
            for (int i = 0; i <= 2; i++)
            {
                var y = Math.Round(height * i / 2) + (i == 2 ? -0.5 : 0.5);
                context.DrawLine(gridPen, new Point(0, y), new Point(width, y));
            }
        }

        var primary = Values;
        var secondary = SecondaryValues;
        double max = MinimumScale;
        if (primary is not null) foreach (var v in primary) max = Math.Max(max, v);
        if (secondary is not null) foreach (var v in secondary) max = Math.Max(max, v);
        max *= 1.12;

        const double top = 2;
        var plotHeight = height - top - 1;

        // An idle series (all zeros) is left out entirely, rather than drawn as a flat line.
        if (secondary is { Count: > 1 } && secondary.Any(v => v > 0))
        {
            var pen = new Pen(SecondaryStroke, 1.5) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            context.DrawGeometry(null, pen, BuildCurve(secondary, width, plotHeight, top, max, closed: false));
        }

        if (primary is { Count: > 1 } && primary.Any(v => v > 0))
        {
            if (Fill is { } fill) context.DrawGeometry(fill, null, BuildCurve(primary, width, plotHeight, top, max, closed: true));
            var pen = new Pen(Stroke, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            context.DrawGeometry(null, pen, BuildCurve(primary, width, plotHeight, top, max, closed: false));
        }
    }

    /// <summary>A smooth curve through the samples (quadratic segments between midpoints).</summary>
    static StreamGeometry BuildCurve(IReadOnlyList<double> values, double width, double plotHeight, double top, double max, bool closed)
    {
        var count = values.Count;
        var points = new Point[count];
        for (int i = 0; i < count; i++)
        {
            var x = width * i / (count - 1);
            var y = top + plotHeight - Math.Clamp(values[i] / max, 0, 1) * plotHeight;
            points[i] = new Point(x, y);
        }

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var bottom = top + plotHeight + 1;
            if (closed)
            {
                context.BeginFigure(new Point(points[0].X, bottom), isFilled: true, isClosed: true);
                context.LineTo(points[0], isStroked: false, isSmoothJoin: false);
            }
            else
            {
                context.BeginFigure(points[0], isFilled: false, isClosed: false);
            }

            for (int i = 1; i < count - 1; i++)
            {
                var mid = new Point((points[i].X + points[i + 1].X) / 2, (points[i].Y + points[i + 1].Y) / 2);
                context.QuadraticBezierTo(points[i], mid, isStroked: true, isSmoothJoin: true);
            }

            context.LineTo(points[count - 1], isStroked: true, isSmoothJoin: true);
            if (closed) context.LineTo(new Point(points[count - 1].X, bottom), isStroked: false, isSmoothJoin: false);
        }

        geometry.Freeze();
        return geometry;
    }
}
