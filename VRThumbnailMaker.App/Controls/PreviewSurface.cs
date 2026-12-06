using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using VRThumbnailMaker.App.ViewModels;
using VRThumbnailMaker.Core.Models;

namespace VRThumbnailMaker.App.Controls;

public sealed partial class PreviewSurface : FrameworkElement
{
    public static readonly DependencyProperty OutputProperty = DependencyProperty.Register(nameof(Output), typeof(OutputOption),
        typeof(PreviewSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, ObserveOutput));
    public static readonly DependencyProperty SampleProperty = DependencyProperty.Register(nameof(Sample), typeof(bool),
        typeof(PreviewSurface), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CorrectionProperty = DependencyProperty.Register(nameof(Correction), typeof(VrOptions),
        typeof(PreviewSurface), new PropertyMetadata(null));
    public static readonly DependencyProperty DurationProperty = DependencyProperty.Register(nameof(Duration), typeof(double),
        typeof(PreviewSurface), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FrameProperty = DependencyProperty.Register(nameof(Frame), typeof(ImageSource),
        typeof(PreviewSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private Point? dragStart;
    private double inspectionZoom = 1;
    private Vector inspectionPan;

    public OutputOption? Output { get => (OutputOption?)GetValue(OutputProperty); set => SetValue(OutputProperty, value); }
    public bool Sample { get => (bool)GetValue(SampleProperty); set => SetValue(SampleProperty, value); }
    public VrOptions? Correction { get => (VrOptions?)GetValue(CorrectionProperty); set => SetValue(CorrectionProperty, value); }
    public double Duration { get => (double)GetValue(DurationProperty); set => SetValue(DurationProperty, value); }
    public ImageSource? Frame { get => (ImageSource?)GetValue(FrameProperty); set => SetValue(FrameProperty, value); }
    public bool Stereo { get; set; }

    private static void ObserveOutput(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var surface = (PreviewSurface)sender;
        if (args.OldValue is OutputOption previous)
            PropertyChangedEventManager.RemoveHandler(previous, surface.OutputChanged, string.Empty);
        if (args.NewValue is OutputOption next)
            PropertyChangedEventManager.AddHandler(next, surface.OutputChanged, string.Empty);
    }

    private void OutputChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => InvalidateVisual();

    protected override void OnRender(DrawingContext drawing)
    {
        var bounds = new Rect(RenderSize);
        drawing.DrawRectangle(Brush("#0D1117"), null, bounds);
        if (bounds.Width < 16 || bounds.Height < 16) return;
        if (Frame is { } actual)
        {
            var region = FrameRegion(actual);
            if (Output is not null)
            {
                drawing.PushClip(new RectangleGeometry(bounds));
                drawing.DrawImage(actual, InspectionRegion(region));
                drawing.Pop();
                return;
            }
            drawing.DrawImage(actual, region);
            DrawViewport(drawing, region);
        }
        else if (Output is { } output)
        {
            DrawOutput(drawing, bounds, output);
        }
        else if (Sample && Stereo)
        {
            var radius = Math.Min(bounds.Width / 4.6, bounds.Height / 2.4);
            foreach (var x in new[] { bounds.Width / 4, bounds.Width * 3 / 4 })
            {
                var center = new Point(x, bounds.Height / 2);
                drawing.PushClip(new EllipseGeometry(center, radius, radius));
                DrawScene(drawing, new Rect(x - radius, center.Y - radius, radius * 2, radius * 2), 0);
                drawing.Pop();
            }
        }
        else if (Sample)
        {
            DrawScene(drawing, bounds, 0);
        }
    }

    private void DrawOutput(DrawingContext drawing, Rect bounds, OutputOption output)
    {
        var columns = output.IsGrid ? output.Cols : 1;
        var rows = output.IsGrid ? output.Rows : 1;
        if (columns < 1 || rows < 1 || (long)columns * rows > 4096 ||
            output.Width < 1 || output.Height < 1) return;
        var available = new Size(bounds.Width - 16, bounds.Height - 16);
        var aspect = (double)output.Width / output.Height;
        var width = Math.Min(available.Width, available.Height * aspect);
        var height = width / aspect;
        var region = new Rect((bounds.Width - width) / 2, (bounds.Height - height) / 2, width, height);
        var background = Brush("#101318");
        try
        {
            if (ColorConverter.ConvertFromString(output.Background) is Color color)
                background = new SolidColorBrush(color);
        }
        catch (FormatException) { }

        drawing.DrawRectangle(background, null, region);
        var scale = width / output.Width;
        var gap = output.IsGrid ? Math.Max(0, output.Gap) * scale : 0;
        var margin = output.IsGrid ? Math.Max(0, output.Margin) * scale : 0;
        var header = output.IsGrid && output.VideoInfo ? Math.Clamp(output.Height / 20, 24, 80) * scale : 0;
        var cellWidth = (width - 2 * margin - (columns - 1) * gap) / columns;
        var cellHeight = (height - 2 * margin - header - (rows - 1) * gap) / rows;
        if (cellWidth <= 0 || cellHeight <= 0) return;
        var cellFill = Brush("#222D39");
        var cellBorder = new Pen(Brush("#526579"), 1);
        var cellAspect = OutputOption.TryGetAspect(output.Aspect, out var ratio) ? ratio : 0;
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var box = new Rect(region.X + margin + column * (cellWidth + gap),
                    region.Y + header + margin + row * (cellHeight + gap), cellWidth, cellHeight);
                if (cellAspect > 0)
                {
                    var fittedWidth = Math.Min(box.Width, box.Height * cellAspect);
                    var fittedHeight = fittedWidth / cellAspect;
                    box = new Rect(box.X + (box.Width - fittedWidth) / 2, box.Y + (box.Height - fittedHeight) / 2, fittedWidth, fittedHeight);
                }
                var index = row * columns + column;
                if (Sample) DrawScene(drawing, box, index);
                else drawing.DrawRectangle(cellFill, cellBorder, box);
                if (output.Timestamps && box.Width > 54 && box.Height > 25)
                    DrawLabel(drawing, Sample ? TimeSpan.FromSeconds(index * Duration / (rows * columns)).ToString(@"mm\:ss") : "—", box.BottomLeft + new Vector(5, -19));
            }
        }
        if (header >= 20)
            DrawLabel(drawing, $"{output.Width} × {output.Height} · {columns} × {rows}", region.TopLeft + new Vector(5, 5));
    }

    private void DrawLabel(DrawingContext drawing, string text, Point point)
    {
        var label = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 11, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        drawing.DrawRoundedRectangle(Brush("#B20C1118"), null, new Rect(point, new Size(label.Width + 8, 16)), 2, 2);
        drawing.DrawText(label, point + new Vector(4, 0));
    }

    private static SolidColorBrush Brush(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

    private static void DrawScene(DrawingContext drawing, Rect region, int variant)
    {
        if (region.IsEmpty || region.Width <= 0 || region.Height <= 0) return;
        drawing.PushClip(new RectangleGeometry(region));
        drawing.PushTransform(new MatrixTransform(region.Width, 0, 0, region.Height, region.X, region.Y));
        var sky = variant % 3 == 0 ? "#438DCF" : variant % 3 == 1 ? "#367DAE" : "#547CA5";
        drawing.DrawRectangle(new LinearGradientBrush((Color)ColorConverter.ConvertFromString(sky), Color.FromRgb(156, 197, 220), 90),
            null, new Rect(0, 0, 1, .66));
        drawing.DrawRectangle(new LinearGradientBrush(Color.FromRgb(56, 125, 145), Color.FromRgb(10, 39, 53), 90),
            null, new Rect(0, .56, 1, .44));
        var shift = (variant % 4 - 1) * .043;
        Mountain(drawing, "#375566", [(-.12,.57), (.13,.44), (.25+shift,.22), (.35,.39), (.47,.32), (.58,.55), (.78,.25), (.97,.49), (1.15,.57)]);
        Mountain(drawing, "#D3E0E4", [(.17+shift,.35), (.25+shift,.22), (.34,.38), (.26,.32), (.25,.36), (.22,.32)]);
        Mountain(drawing, "#9BB0BB", [(.66,.42), (.78,.25), (.89,.40), (.81,.36), (.8,.40), (.76,.35)]);
        Mountain(drawing, "#254E43", [(-.12,.6), (.02,.45), (.14,.46), (.27,.56), (.46,.58), (.64,.53), (.77,.47), (.92,.51), (1.1,.42), (1.1,.61)]);
        Mountain(drawing, "#1D3937", [(-.05,.72), (.08,.69), (.22,.76), (.32,.86), (.26,1.04), (-.05,1.04)]);
        Mountain(drawing, "#406B67", [(.57,1.03), (.74,.91), (.85,.87), (1.04,.77), (1.04,1.03)]);
        drawing.Pop();
        drawing.Pop();
    }

    private static void Mountain(DrawingContext drawing, string color, (double X, double Y)[] points)
    {
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(new Point(points[0].X, points[0].Y), true, true);
            path.PolyLineTo(points.Skip(1).Select(p => new Point(p.X, p.Y)).ToArray(), true, false);
        }
        drawing.DrawGeometry(Brush(color), null, geometry);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Output is not null && Frame is not null)
        {
            if (e.ClickCount == 2)
            {
                inspectionZoom = 1;
                inspectionPan = default;
                InvalidateVisual();
            }
            else
            {
                dragStart = e.GetPosition(this);
                CaptureMouse();
            }
            e.Handled = true;
            return;
        }
        if (Correction is null) return;
        var point = e.GetPosition(this);
        if (!IsCorrectedView && Viewport is not null && !BeginViewportResize(point) && !MoveViewport(point, clamp: false)) return;
        dragStart = point;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (Output is not null && IsMouseCaptured && dragStart is { } start)
        {
            var position = e.GetPosition(this);
            inspectionPan += position - start;
            dragStart = position;
            InvalidateVisual();
            return;
        }
        if (dragStart is not { } previous || Correction is not { } correction || !IsMouseCaptured) return;
        var current = e.GetPosition(this);
        if (!IsCorrectedView && Viewport is not null)
        {
            if (resizingViewport) ResizeViewport(current);
            else MoveViewport(current, clamp: true);
            return;
        }
        correction.Yaw = Math.Clamp(correction.Yaw + (current.X - previous.X) * .35, -180, 180);
        correction.Pitch = Math.Clamp(correction.Pitch - (current.Y - previous.Y) * .35, -90, 90);
        dragStart = current;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        dragStart = null;
        resizingViewport = false;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Output is not null && Frame is { } image)
        {
            var fit = FrameRegion(image);
            var old = InspectionRegion(fit);
            var next = Math.Clamp(inspectionZoom * Math.Pow(1.25, e.Delta / 120d), 1, 16);
            var cursor = e.GetPosition(this);
            var factor = next / inspectionZoom;
            inspectionZoom = next;
            inspectionPan = new Vector(cursor.X + (old.X - cursor.X) * factor + old.Width * factor / 2 - ActualWidth / 2,
                cursor.Y + (old.Y - cursor.Y) * factor + old.Height * factor / 2 - ActualHeight / 2);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (Correction is not { AllowsManualFov: true } correction) return;
        correction.Fov = Math.Clamp(correction.Fov - Math.Sign(e.Delta) * 4, 20, correction.MaximumOutputFov);
        e.Handled = true;
    }

    private Rect InspectionRegion(Rect fit)
    {
        var width = fit.Width * inspectionZoom;
        var height = fit.Height * inspectionZoom;
        var dx = Math.Max(0, (width - ActualWidth) / 2);
        var dy = Math.Max(0, (height - ActualHeight) / 2);
        inspectionPan = new Vector(Math.Clamp(inspectionPan.X, -dx, dx), Math.Clamp(inspectionPan.Y, -dy, dy));
        return new Rect((ActualWidth - width) / 2 + inspectionPan.X, (ActualHeight - height) / 2 + inspectionPan.Y, width, height);
    }
}
