using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal closed record EncoderBackend
{
    public sealed record D3D12H264(string AdapterName) : EncoderBackend;

    public sealed record MediaFoundationH264(string AdapterName, string EncoderName, int MaxSessions) : EncoderBackend;

    public sealed record FallbackPlugin(IVideoFileWriterPlugin Plugin) : EncoderBackend;

    public string DisplayName => this switch
    {
        D3D12H264 encoder => string.IsNullOrEmpty(encoder.AdapterName) ? "D3D12 H.264" : $"D3D12 H.264 ({encoder.AdapterName})",
        MediaFoundationH264 encoder => string.IsNullOrEmpty(encoder.EncoderName) ? "MF H.264" : $"MF H.264 ({encoder.EncoderName})",
        FallbackPlugin fallback => fallback.Plugin.Name
    };

    public string ShortName => this switch
    {
        D3D12H264 => "D3D12",
        MediaFoundationH264 => "MF H.264",
        FallbackPlugin fallback => fallback.Plugin.Name
    };

    public string TimingWriterId => this switch
    {
        D3D12H264 => "YMM4FastVideoEncoder.D3D12H264",
        MediaFoundationH264 => "YMM4FastVideoEncoder.MFH264",
        FallbackPlugin fallback => fallback.Plugin.GetType().FullName ?? fallback.Plugin.Name
    };

    public string GpuName => this switch
    {
        D3D12H264 encoder => encoder.AdapterName,
        MediaFoundationH264 encoder => encoder.AdapterName,
        FallbackPlugin => string.Empty
    };

    public int SessionCap => this switch
    {
        D3D12H264 => int.MaxValue,
        MediaFoundationH264 encoder => encoder.MaxSessions,
        FallbackPlugin => 1
    };
}
