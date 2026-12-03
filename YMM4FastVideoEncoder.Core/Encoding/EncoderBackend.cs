using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal abstract record EncoderBackend
{
    private EncoderBackend()
    {
    }

    public sealed record D3D12H264(string AdapterName) : EncoderBackend;

    public sealed record FallbackPlugin(IVideoFileWriterPlugin Plugin) : EncoderBackend;

    public string DisplayName => this switch
    {
        D3D12H264 encoder => string.IsNullOrEmpty(encoder.AdapterName) ? "D3D12 H.264" : $"D3D12 H.264 ({encoder.AdapterName})",
        FallbackPlugin fallback => fallback.Plugin.Name,
        _ => throw new InvalidOperationException()
    };

    public string TimingWriterId => this switch
    {
        D3D12H264 => "YMM4FastVideoEncoder.D3D12H264",
        FallbackPlugin fallback => fallback.Plugin.GetType().FullName ?? fallback.Plugin.Name,
        _ => throw new InvalidOperationException()
    };
}
