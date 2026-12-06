using System.Numerics;

namespace VRThumbnailMaker.Core.Models;

public static class ProjectionGeometry
{
    private const double DegreesToHalfRadians = Math.PI / 360;

    public static (double Horizontal, double Vertical) OutputHalfAngles(VrTransform transform, double aspect)
    {
        var model = transform.Mapping;
        var projection = model?.Output ?? OutputProjection.Legacy;
        var limit = projection switch
        {
            OutputProjection.Rectilinear => 179,
            OutputProjection.Cylindrical or OutputProjection.Equirectangular => 360,
            _ => 200
        };
        var h = Math.Clamp(transform.HorizontalFov, 1, limit) * DegreesToHalfRadians;
        var distance = Math.Clamp(model?.PaniniDistance ?? 1, .5, 2);
        var auto = projection switch
        {
            OutputProjection.Rectilinear => Math.Atan(Math.Tan(h) / aspect),
            OutputProjection.Cylindrical => Math.Atan(h / aspect),
            OutputProjection.Panini => Math.Atan((distance + 1) * Math.Sin(h) / (distance + Math.Cos(h)) / aspect),
            _ => h / aspect
        };
        var verticalLimit = projection == OutputProjection.Equirectangular ? 180 : 179;
        var max = verticalLimit * DegreesToHalfRadians;
        var v = projection == OutputProjection.Equirectangular && model?.OutputVertical > 0
            ? Math.Clamp(model.OutputVertical * DegreesToHalfRadians, DegreesToHalfRadians, max)
            : Math.Clamp(auto, DegreesToHalfRadians, max);
        return (h, v);
    }

    public static (double Horizontal, double Vertical) SourceHalfAngles(ProjectionMapping? model)
    {
        var (horizontalLimit, verticalLimit) = SourceFovLimits(model?.Input ?? InputProjection.Legacy);
        return (Math.Clamp(model?.SourceHorizontal ?? 180, 1, horizontalLimit) * DegreesToHalfRadians,
            Math.Clamp(model?.SourceVertical ?? 180, 1, verticalLimit) * DegreesToHalfRadians);
    }

    public static (int Horizontal, int Vertical) SourceFovLimits(InputProjection input)
    {
        var horizontalLimit = input switch
        {
            InputProjection.Rectilinear => 179,
            InputProjection.Orthographic => 180,
            InputProjection.Stereographic => 359,
            _ => 360
        };
        var verticalLimit = input switch
        {
            InputProjection.Orthographic or InputProjection.Equirectangular => 180,
            InputProjection.Rectilinear or InputProjection.Cylindrical => 179,
            InputProjection.Stereographic => 359,
            _ => 360
        };
        return (horizontalLimit, verticalLimit);
    }

    public static Vector3 OutputRay(VrTransform transform, float x, float y, double aspect)
    {
        var model = transform.Mapping;
        var (h, v) = OutputHalfAngles(transform, aspect);
        var magnification = Math.Clamp(transform.CenterMagnification, 100, 180) / 100 - 1;
        var magnify = 1 + magnification * Math.Max(0, 1 - x * x) * Math.Max(0, 1 - y * y);
        x = (float)(x / magnify);
        y = (float)(y / magnify);
        var lon = x * h;
        switch (model?.Output)
        {
            case OutputProjection.Rectilinear:
                return Vector3.Normalize(new((float)(x * Math.Tan(h)), (float)(y * Math.Tan(v)), 1));
            case OutputProjection.Cylindrical:
                return Vector3.Normalize(new((float)Math.Sin(lon), (float)(y * Math.Tan(v)), (float)Math.Cos(lon)));
            case OutputProjection.Panini:
                var d = Math.Clamp(model.PaniniDistance, .5, 2);
                var coordinate = x * Math.Sin(h) / (d + Math.Cos(h));
                lon = Math.Atan(coordinate) + Math.Asin(Math.Clamp(d * coordinate / Math.Sqrt(1 + coordinate * coordinate), -1, 1));
                var scale = (d + 1) / (d + Math.Cos(lon));
                scale += (1 - scale) * Math.Clamp(model.VerticalCompression, 0, 1);
                return Vector3.Normalize(new((float)Math.Sin(lon), (float)(y * Math.Tan(v) / scale), (float)Math.Cos(lon)));
            case OutputProjection.Equirectangular:
                return Spherical(lon, y * v);
            default:
                var tangent = Math.Tan(transform.PerspectiveFov * DegreesToHalfRadians);
                var wide = transform.WideHalfAngleRadians;
                var strength = Math.Clamp(transform.EdgeStretchCorrection, 0, 100) / 100;
                var quarter = tangent / (Math.Sqrt(1 + tangent * tangent) + 1);
                if (strength > 0 && transform.EdgeMode == EdgeStretchMode.Radial)
                {
                    var radiusSquared = Math.Clamp(x * x + y * y - x * x * y * y, 0, 1);
                    var angularScale = (1 - quarter * quarter) / (1 - radiusSquared * quarter * quarter);
                    var scaleFactor = 1 + (angularScale - 1) * strength;
                    x = (float)(x * scaleFactor);
                    y = (float)(y * scaleFactor);
                }
                var horizontal = x * tangent;
                if (strength > 0 && transform.EdgeMode == EdgeStretchMode.Horizontal)
                {
                    if (wide > 0)
                    {
                        var angle = x * wide;
                        var longitude = angle + (2 * Math.Atan(x * Math.Tan(transform.WideHalfAngleRadians / 2)) - angle) * strength;
                        return Vector3.Normalize(new((float)Math.Sin(longitude), (float)(y * tangent / aspect), (float)Math.Cos(longitude)));
                    }
                    var u = x * quarter;
                    horizontal += (2 * u / (1 - u * u) - horizontal) * strength;
                }
                return wide > 0
                    ? Vector3.Normalize(new((float)Math.Sin(x * wide), (float)(y * tangent / aspect), (float)Math.Cos(x * wide)))
                    : Vector3.Normalize(new((float)horizontal, (float)(y * tangent / aspect), 1));
        }
    }

