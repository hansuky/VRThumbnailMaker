using System.Numerics;
using System.Windows;
using System.Windows.Media;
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

    private Rect FrameRegion(ImageSource image)
    {
        var aspect = image.Width / image.Height;
        var width = Math.Min(ActualWidth, ActualHeight * aspect);
        var height = width / aspect;
        return new((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
    }

    private static Rect EyeRegion(Rect frame, StereoEye eye) => eye switch
    {
        StereoEye.Left => new(frame.X, frame.Y, frame.Width / 2, frame.Height),
        StereoEye.Right => new(frame.X + frame.Width / 2, frame.Y, frame.Width / 2, frame.Height),
        _ => frame
    };

    private void DrawViewport(DrawingContext drawing, Rect frame)
    {
        viewportResizeHandle = null;
        if (Viewport is not { Projection: not VrProjection.None } view) return;
        var eye = EyeRegion(frame, view.Eye);
        var pen = new Pen(Brush("#55C7FF"), 2);
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(view.Yaw)) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -Radians(view.Pitch)) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(view.Roll));
        var horizontal = MathF.Tan(Radians(view.PerspectiveFov) / 2);
        var size = view.PreviewSize;
        var vertical = horizontal * size.Height / size.Width;
        var wide = (float)view.WideHalfAngleRadians;
        Point? Project(float x, float y)
        {
            var direction = wide > 0
                ? new Vector3(MathF.Sin(x * wide), y * vertical, MathF.Cos(x * wide))
                : new Vector3(x * horizontal, y * vertical, 1);
            var ray = Vector3.Transform(Vector3.Normalize(direction), rotation);
            if (ray.Z < 0) return null;
            if (view.Projection == VrProjection.Equirectangular180)
                return new(eye.X + eye.Width * (.5 + Math.Atan2(ray.X, ray.Z) / Math.PI),
                    eye.Y + eye.Height * (.5 - Math.Asin(Math.Clamp(ray.Y, -1, 1)) / Math.PI));
            var planar = new Vector2(ray.X, -ray.Y);
            var radius = Math.Acos(Math.Clamp(ray.Z, 0, 1)) / Math.PI;
            var offset = planar.LengthSquared() > 1e-12f ? Vector2.Normalize(planar) * (float)radius : Vector2.Zero;
            return new(eye.X + eye.Width * (.5 + offset.X), eye.Y + eye.Height * (.5 + offset.Y));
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
                if (previous is { } from && next is { } to) drawing.DrawLine(pen, from, to);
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
        drawing.Pop();
    }

    private bool BeginViewportResize(Point point)
    {
        if (Frame is null || Viewport is not { Projection: not VrProjection.None } ||
            Correction is not { } correction || viewportResizeHandle is not { } handle ||
            (point - handle).Length > 10 || handleOffset.Length < 1) return false;

        resizingViewport = true;
        resizeStart = point;
        resizeStartFov = correction.Fov;
        resizeAxis = handleOffset / handleOffset.Length;
        degreesPerPixel = resizeStartFov / Math.Max(12, handleOffset.Length);
        return true;
    }

    private void ResizeViewport(Point point)
    {
        if (Correction is not { } correction) return;
        correction.Fov = Math.Clamp(resizeStartFov + Vector.Multiply(point - resizeStart, resizeAxis) * degreesPerPixel, 20, VrTransform.MaximumHorizontalFov);
    }

    private bool MoveViewport(Point point, bool clamp)
    {
        if (Frame is not { } image || Viewport is not { Projection: not VrProjection.None } view ||
            Correction is not { } correction) return false;
        var eye = EyeRegion(FrameRegion(image), view.Eye);
        if (eye.Width <= 0 || eye.Height <= 0 || (!clamp && !eye.Contains(point))) return false;
        var x = Math.Clamp((point.X - eye.X) / eye.Width, 0, 1) - .5;
        var y = .5 - Math.Clamp((point.Y - eye.Y) / eye.Height, 0, 1);
        if (view.Projection == VrProjection.EquidistantFisheye180)
        {
            var radius = Math.Sqrt(x * x + y * y);
            if (!clamp && radius > .5) return false;
            var angle = Math.Min(radius, .5) * Math.PI;
            var scale = radius > 0 ? Math.Sin(angle) / radius : 0;
            correction.Yaw = Math.Atan2(x * scale, Math.Cos(angle)) * 180 / Math.PI;
            correction.Pitch = Math.Asin(Math.Clamp(y * scale, -1, 1)) * 180 / Math.PI;
        }
        else
        {
            correction.Yaw = x * 180;
            correction.Pitch = y * 180;
        }
        return true;
    }

    private static float Radians(double degrees) => (float)(degrees * Math.PI / 180);
}
