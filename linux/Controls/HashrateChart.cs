using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PmnMinerApp.Controls;

public sealed class HashrateChart : Control
{
    private const int Capacity = 60;
    public static readonly StyledProperty<IReadOnlyList<double>> SamplesProperty =
        AvaloniaProperty.Register<HashrateChart, IReadOnlyList<double>>(nameof(Samples), Array.Empty<double>());

    static HashrateChart() => AffectsRender<HashrateChart>(SamplesProperty);

    public IReadOnlyList<double> Samples
    {
        get => GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width - 54;
        var height = Bounds.Height - 14;
        if (width <= 0 || height <= 0) return;

        const double top = 7;
        var bottom = top + height;
        var gridPen = new Pen((IBrush)this.FindResource("ChartGrid")!, 1);
        for (var index = 0; index < 3; index++)
        {
            var y = top + index * height / 2;
            context.DrawLine(gridPen, new Point(0, y), new Point(width, y));
        }
        for (var index = 0; index <= 6; index++)
        {
            var x = index * width / 6;
            context.DrawLine(gridPen, new Point(x, top), new Point(x, bottom));
        }
        if (Samples.Count == 0) return;

        var maximum = Math.Max(0.01, Samples.Max() * 1.12);
        var step = width / (Capacity - 1);
        var trace = new StreamGeometry();
        var area = new StreamGeometry();
        var firstX = width - (Samples.Count - 1) * step;
        var last = new Point(firstX, bottom - Samples[0] / maximum * height);
        using (var line = trace.Open())
        using (var fill = area.Open())
        {
            line.BeginFigure(last, isFilled: false);
            fill.BeginFigure(new Point(firstX, bottom), isFilled: true);
            fill.LineTo(last);
            for (var index = 1; index < Samples.Count; index++)
            {
                last = new Point(firstX + index * step, bottom - Samples[index] / maximum * height);
                line.LineTo(last);
                fill.LineTo(last);
            }
            line.EndFigure(isClosed: false);
            fill.LineTo(new Point(width, bottom));
            fill.EndFigure(isClosed: true);
        }

        var accent = (IBrush)this.FindResource("Cyan")!;
        context.DrawGeometry((IBrush)this.FindResource("ChartFill")!, null, area);
        context.DrawGeometry(null, new Pen(accent, 1.8), trace);
        context.DrawEllipse(accent, null, last, 3, 3);
        DrawAxisLabel(context, $"{maximum:0.##}", width + 8, top);
        DrawAxisLabel(context, "0", width + 8, bottom);
    }

    private void DrawAxisLabel(DrawingContext context, string label, double x, double y)
    {
        var family = (FontFamily)this.FindResource("BodyFont")!;
        var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(family), 10, (IBrush)this.FindResource("Muted")!);
        context.DrawText(text, new Point(x, y - text.Height / 2));
    }
}
