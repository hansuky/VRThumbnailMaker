using Vortice.DXGI;
using VRThumbnailMaker.Core.Models;

namespace VRThumbnailMaker.Infrastructure.Hardware;

public static class DxgiAdapters
{
    public static IReadOnlyList<GpuAdapter> Enumerate()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        var adapters = new List<GpuAdapter>();
        for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Success; index++)
        {
            using (adapter)
            {
                if (adapter is null) continue;
                var info = adapter.Description1;
                if ((info.Flags & AdapterFlags.Software) != 0) continue;
                var luid = info.Luid;
                adapters.Add(new((int)index, info.Description, (uint)info.VendorId, (uint)info.DeviceId,
                    checked((long)(ulong)info.DedicatedVideoMemory), ((ulong)(uint)luid.HighPart << 32) | (uint)luid.LowPart));
            }
        }
        return adapters;
    }
}
