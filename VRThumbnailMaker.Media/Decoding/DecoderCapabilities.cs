using FFmpeg.AutoGen;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.FFmpeg;

namespace VRThumbnailMaker.Media.Decoding;

public sealed record DecoderCapability(GpuAdapter Adapter, DecodeBackend Backend, IReadOnlyList<string> CompiledCodecs, string? DeviceError)
{
    public bool DeviceReady => DeviceError is null;
}

public static unsafe class DecoderCapabilities
{
    public static IReadOnlyList<DecoderCapability> Probe(IReadOnlyList<GpuAdapter> adapters)
    {
        FfmpegRuntime.Initialize();
        var results = new List<DecoderCapability>();
        foreach (var adapter in adapters)
        {
            foreach (var backend in adapter.PreferredBackends.Where(backend => backend != DecodeBackend.Cpu))
            {
                var codecs = new List<string>();
                foreach (var id in new[] { AVCodecID.AV_CODEC_ID_H264, AVCodecID.AV_CODEC_ID_HEVC, AVCodecID.AV_CODEC_ID_AV1 })
                {
                    var codec = HardwareDecoder.Find(id, backend);
                    if (codec != null && HardwareDecoder.FindPixelFormat(codec, HardwareDecoder.DeviceType(backend)) != AVPixelFormat.AV_PIX_FMT_NONE)
                        codecs.Add(ffmpeg.avcodec_get_name(id));
                }

                AVBufferRef* device = null;
                string? error = null;
                try
                {
                    if (codecs.Count == 0) throw new NotSupportedException("No H.264, HEVC or AV1 hardware decoder in this build.");
                    device = HardwareDecoder.Create(backend, adapter);
                }
                catch (Exception failure) when (failure is IOException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
                {
                    error = failure.Message;
                }
                finally { ffmpeg.av_buffer_unref(&device); }
                results.Add(new(adapter, backend, codecs, error));
            }
        }
        return results;
    }
}
