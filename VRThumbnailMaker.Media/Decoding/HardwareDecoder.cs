using System.Globalization;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.FFmpeg;

namespace VRThumbnailMaker.Media.Decoding;

internal static unsafe class HardwareDecoder
{
    public static AVHWDeviceType DeviceType(DecodeBackend backend) => backend switch
    {
        DecodeBackend.Nvdec => AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA,
        DecodeBackend.D3D11Va => AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA,
        DecodeBackend.QuickSync => AVHWDeviceType.AV_HWDEVICE_TYPE_QSV,
        _ => AVHWDeviceType.AV_HWDEVICE_TYPE_NONE
    };

    public static AVCodec* Find(AVCodecID id, DecodeBackend backend)
    {
        if (backend == DecodeBackend.Cpu) return ffmpeg.avcodec_find_decoder(id);
        if (backend == DecodeBackend.QuickSync) return ffmpeg.avcodec_find_decoder_by_name($"{ffmpeg.avcodec_get_name(id)}_qsv");
        void* iterator = null;
        AVCodec* codec;
        while ((codec = ffmpeg.av_codec_iterate(&iterator)) != null)
            if (codec->id == id && ffmpeg.av_codec_is_decoder(codec) != 0 &&
                FindPixelFormat(codec, DeviceType(backend)) != AVPixelFormat.AV_PIX_FMT_NONE)
                return codec;
        return null;
    }

    public static AVPixelFormat FindPixelFormat(AVCodec* codec, AVHWDeviceType type)
    {
        for (var index = 0; ; index++)
        {
            var config = ffmpeg.avcodec_get_hw_config(codec, index);
            if (config == null) break;
            const int hardwareDeviceContext = 1; // AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX
            if (config->device_type == type && (config->methods & hardwareDeviceContext) != 0)
                return config->pix_fmt;
        }
        return AVPixelFormat.AV_PIX_FMT_NONE;
    }

    public static AVBufferRef* Create(DecodeBackend backend, GpuAdapter? adapter)
    {
        AVBufferRef* device = null;
        var index = adapter?.Index.ToString(CultureInfo.InvariantCulture);
        if (backend == DecodeBackend.Nvdec && adapter is not null)
            index = FindCudaOrdinal(adapter).ToString(CultureInfo.InvariantCulture);

        if (backend == DecodeBackend.QuickSync)
        {
            AVBufferRef* d3d = null;
            try
            {
                FfmpegRuntime.Check(ffmpeg.av_hwdevice_ctx_create(&d3d, DeviceType(DecodeBackend.D3D11Va), index, null, 0),
                    "Create Quick Sync D3D11 child device");
                FfmpegRuntime.Check(ffmpeg.av_hwdevice_ctx_create_derived(&device, DeviceType(backend), d3d, 0), "Create Quick Sync device");
            }
            finally { ffmpeg.av_buffer_unref(&d3d); }
        }
        else
        {
            FfmpegRuntime.Check(ffmpeg.av_hwdevice_ctx_create(&device, DeviceType(backend), index, null, 0), $"Create {backend} device");
        }
        return device;
    }

    private static int FindCudaOrdinal(GpuAdapter adapter)
    {
        if (cuInit(0) != 0 || cuDeviceGetCount(out var count) != 0)
            throw new NotSupportedException("The NVIDIA CUDA driver could not be initialized.");

        for (var index = 0; index < count; index++)
        {
            if (cuDeviceGet(out var device, index) == 0 && cuDeviceGetLuid(out var luid, out _, device) == 0 && luid == adapter.Luid)
                return index;
        }
        throw new NotSupportedException($"No CUDA device matches DXGI adapter {adapter.Name}.");
    }

    [DllImport("nvcuda.dll")] private static extern int cuInit(uint flags);
    [DllImport("nvcuda.dll")] private static extern int cuDeviceGetCount(out int count);
    [DllImport("nvcuda.dll")] private static extern int cuDeviceGet(out int device, int ordinal);
    [DllImport("nvcuda.dll")] private static extern int cuDeviceGetLuid(out ulong luid, out uint nodeMask, int device);
}
