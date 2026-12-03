using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal sealed class NativeEncoderVideoFileWriter(IVideoEncoderSession session, VideoInfo videoInfo) : IVideoFileWriter3
{
    private readonly int stride = videoInfo.Width * 4;
    private bool hasEncodedFrame;
    private bool disposed;

    public EncoderBackend Backend => session.Backend;

    public bool IsGpuFrameSupported => true;

    public VideoFileWriterSupportedStreams SupportedStreams
        => videoInfo.Hz > 0
            ? VideoFileWriterSupportedStreams.Video | VideoFileWriterSupportedStreams.Audio
            : VideoFileWriterSupportedStreams.Video;

    [Obsolete]
    public void WriteVideo(byte[] frame)
    {
        session.EncodeBgraBuffer(frame, stride, false);
        hasEncodedFrame = true;
    }

    public void WriteVideo(ID2D1Bitmap1 frame)
    {
        using var surface = frame.Surface;
        using var texture = surface.QueryInterface<ID3D11Texture2D>();
        session.EncodeGpuTexture(texture, false);
        hasEncodedFrame = true;
    }

    public void WriteDuplicateVideo()
    {
        if (!hasEncodedFrame)
            throw new InvalidOperationException("直前のフレームが存在しません。");

        session.EncodeDuplicateFrame();
    }

    public void WriteAudio(float[] samples)
        => session.WriteAudio(samples);

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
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
