using System.Diagnostics;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4FastVideoEncoder.Core;

internal class MeasuredVideoFileWriter(IVideoFileWriter writer, ExportTiming timing) : IVideoFileWriter
{
    private int _videoFramesWritten;

    private IVideoFileWriter Writer { get; } = writer;

    private ExportTiming Timing { get; } = timing;

    public static IVideoFileWriter Wrap(IVideoFileWriter writer, ExportTiming timing) => writer switch
    {
        IVideoFileWriter3 gpu => new GpuWriter(gpu, timing),
        IVideoFileWriter2 bitmap => new BitmapWriter(bitmap, timing),
        _ => new MeasuredVideoFileWriter(writer, timing)
    };

    public VideoFileWriterSupportedStreams SupportedStreams => Writer.SupportedStreams;

    [Obsolete]
    public void WriteVideo(byte[] frame)
    {
        var startedAt = Stopwatch.GetTimestamp();
        Writer.WriteVideo(frame);
        _videoFramesWritten++;
        Timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(startedAt));
    }

    public void WriteAudio(float[] samples)
    {
        var startedAt = Stopwatch.GetTimestamp();
        Writer.WriteAudio(samples);
        Timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(startedAt));
    }

    public void Dispose()
    {
        var status = "dispose_error";
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            Writer.Dispose();
            status = "writer_disposed";
        }
        finally
        {
            Timing.AddMux(ExportTiming.Stage.MuxFinalize, Stopwatch.GetElapsedTime(startedAt));
            Timing.WriteLog(status, _videoFramesWritten);
        }
    }

    protected void RecordVideoFrame() => _videoFramesWritten++;

    private class BitmapWriter(IVideoFileWriter2 writer, ExportTiming timing)
        : MeasuredVideoFileWriter(writer, timing), IVideoFileWriter2
    {
        public void WriteVideo(ID2D1Bitmap1 frame)
        {
            var startedAt = Stopwatch.GetTimestamp();
            ((IVideoFileWriter2)Writer).WriteVideo(frame);
            RecordVideoFrame();
            Timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(startedAt));
        }
    }

    private sealed class GpuWriter(IVideoFileWriter3 writer, ExportTiming timing)
        : BitmapWriter(writer, timing), IVideoFileWriter3
    {
        public bool IsGpuFrameSupported => ((IVideoFileWriter3)Writer).IsGpuFrameSupported;
    }
}
