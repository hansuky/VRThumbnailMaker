namespace VRThumbnailMaker.Core.Models;

public enum DecodeBackend { Cpu, Nvdec, D3D11Va, QuickSync }
public enum FrameSeekMode { Keyframe, AtOrAfter, Previous }
public enum StereoEye { None, Left, Right }
public enum VrProjection { None, Equirectangular180, EquidistantFisheye180 }
public enum EdgeStretchMode { Horizontal, Radial }
public enum StereoLayout { SideBySide, Mono, TopBottom }
public enum InputProjection { Legacy, Rectilinear, Equirectangular, Cylindrical, Equidistant, Equisolid, Stereographic, Orthographic, Cubemap, Eac }
public enum OutputProjection { Legacy, Rectilinear, Cylindrical, Panini, Equirectangular, Original }

public sealed record ProjectionMapping(
    StereoLayout Layout = StereoLayout.SideBySide, InputProjection Input = InputProjection.Legacy,
    OutputProjection Output = OutputProjection.Legacy, double SourceHorizontal = 180, double SourceVertical = 180,
    double OutputVertical = 0, double PaniniDistance = 1, double VerticalCompression = 0,
    double LensCenterX = .5, double LensCenterY = .5, double LensRadius = .5,
    double MaskLeft = 0, double MaskTop = 0, double MaskRight = 0, double MaskBottom = 0);

public sealed record GpuAdapter(int Index, string Name, uint VendorId, uint DeviceId, long DedicatedBytes, ulong Luid)
{
    public IReadOnlyList<DecodeBackend> PreferredBackends => VendorId switch
    {
        0x10DE => [DecodeBackend.Nvdec, DecodeBackend.D3D11Va, DecodeBackend.Cpu],
        0x8086 => [DecodeBackend.QuickSync, DecodeBackend.D3D11Va, DecodeBackend.Cpu],
        _ => [DecodeBackend.D3D11Va, DecodeBackend.Cpu]
    };
}

public sealed record MediaStream(int Index, string Kind, string Codec, string? Profile, int Width, int Height,
    double FramesPerSecond, long BitRate, string? PixelFormat, int BitDepth, string? ColorSpace, string? ColorRange,
    int SampleRate, int Channels, double? Rotation, IReadOnlyDictionary<string, string> Tags);

public sealed record VideoMetadata(string Path, long FileSize, TimeSpan? Duration, long BitRate, int VideoStreamIndex,
    IReadOnlyList<MediaStream> Streams, IReadOnlyDictionary<string, string> Tags)
{
    public MediaStream Video => Streams.Single(stream => stream.Index == VideoStreamIndex);
}

public sealed record BgraFrame(int Width, int Height, TimeSpan Timestamp, byte[] Pixels)
{
    public int Stride => checked(Width * 4);
}

public sealed record VrTransform(StereoEye Eye, VrProjection Projection, double HorizontalFov, double Yaw, double Pitch,
    double Roll, bool WideView = false, double OutputAspect = 16d / 9, double CenterMagnification = 100,
    double EdgeStretchCorrection = 0, EdgeStretchMode EdgeMode = EdgeStretchMode.Horizontal,
    ProjectionMapping? Mapping = null)
{
    public const double MaximumHorizontalFov = 200;
    private const double RectilinearLimit = 150;

    public double PerspectiveFov => Math.Min(HorizontalFov, RectilinearLimit);

    public double WideHalfAngleRadians
    {
        get
        {
            if (Projection == VrProjection.None) return 0;
            var fov = Math.Min(HorizontalFov, MaximumHorizontalFov);
            if (!WideView) return fov > RectilinearLimit ? fov * Math.PI / 360 : 0;
            var angle = fov <= RectilinearLimit ? Math.Min(fov * 1.25, 178)
                : 178 + (MaximumHorizontalFov - 178) * (fov - RectilinearLimit) / (MaximumHorizontalFov - RectilinearLimit);
            return angle * Math.PI / 360;
        }
    }
    public (int Width, int Height) PreviewSize => OutputAspect >= 16d / 9
        ? (960, (int)Math.Round(960 / OutputAspect))
        : ((int)Math.Round(540 * OutputAspect), 540);
}
