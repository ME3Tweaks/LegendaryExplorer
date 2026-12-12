using System;
using System.Windows;
using System.Windows.Media;

namespace LegendaryExplorer.Tools.MaterialEditor;

internal sealed class MaterialGraphGrid : FrameworkElement
{
    private static readonly Pen Minor = GridPen(Color.FromRgb(45, 47, 51));
    private static readonly Pen Major = GridPen(Color.FromRgb(56, 58, 63));

    public static readonly DependencyProperty OriginProperty = DependencyProperty.Register(
        nameof(Origin), typeof(Point), typeof(MaterialGraphGrid),
        new FrameworkPropertyMetadata(new Point(), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom), typeof(double), typeof(MaterialGraphGrid),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));

    public Point Origin
    {
        get => (Point)GetValue(OriginProperty);
        set => SetValue(OriginProperty, value);
    }

    public double Zoom
    {
        get => (double)GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Zoom <= 0) return;
        if (Zoom >= 0.45) DrawGrid(Minor, 20);
        DrawGrid(Major, Zoom >= 0.2 ? 100 : 500);

        void DrawGrid(Pen pen, double spacing)
        {
            double step = spacing * Zoom;
            double startX = (Math.Ceiling(Origin.X / spacing) * spacing - Origin.X) * Zoom;
            double startY = (Math.Ceiling(Origin.Y / spacing) * spacing - Origin.Y) * Zoom;
            for (double x = startX; x < ActualWidth; x += step)
                drawingContext.DrawLine(pen, new Point(x, 0), new Point(x, ActualHeight));
            for (double y = startY; y < ActualHeight; y += step)
                drawingContext.DrawLine(pen, new Point(0, y), new Point(ActualWidth, y));
        }
    }

    private static Pen GridPen(Color color)
    {
        var pen = new Pen(new SolidColorBrush(color), 1);
        pen.Freeze();
        return pen;
    }
}
