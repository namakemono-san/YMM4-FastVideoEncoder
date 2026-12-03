using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal sealed class NativeEncoderVideoFileWriter(IVideoEncoderSession session, VideoInfo videoInfo) : IVideoFileWriter3
{
    private readonly int _stride = videoInfo.Width * 4;
    private bool _hasEncodedFrame;
    private bool _disposed;

    public bool IsGpuFrameSupported => true;

    public VideoFileWriterSupportedStreams SupportedStreams
        => videoInfo.Hz > 0
            ? VideoFileWriterSupportedStreams.Video | VideoFileWriterSupportedStreams.Audio
            : VideoFileWriterSupportedStreams.Video;

    [Obsolete]
    public void WriteVideo(byte[] frame)
    {
        session.EncodeBgraBuffer(frame, _stride, false);
        _hasEncodedFrame = true;
    }

    public void WriteVideo(ID2D1Bitmap1 frame)
    {
        using var surface = frame.Surface;
        using var texture = surface.QueryInterface<ID3D11Texture2D>();
        session.EncodeGpuTexture(texture, false);
        _hasEncodedFrame = true;
    }

    public void WriteDuplicateVideo()
    {
        if (!_hasEncodedFrame)
            throw new InvalidOperationException("No previous frame exists.");

        session.EncodeDuplicateFrame();
    }

    public void WriteAudio(float[] samples)
        => session.WriteAudio(samples);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try
        {
            session.FinalizeOutput();
        }
        finally
        {
            session.Dispose();
        }
    }
}
