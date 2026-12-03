using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VRThumbnailMaker.Core.Models;
using Vector = System.Windows.Vector;

namespace VRThumbnailMaker.App.Controls;

public sealed partial class PreviewSurface
{
    private Point? viewportResizeHandle;
    private bool resizingViewport;
    private Point resizeStart;
    private double resizeStartFov;
    private Vector resizeAxis;
    private Vector handleOffset;
    private double degreesPerPixel;

    public static readonly DependencyProperty ViewportProperty = DependencyProperty.Register(nameof(Viewport), typeof(VrTransform),
        typeof(PreviewSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public VrTransform? Viewport { get => (VrTransform?)GetValue(ViewportProperty); set => SetValue(ViewportProperty, value); }
    public static readonly DependencyProperty ShowProjectionGuidesProperty = DependencyProperty.Register(nameof(ShowProjectionGuides),
        typeof(bool), typeof(PreviewSurface), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public bool ShowProjectionGuides { get => (bool)GetValue(ShowProjectionGuidesProperty); set => SetValue(ShowProjectionGuidesProperty, value); }
    public bool IsCorrectedView { get; set; }

    private Rect FrameRegion(ImageSource image)
    {
        var aspect = image.Width / image.Height;
        var width = Math.Min(ActualWidth, ActualHeight * aspect);
        var height = width / aspect;
        return new((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
    }

    private static Rect EyeRegion(Rect frame, VrTransform view)
    {
        if (view.Mapping?.Layout == StereoLayout.Mono) return frame;
        if (view.Mapping?.Layout == StereoLayout.TopBottom)
            return view.Eye switch
            {
                StereoEye.Left => new(frame.X, frame.Y, frame.Width, frame.Height / 2),
                StereoEye.Right => new(frame.X, frame.Y + frame.Height / 2, frame.Width, frame.Height / 2),
                _ => frame
            };
        return view.Eye switch
    {
        StereoEye.Left => new(frame.X, frame.Y, frame.Width / 2, frame.Height),
        StereoEye.Right => new(frame.X + frame.Width / 2, frame.Y, frame.Width / 2, frame.Height),
        _ => frame
        };
    }

    private static bool HasViewport(VrTransform? view) => view is not null &&
        view.Mapping?.Output != OutputProjection.Original &&
        (view.Projection != VrProjection.None || view.Mapping?.Input is not (null or InputProjection.Legacy));

    private void DrawViewport(DrawingContext drawing, Rect frame)
    {
        viewportResizeHandle = null;
        if (Viewport is not { } view || !HasViewport(view)) return;
        if (IsCorrectedView)
        {
            if (ShowProjectionGuides)
                DrawProjectionGuides(drawing, frame, (x, y) => new Point(
                    frame.X + (x + 1) * frame.Width / 2, frame.Y + (1 - y) * frame.Height / 2));
            return;
        }
        var eye = EyeRegion(frame, view);
        var pen = new Pen(Brush("#55C7FF"), 2);
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(view.Yaw)) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -Radians(view.Pitch)) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(view.Roll));
        var size = view.PreviewSize;
        var eyeSize = Frame is { } frameImage ? EyePixelSize(frameImage, view) : default;
        Point? Project(float x, float y)
        {
            var ray = Vector3.Transform(ProjectionGeometry.OutputRay(view, x, y, (double)size.Width / size.Height), rotation);
            return ProjectionGeometry.InputUv(view, ray, eyeSize) is { } uv
                ? new(eye.X + eye.Width * uv.X, eye.Y + eye.Height * uv.Y) : null;
        }

        drawing.PushClip(new RectangleGeometry(eye));
        Vector2[] corners = [new(-1, 1), new(1, 1), new(1, -1), new(-1, -1)];
        for (var side = 0; side < corners.Length; side++)
        {
            Point? previous = null;
            for (var step = 0; step <= 24; step++)
            {
                var point = Vector2.Lerp(corners[side], corners[(side + 1) % corners.Length], step / 24f);
                var next = Project(point.X, point.Y);
                if (previous is { } from && next is { } to &&
                    Math.Abs(from.X - to.X) < eye.Width / 4 && Math.Abs(from.Y - to.Y) < eye.Height / 4)
                    drawing.DrawLine(pen, from, to);
                previous = next;
            }
        }
        if (Project(0, 0) is { } center)
        {
            drawing.DrawLine(pen, center - new Vector(6, 0), center + new Vector(6, 0));
            drawing.DrawLine(pen, center - new Vector(0, 6), center + new Vector(0, 6));
            var edge = Project(1, 0);
            if (edge is not { } right || !eye.Contains(right))
                edge = Project(-1, 0);
            if (edge is not { } leftOrRight || !eye.Contains(leftOrRight))
                edge = Project(0, 1);
            if (edge is not { } upperOrSide || !eye.Contains(upperOrSide))
                edge = Project(0, -1);
            if (edge is { } handle && eye.Contains(handle))
            {
                viewportResizeHandle = handle;
                handleOffset = handle - center;
                drawing.DrawRectangle(Brush("#0D1117"), pen, new Rect(handle.X - 4, handle.Y - 4, 8, 8));
            }
        }
        if (ShowProjectionGuides) DrawProjectionGuides(drawing, eye, Project);
        drawing.Pop();
    }

    private static void DrawProjectionGuides(DrawingContext drawing, Rect region, Func<float, float, Point?> project)
    {
        DrawAxis(Brush("#BCFF55"), horizontal: true);
        DrawAxis(Brush("#FF63D8"), horizontal: false);
        if (project(0, 0) is { } center)
            drawing.DrawEllipse(Brush("#57E6FF"), new Pen(Brush("#0D1117"), 1.5), center, 4, 4);

        void DrawAxis(Brush brush, bool horizontal)
        {
            var outline = new Pen(Brush("#B00D1117"), 3.5);
            var line = new Pen(brush, 1.5);
            Point? previous = null;
            for (var step = 0; step <= 48; step++)
            {
                var value = step / 24f - 1;
                var point = horizontal ? project(value, 0) : project(0, value);
                if (point is { } to && previous is { } from &&
                    Math.Abs(to.X - from.X) < region.Width / 4 && Math.Abs(to.Y - from.Y) < region.Height / 4)
                {
                    drawing.DrawLine(outline, from, to);
                    drawing.DrawLine(line, from, to);
                }
                if (point is { } marker && step is 12 or 36)
                    drawing.DrawEllipse(brush, outline, marker, 3, 3);
                previous = point;
            }
        }
    }

    private bool BeginViewportResize(Point point)
    {
        if (Frame is null || !HasViewport(Viewport) ||
            Correction is not { AllowsManualFov: true } correction || viewportResizeHandle is not { } handle ||
            (point - handle).Length > 10 || handleOffset.Length < 1) return false;

        resizingViewport = true;
        resizeStart = point;
        resizeStartFov = Viewport!.HorizontalFov;
        resizeAxis = handleOffset / handleOffset.Length;
        degreesPerPixel = resizeStartFov / Math.Max(12, handleOffset.Length);
        return true;
    }

    private void ResizeViewport(Point point)
    {
        if (Correction is not { } correction) return;
        correction.Fov = Math.Clamp(resizeStartFov + Vector.Multiply(point - resizeStart, resizeAxis) * degreesPerPixel, 20, correction.MaximumOutputFov);
    }

    private bool MoveViewport(Point point, bool clamp)
    {
        if (Frame is not { } image || Viewport is not { } view || !HasViewport(view) ||
            Correction is not { } correction) return false;
        var eye = EyeRegion(FrameRegion(image), view);
        if (eye.Width <= 0 || eye.Height <= 0 || (!clamp && !eye.Contains(point))) return false;
        var uv = new Vector2((float)Math.Clamp((point.X - eye.X) / eye.Width, 0, 1),
            (float)Math.Clamp((point.Y - eye.Y) / eye.Height, 0, 1));
        if (ProjectionGeometry.InputRay(view, uv, EyePixelSize(image, view)) is not { } ray) return false;
        correction.Yaw = Math.Atan2(ray.X, ray.Z) * 180 / Math.PI;
        correction.Pitch = Math.Asin(Math.Clamp(ray.Y, -1, 1)) * 180 / Math.PI;
        return true;
    }

    private static Vector2 EyePixelSize(ImageSource image, VrTransform view)
    {
        var size = image is BitmapSource bitmap ? new Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight)
            : new Rect(0, 0, image.Width, image.Height);
        var region = EyeRegion(size, view);
        return new((float)region.Width, (float)region.Height);
    }

    private static float Radians(double degrees) => (float)(degrees * Math.PI / 180);
}
