using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace VRThumbnailMaker.Media.Rendering;

internal sealed unsafe class CudaD3D11Planes : IDisposable
{
    private const uint RegisterNone = 0;
    private readonly nint cudaContext;
    private ID3D11Texture2D? luma;
    private ID3D11Texture2D? chroma;
    private nint cudaLuma;
    private nint cudaChroma;

    public int Width { get; }
    public int Height { get; }
    public bool P010 { get; }
    public ID3D11ShaderResourceView? LumaView { get; private set; }
    public ID3D11ShaderResourceView? ChromaView { get; private set; }

    public CudaD3D11Planes(ID3D11Device device, nint cudaContext, int width, int height, bool p010)
    {
        this.cudaContext = cudaContext;
        Width = width;
        Height = height;
        P010 = p010;
        try
        {
            luma = Allocate(device, width, height, p010 ? Format.R16_UNorm : Format.R8_UNorm);
            chroma = Allocate(device, (width + 1) / 2, (height + 1) / 2, p010 ? Format.R16G16_UNorm : Format.R8G8_UNorm);
            LumaView = device.CreateShaderResourceView(luma);
            ChromaView = device.CreateShaderResourceView(chroma);
            using var scope = new CurrentContext(cudaContext);
            Check(cuGraphicsD3D11RegisterResource(out cudaLuma, luma.NativePointer, RegisterNone), "Register luma D3D11 texture");
            Check(cuGraphicsD3D11RegisterResource(out cudaChroma, chroma.NativePointer, RegisterNone), "Register chroma D3D11 texture");
        }
        catch { Dispose(); throw; }
    }

    public void Copy(nuint y, int yPitch, nuint uv, int uvPitch)
    {
        if (cudaLuma == 0 || cudaChroma == 0) throw new ObjectDisposedException(nameof(CudaD3D11Planes));
        var sampleBytes = P010 ? 2 : 1;
        var lumaBytes = Width * sampleBytes;
        var chromaBytes = ((Width + 1) / 2) * 2 * sampleBytes;
        if (y == 0 || uv == 0 || yPitch < lumaBytes || uvPitch < chromaBytes)
            throw new ArgumentException("Invalid CUDA image planes.");

        using var scope = new CurrentContext(cudaContext);
        Check(cuCtxSynchronize(), "Wait for CUDA decoder work");
        var resources = stackalloc nint[2] { cudaLuma, cudaChroma };
        Check(cuGraphicsMapResources(2, resources, 0), "Map CUDA/D3D11 plane textures");
        try
        {
            CopyPlane(cudaLuma, y, yPitch, lumaBytes, Height);
            CopyPlane(cudaChroma, uv, uvPitch, chromaBytes, (Height + 1) / 2);
        }
        finally { Check(cuGraphicsUnmapResources(2, resources, 0), "Unmap CUDA/D3D11 plane textures"); }
    }

    private static void CopyPlane(nint resource, nuint source, int pitch, int widthBytes, int height)
    {
        const int deviceMemory = 2, arrayMemory = 3;
        Check(cuGraphicsSubResourceGetMappedArray(out var array, resource, 0, 0), "Get mapped D3D11 CUDA array");
        var copy = new CudaCopy2D
        {
            SourceType = deviceMemory, SourceDevice = source, SourcePitch = (nuint)pitch,
            DestinationType = arrayMemory, DestinationArray = array,
            WidthBytes = (nuint)widthBytes, Height = (nuint)height
        };
        Check(cuMemcpy2D_v2(in copy), "Copy GPU plane to D3D11");
    }

    private static ID3D11Texture2D Allocate(ID3D11Device device, int width, int height, Format format) =>
        device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = format, SampleDescription = new SampleDescription(1, 0), BindFlags = BindFlags.ShaderResource
        });

    private static void Check(int code, string operation)
    {
        if (code == 0) return;
        var name = cuGetErrorName(code, out var pointer) == 0 ? Marshal.PtrToStringAnsi(pointer) : null;
        throw new InvalidOperationException($"{operation}: {name ?? $"CUDA error {code}"}.");
    }

    private readonly struct CurrentContext : IDisposable
    {
        public CurrentContext(nint context) => Check(cuCtxPushCurrent_v2(context), "Enter FFmpeg CUDA context");

        public void Dispose() => Check(cuCtxPopCurrent_v2(out _), "Leave FFmpeg CUDA context");
    }

    public void Dispose()
    {
        try
        {
            if (cudaLuma != 0 || cudaChroma != 0)
            {
                using var scope = new CurrentContext(cudaContext);
                if (cudaChroma != 0) _ = cuGraphicsUnregisterResource(cudaChroma);
                if (cudaLuma != 0) _ = cuGraphicsUnregisterResource(cudaLuma);
            }
        }
        catch (InvalidOperationException)
        {
            // A lost CUDA context already makes the registrations unusable.
        }
        finally
        {
            cudaLuma = 0;
            cudaChroma = 0;
            ChromaView?.Dispose();
            LumaView?.Dispose();
            chroma?.Dispose();
            luma?.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CudaCopy2D
    {
        public nuint SourceXBytes, SourceY;
        public int SourceType;
        public nint SourceHost;
        public nuint SourceDevice;
        public nint SourceArray;
        public nuint SourcePitch;
        public nuint DestinationXBytes, DestinationY;
        public int DestinationType;
        public nint DestinationHost;
        public nuint DestinationDevice;
        public nint DestinationArray;
        public nuint DestinationPitch, WidthBytes, Height;
    }

    [DllImport("nvcuda.dll")] private static extern int cuCtxPushCurrent_v2(nint context);
    [DllImport("nvcuda.dll")] private static extern int cuCtxPopCurrent_v2(out nint context);
    [DllImport("nvcuda.dll")] private static extern int cuCtxSynchronize();
    [DllImport("nvcuda.dll")] private static extern int cuGetErrorName(int error, out nint name);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsD3D11RegisterResource(out nint resource, nint texture, uint flags);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsUnregisterResource(nint resource);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsMapResources(uint count, nint* resources, nint stream);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsUnmapResources(uint count, nint* resources, nint stream);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsSubResourceGetMappedArray(out nint array, nint resource, uint index, uint level);
    [DllImport("nvcuda.dll")] private static extern int cuMemcpy2D_v2(in CudaCopy2D copy);
}