    private static InputProjection EffectiveInput(VrTransform transform) =>
        transform.Mapping?.Input is { } input && input != InputProjection.Legacy ? input :
        transform.Projection == VrProjection.EquidistantFisheye180 ? InputProjection.Equidistant : InputProjection.Equirectangular;

    public static Vector2? InputUv(VrTransform transform, Vector3 direction, Vector2 size = default)
    {
        var model = transform.Mapping;
        var input = EffectiveInput(transform);
        var legacy = model is null || model.Input == InputProjection.Legacy;
        if (legacy && direction.Z < 0) return null;
        var (h, v) = SourceHalfAngles(legacy ? null : model);
        var lon = Math.Atan2(direction.X, direction.Z);
        var lat = Math.Asin(Math.Clamp(direction.Y, -1, 1));
        Vector2 uv;
        if (input is InputProjection.Cubemap or InputProjection.Eac)
        {
            var faces = input == InputProjection.Cubemap ? CubeFaces : EacFaces;
            var frame = Vector2.Max(size, new(9));
            var index = 0;
            for (var candidate = 1; candidate < faces.Length; candidate++)
                if (Vector3.Dot(direction, faces[candidate].Normal) > Vector3.Dot(direction, faces[index].Normal))
                    index = candidate;
            var (normal, right, down) = faces[index];
            var scale = Vector3.Dot(direction, normal);
            var p = new Vector2(Vector3.Dot(direction, right), Vector3.Dot(direction, down)) / scale;
            var tile = new Vector2(index % 3, index / 3);
            if (input == InputProjection.Eac)
            {
                var pad = new Vector2(2) / frame;
                p = new((float)(.5 + 2 * Math.Atan(p.X) / Math.PI), (float)(.5 + 2 * Math.Atan(p.Y) / Math.PI));
                uv = new((tile.X + p.X) * (1 - 2 * pad.X) / 3 + pad.X, tile.Y * .5f + pad.Y + p.Y * (.5f - 2 * pad.Y));
            }
            else uv = (tile + (p + Vector2.One) / 2) / new Vector2(3, 2);
        }
        else if (input == InputProjection.Rectilinear)
        {
            if (direction.Z <= 0) return null;
            uv = new((float)(.5 + direction.X / (2 * direction.Z * Math.Tan(h))),
                (float)(.5 - direction.Y / (2 * direction.Z * Math.Tan(v))));
        }
        else if (input is InputProjection.Equirectangular or InputProjection.Cylindrical)
        {
            var y = input == InputProjection.Cylindrical ? Math.Tan(lat) / Math.Tan(v) : lat / v;
            uv = new((float)(.5 + lon / (2 * h)), (float)(.5 - y / 2));
        }
        else
        {
            if (input == InputProjection.Orthographic && direction.Z < 0) return null;
            var theta = Math.Acos(Math.Clamp(direction.Z, -1, 1));
            var planar = new Vector2(direction.X, -direction.Y);
            if (planar.LengthSquared() <= 1e-12f && direction.Z < 0) return null;
            var axis = planar.LengthSquared() > 1e-12f ? Vector2.Normalize(planar) : Vector2.Zero;
            var r = Radius(input, theta);
            var radial = new Vector2((float)(axis.X * r / Radius(input, h)), (float)(axis.Y * r / Radius(input, v)));
            if (radial.LengthSquared() > 1.000002f) return null;
            uv = new Vector2((float)(legacy ? .5 : model!.LensCenterX), (float)(legacy ? .5 : model!.LensCenterY)) +
                radial * (float)(legacy ? .5 : model!.LensRadius);
        }
        return InValidArea(legacy ? null : model, uv) ? uv : null;
    }

