using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using VRThumbnailMaker.Core.Models;

namespace VRThumbnailMaker.Media.Rendering;

public sealed unsafe class D3D11VrRenderer : IDisposable
{
    private readonly object gate = new();
    private ID3D11Device? device;
    private ID3D11DeviceContext? context;
    private ID3D11VertexShader? vertex;
    private ID3D11PixelShader? pixel;
    private ID3D11SamplerState? sampler;
    private ID3D11Buffer? constants;
    private ID3D11Texture2D? input;
    private ID3D11ShaderResourceView? inputView;
    private ID3D11Texture2D? target;
    private ID3D11RenderTargetView? targetView;
    private ID3D11Texture2D? staging;
    private VideoProcessor? videoProcessor;
    private CudaD3D11Planes? cudaPlanes;
    private bool cudaActive;
    private YuvSettings yuv;
    private readonly bool independentDevice = true;
    private TimeSpan timestamp;
    private bool disposed;

    public D3D11VrRenderer(GpuAdapter? adapter, bool useWarp = false)
    {
        if (adapter is not null && useWarp) throw new ArgumentException("WARP does not use a physical adapter.", nameof(adapter));
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            IDXGIAdapter1? selected = null;
            if (adapter is not null)
                factory.EnumAdapters1((uint)adapter.Index, out selected).CheckError();
            using (selected)
            {
                var driver = selected is not null ? DriverType.Unknown : useWarp ? DriverType.Warp : DriverType.Hardware;
                D3D11.D3D11CreateDevice(selected, driver, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0],
                    out device, out _, out context).CheckError();
            }
            CreatePipeline();
        }
        catch { Dispose(); throw; }
    }

    internal D3D11VrRenderer(nint decoderDevice)
    {
        independentDevice = false;
        try
        {
            Marshal.AddRef(decoderDevice);
            device = new ID3D11Device(decoderDevice);
            context = device.ImmediateContext;
            CreatePipeline();
        }
        catch { Dispose(); throw; }
    }

    private void CreatePipeline()
    {
        using var shader = typeof(D3D11VrRenderer).Assembly.GetManifestResourceStream("VRThumbnailMaker.Media.Projection.VrProjection.hlsl")!;
        using var reader = new StreamReader(shader);
        var code = reader.ReadToEnd();
        vertex = device!.CreateVertexShader(HlslCompiler.Compile(code, "VertexMain", "vs_5_0"));
        pixel = device.CreatePixelShader(HlslCompiler.Compile(code, "PixelMain", "ps_5_0"));
        sampler = device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
        constants = device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<ShaderConstants>(), BindFlags.ConstantBuffer));
    }

    private void PrepareInput(int width, int height, BindFlags flags)
    {
        if (input is not null && input.Description.Width == width && input.Description.Height == height &&
            input.Description.BindFlags == flags && inputView is not null) return;
        videoProcessor?.Dispose();
        videoProcessor = null;
        inputView?.Dispose();
        input?.Dispose();
        inputView = null;
        input = null;
        input = device!.CreateTexture2D(Description(width, height, flags));
        inputView = device.CreateShaderResourceView(input);
    }

    public void Upload(BgraFrame frame)
    {
        if (frame.Width is < 1 or > 8192 || frame.Height is < 1 or > 8192 || frame.Pixels.Length != checked(frame.Stride * frame.Height))
            throw new ArgumentException("Invalid BGRA input size.", nameof(frame));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            PrepareInput(frame.Width, frame.Height, BindFlags.ShaderResource);
            cudaActive = false;
            fixed (byte* source = frame.Pixels)
                context!.UpdateSubresource(input!, 0, null, (nint)source, (uint)frame.Stride, 0);
            timestamp = frame.Timestamp;
        }
    }

    internal void UploadDecoderTexture(nint texturePointer, uint slice, int width, int height, ColorSpaceType sourceColor,
        TimeSpan pts)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Marshal.AddRef(texturePointer);
            using var texture = new ID3D11Texture2D(texturePointer);
            if (texture.Description.Format is not (Format.NV12 or Format.P010))
                throw new NotSupportedException($"GPU frame format {texture.Description.Format} is not supported.");
            PrepareInput(width, height, BindFlags.ShaderResource | BindFlags.RenderTarget);
            videoProcessor ??= new VideoProcessor(device!, context!, input!, width, height);
            videoProcessor.Convert(texture, slice, sourceColor);
            cudaActive = false;
            timestamp = pts;
        }
    }

    internal void UploadCudaPlanes(nint cudaContext, nuint luma, int lumaPitch, nuint chroma, int chromaPitch,
        int width, int height, bool p010, bool fullRange, float kr, float kb, TimeSpan pts)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (cudaPlanes is null || cudaPlanes.Width != width || cudaPlanes.Height != height || cudaPlanes.P010 != p010)
            {
                cudaPlanes?.Dispose();
                cudaPlanes = null;
                cudaPlanes = new(device!, cudaContext, width, height, p010);
            }
            cudaPlanes.Copy(luma, lumaPitch, chroma, chromaPitch);
            var unit = p010 ? 64f / 65535 : 1f / 255;
            yuv = new(fullRange ? 0 : (p010 ? 64 : 16) * unit, (p010 ? 512 : 128) * unit,
                1 / (unit * (fullRange ? (p010 ? 1023 : 255) : (p010 ? 876 : 219))),
                1 / (unit * (fullRange ? (p010 ? 1023 : 255) : (p010 ? 896 : 224))), kr, kb);
            cudaActive = true;
            timestamp = pts;
        }
    }

    public BgraFrame Render(VrTransform transform, int width, int height)
    {
        if (width is < 1 or > 8192 || height is < 1 or > 8192) throw new ArgumentOutOfRangeException(nameof(width));
        if (!double.IsFinite(transform.HorizontalFov) || transform.HorizontalFov is <= 0 or > 360 ||
            !double.IsFinite(transform.Yaw) || !double.IsFinite(transform.Pitch) || !double.IsFinite(transform.Roll) ||
            !Enum.IsDefined(transform.Eye) || !Enum.IsDefined(transform.Projection))
            throw new ArgumentException("Invalid projection parameters.", nameof(transform));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var source = cudaActive ? cudaPlanes?.LumaView : inputView;
            if (source is null) throw new InvalidOperationException("Upload a source frame first.");
            var layout = transform.Mapping?.Layout ?? StereoLayout.SideBySide;
            if (transform.Eye != StereoEye.None && layout != StereoLayout.Mono)
            {
                var splitSize = layout == StereoLayout.TopBottom
                    ? cudaActive ? cudaPlanes!.Height : (int)input!.Description.Height
                    : cudaActive ? cudaPlanes!.Width : (int)input!.Description.Width;
                if (splitSize < 2) throw new ArgumentException("Stereo splitting requires at least two source pixels along the split axis.", nameof(transform));
            }
            try
            {
                ResizeTarget(width, height);
                var mapping = transform.Mapping;
                var (sourceHorizontal, sourceVertical) = ProjectionGeometry.SourceHalfAngles(mapping);
                var (outputHorizontal, outputVertical) = ProjectionGeometry.OutputHalfAngles(transform, (double)width / height);
                var values = new ShaderConstants
                {
                    TanHalfFov = MathF.Tan(Radians(transform.PerspectiveFov) / 2),
                    InverseAspect = (float)height / width,
                    Yaw = Radians(transform.Yaw),
                    Pitch = Radians(transform.Pitch),
                    Roll = Radians(transform.Roll),
                    Eye = (float)transform.Eye,
                    Projection = (float)transform.Projection,
                    WideHalfAngle = (float)transform.WideHalfAngleRadians,
                    YuvInput = cudaActive ? 1 : 0,
                    YOffset = yuv.YOffset, COffset = yuv.COffset, YScale = yuv.YScale, CScale = yuv.CScale,
                    CoefficientR = yuv.Kr, CoefficientB = yuv.Kb,
                    CenterStrength = (float)(Math.Clamp(transform.CenterMagnification, 100, 180) / 100 - 1),
                    EdgeStrength = (float)(Math.Clamp(transform.EdgeStretchCorrection, 0, 100) / 100),
                    RadialEdgeCorrection = transform.EdgeMode == EdgeStretchMode.Radial ? 1 : 0,
                    StereoLayout = (float)(mapping?.Layout ?? Core.Models.StereoLayout.SideBySide),
                    InputProjection = (float)(mapping?.Input ?? Core.Models.InputProjection.Legacy),
                    OutputProjection = (float)(mapping?.Output ?? Core.Models.OutputProjection.Legacy),
                    SourceHalfHorizontal = (float)sourceHorizontal, SourceHalfVertical = (float)sourceVertical,
                    OutputHalfHorizontal = (float)outputHorizontal, OutputHalfVertical = (float)outputVertical,
                    PaniniDistance = (float)Math.Clamp(mapping?.PaniniDistance ?? 1, .5, 2),
                    VerticalCompression = (float)Math.Clamp(mapping?.VerticalCompression ?? 0, 0, 1),
                    LensCenterX = (float)(mapping?.LensCenterX ?? .5), LensCenterY = (float)(mapping?.LensCenterY ?? .5),
                    LensRadius = (float)(mapping?.LensRadius ?? .5),
                    MaskLeft = (float)(mapping?.MaskLeft ?? 0), MaskTop = (float)(mapping?.MaskTop ?? 0),
                    MaskRight = (float)(mapping?.MaskRight ?? 0), MaskBottom = (float)(mapping?.MaskBottom ?? 0)
                };
                var immediate = context!;
                immediate.UpdateSubresource(constants!, 0, null, (nint)(&values), 0, 0);
                immediate.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                immediate.VSSetShader(vertex);
                immediate.PSSetShader(pixel);
                immediate.PSSetConstantBuffer(0, constants);
                immediate.PSSetShaderResource(0, source);
                if (cudaActive) immediate.PSSetShaderResource(1, cudaPlanes!.ChromaView!);
                immediate.PSSetSampler(0, sampler);
                immediate.OMSetRenderTargets(targetView!);
                immediate.RSSetViewport(new Vortice.Mathematics.Viewport(width, height));
                immediate.Draw(3, 0);
                immediate.UnsetRenderTargets();
                immediate.PSUnsetShaderResource(0);
                if (cudaActive) immediate.PSUnsetShaderResource(1);
                immediate.CopyResource(staging!, target!);
                immediate.Map(staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped).CheckError();
                try
                {
                    var stride = checked(width * 4);
                    var bytes = new byte[checked(stride * height)];
                    for (var row = 0; row < height; row++)
                        new ReadOnlySpan<byte>((byte*)mapped.DataPointer + row * (nint)mapped.RowPitch, stride).CopyTo(bytes.AsSpan(row * stride, stride));
                    return new(width, height, timestamp, bytes);
                }
                finally { immediate.Unmap(staging!, 0); }
            }
            catch (Exception error) when (device!.DeviceRemovedReason.Failure)
            {
                throw new InvalidOperationException($"Direct3D device lost: {device.DeviceRemovedReason}. Recreate the renderer and reupload the frame.", error);
            }
        }
    }

    private void ResizeTarget(int width, int height)
    {
        if (target is not null && target.Description.Width == width && target.Description.Height == height && staging is not null) return;
        targetView?.Dispose();
        target?.Dispose();
        staging?.Dispose();
        targetView = null;
        target = null;
        staging = null;
        target = device!.CreateTexture2D(Description(width, height, BindFlags.RenderTarget));
        targetView = device.CreateRenderTargetView(target);
        var description = Description(width, height, BindFlags.None);
        description.Usage = ResourceUsage.Staging;
        description.CPUAccessFlags = CpuAccessFlags.Read;
        staging = device.CreateTexture2D(description);
    }

    private static Texture2DDescription Description(int width, int height, BindFlags bind) => new()
    {
        Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
        Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Default, BindFlags = bind
    };

    private static float Radians(double value) => (float)(value * (Math.PI / 180));

    private readonly record struct YuvSettings(float YOffset, float COffset, float YScale, float CScale, float Kr, float Kb);

    [StructLayout(LayoutKind.Sequential, Size = 144)]
    private struct ShaderConstants
    {
        public float TanHalfFov, InverseAspect, Yaw, Pitch, Roll, Eye, Projection, WideHalfAngle;
        public float YuvInput, YOffset, COffset, YScale, CScale, CoefficientR, CoefficientB, CenterStrength;
        public float EdgeStrength, RadialEdgeCorrection;
        public float StereoLayout, InputProjection, OutputProjection, SourceHalfHorizontal, SourceHalfVertical,
            OutputHalfHorizontal, OutputHalfVertical, PaniniDistance, VerticalCompression, LensCenterX, LensCenterY, LensRadius;
        private float padding1, padding2;
        public float MaskLeft, MaskTop, MaskRight, MaskBottom;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (independentDevice) context?.ClearState();
            cudaPlanes?.Dispose();
            videoProcessor?.Dispose();
            staging?.Dispose();
            targetView?.Dispose();
            target?.Dispose();
            inputView?.Dispose();
            input?.Dispose();
            constants?.Dispose();
            sampler?.Dispose();
            pixel?.Dispose();
            vertex?.Dispose();
            context?.Dispose();
            device?.Dispose();
        }
    }
}
