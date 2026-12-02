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
        if (Output is { } output)
        {
            DrawOutput(drawing, bounds, output);
            return;
        }
        if (Frame is { } actual)
        {
            var region = FrameRegion(actual);
            drawing.DrawImage(actual, region);
            DrawViewport(drawing, region);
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
        var columns = output.IsGrid ? Math.Clamp(output.Cols, 1, 20) : 1;
        var rows = output.IsGrid ? Math.Clamp(output.Rows, 1, 20) : 1;
        var available = new Size(bounds.Width - 16, bounds.Height - 16);
        var aspect = (double)Math.Clamp(output.Width, 1, 16384) / Math.Clamp(output.Height, 1, 16384);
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
        var gap = Math.Min(Math.Clamp(output.Gap, 0, 64) * width / Math.Max(1, output.Width),
            Math.Min(width / (columns * 2), height / (rows * 2)));
        var cellWidth = (width - (columns + 1) * gap) / columns;
        var cellHeight = (height - (rows + 1) * gap) / rows;
        var aspectParts = output.Aspect?.Split(':');
        var cellAspect = aspectParts is { Length: 2 } &&
            double.TryParse(aspectParts[0], out var aspectWidth) && double.TryParse(aspectParts[1], out var aspectHeight) &&
            aspectWidth > 0 && aspectHeight > 0 && double.IsFinite(aspectWidth / aspectHeight) ? aspectWidth / aspectHeight : 0;
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var box = new Rect(region.X + gap + column * (cellWidth + gap), region.Y + gap + row * (cellHeight + gap), cellWidth, cellHeight);
                if (cellAspect > 0)
                {
                    var fittedWidth = Math.Min(box.Width, box.Height * cellAspect);
                    var fittedHeight = fittedWidth / cellAspect;
                    box = new Rect(box.X + (box.Width - fittedWidth) / 2, box.Y + (box.Height - fittedHeight) / 2, fittedWidth, fittedHeight);
                }
                var index = row * columns + column;
                if (Sample) DrawScene(drawing, box, index);
                else if (index == 0 && Frame is { } frame && box.Width > 0 && box.Height > 0)
                {
                    var scale = Math.Min(box.Width / frame.Width, box.Height / frame.Height);
                    var widthFit = frame.Width * scale;
                    var heightFit = frame.Height * scale;
                    drawing.DrawImage(frame, new Rect(box.X + (box.Width - widthFit) / 2, box.Y + (box.Height - heightFit) / 2,
                        widthFit, heightFit));
                }
                else drawing.DrawRectangle(Brush("#222D39"), new Pen(Brush("#35465A"), 1), box);
                if (output.Timestamps && box.Width > 54 && box.Height > 25)
                    DrawLabel(drawing, Sample ? TimeSpan.FromSeconds(index * Duration / (rows * columns)).ToString(@"mm\:ss") : "—", box.BottomLeft + new Vector(5, -19));
            }
        }
        if (output.VideoInfo)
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
        if (Correction is null) return;
        var point = e.GetPosition(this);
        if (Viewport is not null && !BeginViewportResize(point) && !MoveViewport(point, clamp: false)) return;
        dragStart = point;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragStart is not { } previous || Correction is not { } correction || !IsMouseCaptured) return;
        var current = e.GetPosition(this);
        if (Viewport is not null)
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
        if (Correction is not { AllowsManualFov: true } correction) return;
        correction.Fov = Math.Clamp(correction.Fov - Math.Sign(e.Delta) * 4, 20, correction.MaximumOutputFov);
        e.Handled = true;
    }
}
