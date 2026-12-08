using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal closed record EncoderBackend
{
    public sealed record D3D12H264(string AdapterName) : EncoderBackend;

    public sealed record D3D12Hevc(string AdapterName) : EncoderBackend;

    public sealed record MediaFoundationH264(string AdapterName, string EncoderName, int MaxSessions) : EncoderBackend;

    public sealed record MediaFoundationHevc(string AdapterName, string EncoderName, int MaxSessions) : EncoderBackend;

    public sealed record FallbackPlugin(IVideoFileWriterPlugin Plugin) : EncoderBackend;

    public bool IsHevc => this is D3D12Hevc or MediaFoundationHevc;

    public uint CodecFlag => IsHevc ? NativeEncoderInterop.FveFlagCodecHevc : 0u;

    public string DisplayName => this switch
    {
        D3D12H264 encoder => string.IsNullOrEmpty(encoder.AdapterName) ? "D3D12 H.264" : $"D3D12 H.264 ({encoder.AdapterName})",
        D3D12Hevc encoder => string.IsNullOrEmpty(encoder.AdapterName) ? "D3D12 H.265" : $"D3D12 H.265 ({encoder.AdapterName})",
        MediaFoundationH264 encoder => string.IsNullOrEmpty(encoder.EncoderName) ? "MF H.264" : $"MF H.264 ({encoder.EncoderName})",
        MediaFoundationHevc encoder => string.IsNullOrEmpty(encoder.EncoderName) ? "MF H.265" : $"MF H.265 ({encoder.EncoderName})",
        FallbackPlugin fallback => fallback.Plugin.Name
    };

    public string ShortName => this switch
    {
        D3D12H264 => "D3D12",
        D3D12Hevc => "D3D12 H.265",
        MediaFoundationH264 => "MF H.264",
        MediaFoundationHevc => "MF H.265",
        FallbackPlugin fallback => fallback.Plugin.Name
    };

    public string TimingWriterId => this switch
    {
        D3D12H264 => "YMM4FastVideoEncoder.D3D12H264",
        D3D12Hevc => "YMM4FastVideoEncoder.D3D12HEVC",
        MediaFoundationH264 => "YMM4FastVideoEncoder.MFH264",
        MediaFoundationHevc => "YMM4FastVideoEncoder.MFHEVC",
        FallbackPlugin fallback => fallback.Plugin.GetType().FullName ?? fallback.Plugin.Name
    };

    public string GpuName => this switch
    {
        D3D12H264 encoder => encoder.AdapterName,
        D3D12Hevc encoder => encoder.AdapterName,
        MediaFoundationH264 encoder => encoder.AdapterName,
        MediaFoundationHevc encoder => encoder.AdapterName,
        FallbackPlugin => string.Empty
    };

    public int SessionCap => this switch
    {
        D3D12H264 or D3D12Hevc => int.MaxValue,
        MediaFoundationH264 encoder => encoder.MaxSessions,
        MediaFoundationHevc encoder => encoder.MaxSessions,
        FallbackPlugin => 1
    };
}