    public static Vector3? InputRay(VrTransform transform, Vector2 uv, Vector2 size = default)
    {
        var model = transform.Mapping;
        var input = EffectiveInput(transform);
        var legacy = model is null || model.Input == InputProjection.Legacy;
        if (!InValidArea(legacy ? null : model, uv)) return null;
        if (input is InputProjection.Cubemap or InputProjection.Eac)
        {
            var p = uv * new Vector2(3, 2);
            var row = Math.Min((int)p.Y, 1);
            if (input == InputProjection.Eac)
            {
                var pad = new Vector2(2) / Vector2.Max(size, new(9));
                p.X = 3 * (uv.X - pad.X) / (1 - 2 * pad.X);
                p.Y = row + (uv.Y - row * .5f - pad.Y) / (.5f - 2 * pad.Y);
            }
            var column = Math.Clamp((int)p.X, 0, 2);
            p = Vector2.Clamp(2 * (p - new Vector2(column, row)) - Vector2.One, -Vector2.One, Vector2.One);
            if (input == InputProjection.Eac)
                p = new(MathF.Tan(MathF.PI / 4 * p.X), MathF.Tan(MathF.PI / 4 * p.Y));
            var (normal, right, down) = (input == InputProjection.Cubemap ? CubeFaces : EacFaces)[row * 3 + column];
            return Vector3.Normalize(normal + right * p.X + down * p.Y);
        }
        var (h, v) = SourceHalfAngles(legacy ? null : model);
        var x = uv.X - .5;
        var y = .5 - uv.Y;
        if (input == InputProjection.Rectilinear)
            return Vector3.Normalize(new((float)(x * 2 * Math.Tan(h)), (float)(y * 2 * Math.Tan(v)), 1));
        if (input is InputProjection.Equirectangular or InputProjection.Cylindrical)
            return Spherical(x * 2 * h, input == InputProjection.Cylindrical ? Math.Atan(y * 2 * Math.Tan(v)) : y * 2 * v);
        var lensRadius = legacy ? .5 : model!.LensRadius;
        x = (uv.X - (legacy ? .5 : model!.LensCenterX)) / lensRadius;
        y = ((legacy ? .5 : model!.LensCenterY) - uv.Y) / lensRadius;
        if (x * x + y * y > 1) return null;
        var rx = x * Radius(input, h);
        var ry = y * Radius(input, v);
        var r = Math.Sqrt(rx * rx + ry * ry);
        var theta = input switch
        {
            InputProjection.Equisolid => 2 * Math.Asin(Math.Clamp(r, 0, 1)),
            InputProjection.Stereographic => 2 * Math.Atan(r),
            InputProjection.Orthographic => Math.Asin(Math.Clamp(r, 0, 1)),
            _ => r
        };
        var scale = r > 0 ? Math.Sin(theta) / r : 0;
        return new((float)(rx * scale), (float)(ry * scale), (float)Math.Cos(theta));
    }

    private static bool InValidArea(ProjectionMapping? model, Vector2 uv) =>
        uv.X >= (model?.MaskLeft ?? 0) && uv.X <= 1 - (model?.MaskRight ?? 0) &&
        uv.Y >= (model?.MaskTop ?? 0) && uv.Y <= 1 - (model?.MaskBottom ?? 0);

    // FFmpeg v360 c3x2 defaults and the fixed 3x2 EAC layout, in display order.
    private static readonly (Vector3 Normal, Vector3 Right, Vector3 Down)[] CubeFaces =
    [
        (Vector3.UnitX, -Vector3.UnitZ, -Vector3.UnitY),
        (-Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitY),
        (Vector3.UnitY, Vector3.UnitX, Vector3.UnitZ),
        (-Vector3.UnitY, Vector3.UnitX, -Vector3.UnitZ),
        (Vector3.UnitZ, Vector3.UnitX, -Vector3.UnitY),
        (-Vector3.UnitZ, -Vector3.UnitX, -Vector3.UnitY)
    ];

    private static readonly (Vector3 Normal, Vector3 Right, Vector3 Down)[] EacFaces =
    [
        CubeFaces[1], CubeFaces[4], CubeFaces[0],
        (-Vector3.UnitY, -Vector3.UnitZ, -Vector3.UnitX),
        (-Vector3.UnitZ, -Vector3.UnitY, -Vector3.UnitX),
        (Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitX)
    ];

    private static Vector3 Spherical(double longitude, double latitude) =>
        new((float)(Math.Cos(latitude) * Math.Sin(longitude)), (float)Math.Sin(latitude), (float)(Math.Cos(latitude) * Math.Cos(longitude)));

    private static double Radius(InputProjection input, double theta) => input switch
    {
        InputProjection.Equisolid => Math.Sin(theta / 2),
        InputProjection.Stereographic => Math.Tan(theta / 2),
        InputProjection.Orthographic => Math.Sin(theta),
        _ => theta
    };
}
