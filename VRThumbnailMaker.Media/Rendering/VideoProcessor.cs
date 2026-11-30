using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace VRThumbnailMaker.Media.Rendering;

internal sealed class VideoProcessor : IDisposable
{
    private ID3D11VideoDevice? device;
    private ID3D11VideoContext1? context;
    private ID3D11VideoProcessorEnumerator? enumerator;
    private ID3D11VideoProcessor? processor;
    private ID3D11VideoProcessorOutputView? output;

    internal VideoProcessor(ID3D11Device graphicsDevice, ID3D11DeviceContext immediate, ID3D11Texture2D destination, int width, int height)
    {
        try
        {
            device = graphicsDevice.QueryInterface<ID3D11VideoDevice>();
            context = immediate.QueryInterface<ID3D11VideoContext1>();
            var description = new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive, InputWidth = (uint)width, InputHeight = (uint)height,
                OutputWidth = (uint)width, OutputHeight = (uint)height,
                InputFrameRate = new Rational(30, 1), OutputFrameRate = new Rational(30, 1), Usage = VideoUsage.PlaybackNormal
            };
            device.CreateVideoProcessorEnumerator(description, out enumerator).CheckError();
            device.CreateVideoProcessor(enumerator!, 0, out processor).CheckError();
            var view = new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D };
            device.CreateVideoProcessorOutputView(destination, enumerator!, view, out output).CheckError();
            var rectangle = new RawRect(0, 0, width, height);
            context.VideoProcessorSetStreamFrameFormat(processor!, 0, VideoFrameFormat.Progressive);
            context.VideoProcessorSetStreamAutoProcessingMode(processor!, 0, false);
            context.VideoProcessorSetStreamSourceRect(processor!, 0, true, rectangle);
            context.VideoProcessorSetStreamDestRect(processor!, 0, true, rectangle);
            context.VideoProcessorSetOutputTargetRect(processor!, true, rectangle);
            context.VideoProcessorSetOutputColorSpace1(processor!, ColorSpaceType.RgbFullG22NoneP709);
        }
        catch { Dispose(); throw; }
    }

    public void Convert(ID3D11Texture2D source, uint arraySlice, ColorSpaceType colorSpace)
    {
        var description = new VideoProcessorInputViewDescription
        {
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { ArraySlice = arraySlice }
        };
        device!.CreateVideoProcessorInputView(source, enumerator!, description, out var view).CheckError();
        using (view)
        {
            context!.VideoProcessorSetStreamColorSpace1(processor!, 0, colorSpace);
            context.VideoProcessorBlt(processor!, output!, 0, 1,
                [new VideoProcessorStream { Enable = true, InputSurface = view }]);
        }
    }

    public void Dispose()
    {
        output?.Dispose();
        processor?.Dispose();
        enumerator?.Dispose();
        context?.Dispose();
        device?.Dispose();
    }
}
