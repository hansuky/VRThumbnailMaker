using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace VRThumbnailMaker.Media.FFmpeg;

public sealed record FfmpegCapabilities(string Version, string Configuration, string License,
    IReadOnlyList<string> VideoDecoders, IReadOnlyList<string> DeviceTypes, bool Webp, bool AnimatedWebp);

public static unsafe class FfmpegRuntime
{
    private static readonly object Gate = new();
    private static FfmpegCapabilities? cached;
    private static readonly av_log_set_callback_callback LogCallback = OnLog;

    public static event Action<int, string>? Message;

    public static string DefaultDirectory => Environment.GetEnvironmentVariable("VRTM_FFMPEG_DIR")
        ?? Path.Combine(AppContext.BaseDirectory, "native", "ffmpeg");

    public static FfmpegCapabilities Initialize()
    {
        lock (Gate)
        {
            if (cached is not null) return cached;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("FFmpeg runtime requires Windows x64.");
            var directory = Path.GetFullPath(DefaultDirectory);
            (string Library, int Major)[] libraries =
            [
                ("avutil", 59), ("swresample", 5), ("swscale", 8), ("avcodec", 61), ("avformat", 61)
            ];
            foreach (var (library, major) in libraries)
            {
                var path = Path.Combine(directory, $"{library}-{major}.dll");
                if (!File.Exists(path)) throw new FileNotFoundException($"Missing FFmpeg 7.1 x64 library: {path}", path);
            }
            foreach (var (library, major) in libraries)
                CheckLibrary(directory, library, major);
            ffmpeg.RootPath = directory;
            var version = ffmpeg.av_version_info();
            if (!version.TrimStart('n').StartsWith("7.1", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected FFmpeg 7.1.x, loaded {version}.");

            var decoders = new List<string>();
            void* state = null;
            AVCodec* codec;
            while ((codec = ffmpeg.av_codec_iterate(&state)) != null)
                if (codec->type == AVMediaType.AVMEDIA_TYPE_VIDEO && ffmpeg.av_codec_is_decoder(codec) != 0)
                    decoders.Add(Text(codec->name));
            var devices = new List<string>();
            var device = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
            while ((device = ffmpeg.av_hwdevice_iterate_types(device)) != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
                devices.Add(ffmpeg.av_hwdevice_get_type_name(device));

            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_WARNING);
            ffmpeg.av_log_set_callback(LogCallback);
            cached = new(version, ffmpeg.avcodec_configuration(), ffmpeg.avcodec_license(), decoders, devices,
                ffmpeg.avcodec_find_encoder_by_name("libwebp") != null,
                ffmpeg.avcodec_find_encoder_by_name("libwebp_anim") != null);
            return cached;
        }
    }

    private static void CheckLibrary(string directory, string name, int major)
    {
        var path = Path.Combine(directory, $"{name}-{major}.dll");
        var module = LoadLibraryEx(path, IntPtr.Zero, 0x00001100); // DLL_LOAD_DIR | DEFAULT_DIRS
        if (module == IntPtr.Zero)
            throw new DllNotFoundException($"Could not load {path}: {new System.ComponentModel.Win32Exception().Message}");
        try
        {
            var getVersion = (delegate* unmanaged[Cdecl]<uint>)NativeLibrary.GetExport(module, name + "_version");
            if (getVersion() >> 16 != major) throw new InvalidOperationException($"Incompatible FFmpeg ABI: {path}");
        }
        finally
        {
            NativeLibrary.Free(module);
        }
    }

    public static void Check(int code, string operation)
    {
        if (code >= 0) return;
        var message = stackalloc byte[256];
        ffmpeg.av_strerror(code, message, 256);
        throw new IOException($"{operation}: {Text(message)} ({code})");
    }

    internal static string Text(byte* value) => value == null ? "" : Marshal.PtrToStringUTF8((IntPtr)value) ?? "";

    internal static IReadOnlyDictionary<string, string> Tags(AVDictionary* dictionary)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AVDictionaryEntry* entry = null;
        while ((entry = ffmpeg.av_dict_get(dictionary, "", entry, ffmpeg.AV_DICT_IGNORE_SUFFIX)) != null)
            tags[Text(entry->key)] = Text(entry->value);
        return tags;
    }

    private static void OnLog(void* context, int level, string format, byte* arguments)
    {
        try
        {
            if (Message is not { } listeners || level > ffmpeg.AV_LOG_WARNING) return;
            var buffer = stackalloc byte[1024];
            int printPrefix = 1;
            ffmpeg.av_log_format_line2(context, level, format, arguments, buffer, 1024, &printPrefix);
            var line = Text(buffer).Trim();
            if (line.Length > 0) listeners(level, line);
        }
        catch { /* Managed exceptions cannot cross the native callback boundary. */ }
    }

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);
}
