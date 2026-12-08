using System.Collections.Concurrent;
using YMM4FastVideoEncoder.Core.Settings;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal static class MediaFoundationH264Probe
{
    internal const int MaxProbedSessions = 4;

    internal readonly record struct Summary(
        bool Supported,
        string AdapterName,
        string EncoderName,
        int MaxSessions,
        string Reason,
        int HResult = 0);

    private static readonly ConcurrentDictionary<(string Adapter, int Width, int Height, int Fps, FveVideoCodec Codec), Summary> Cache = new();

    public static Summary Probe(VideoInfo videoInfo, nint device = 0, FveVideoCodec codec = FveVideoCodec.H264)
    {
        var fps = Math.Max(1, videoInfo.FPS);
        var adapterKey = string.Empty;
        try
        {
            adapterKey = NativeEncoderInterop.GetAdapterNames();
        }
        catch (Exception ex)
        {
            return new Summary(false, string.Empty, string.Empty, 0, ex.Message);
        }

        var key = (adapterKey, videoInfo.Width, videoInfo.Height, fps, codec);
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        var summary = ProbeNative(videoInfo, fps, device, codec);
        if (summary.Supported)
            Cache[key] = summary;
        return summary;
    }

    private static Summary ProbeNative(VideoInfo videoInfo, int fps, nint device, FveVideoCodec codec)
    {
        try
        {
            var w = (uint)Math.Max(0, videoInfo.Width);
            var h = (uint)Math.Max(0, videoInfo.Height);
            var hr = codec == FveVideoCodec.Hevc
                ? NativeEncoderInterop.FveProbeMfHevc(device, w, h, (uint)fps, 1u, MaxProbedSessions, out var result)
                : NativeEncoderInterop.FveProbeMfH264(device, w, h, (uint)fps, 1u, MaxProbedSessions, out result);
            if (hr >= 0 && result.Supported != 0)
                return new Summary(true, result.GetAdapterName(), result.GetEncoderName(), (int)result.MaxSessions, string.Empty, hr);

            var detail = NativeEncoderInterop.GetLastErrorMessage();
            var reason = string.IsNullOrEmpty(detail) ? $"HRESULT=0x{hr:X8}" : detail;
            return new Summary(false, result.GetAdapterName(), result.GetEncoderName(), 0, reason, hr);
        }
        catch (Exception ex)
        {
            return new Summary(false, string.Empty, string.Empty, 0, ex.Message);
        }
    }
}
