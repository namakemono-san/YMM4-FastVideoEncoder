using System.Diagnostics;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4FastVideoEncoder.Core.Encoding;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Rendering;

internal sealed class ParallelD3D12VideoFileWriter : IVideoFileWriter
{
    private const long MaxPendingPacketBytes = 128L * 1024 * 1024;

    private readonly Scene scene;
    private readonly VideoInfo videoInfo;
    private readonly int startFrame;
    private readonly int totalFrames;
    private readonly IReadOnlyList<(int Start, int End)> chunks;
    private readonly ExportTiming timing;
    private readonly bool useItemRenderCache;
    private readonly StaticFrameDetector staticFrameDetector;
    private readonly int width;
    private readonly int height;
    private readonly Vector2 origin;
    private readonly bool hasAudio;
    private readonly D3D12PacketEncoderSession[] sessions;
    private readonly D3D12Mp4Muxer muxer;
    private readonly Dictionary<ulong, EncodedVideoPacket> pendingPackets = [];
    private readonly object sync = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task[] workerTasks;
    private int nextChunkIndex = -1;
    private int nextOutputFrame;
    private long pendingPacketBytes;
    private Exception? workerError;
    private bool fallbackSequential;
    private GraphicsDevices? fallbackDevices;
    private IGraphicsDevicesAndContext? fallbackContext;
    private ITimelineSource? fallbackSource;
    private ItemRenderCache? fallbackCache;
    private ID2D1Bitmap1? fallbackTarget;
    private ID3D11Texture2D? fallbackTexture;
    private D3D12PacketEncoderSession? fallbackEncoder;
    private readonly Queue<EncodedVideoPacket> fallbackPackets = new();
    private long totalCacheHits;
    private long totalCacheBakes;
    private long totalSkippedFrames;
    private bool disposed;

    public VideoFileWriterSupportedStreams SupportedStreams => VideoFileWriterSupportedStreams.Audio;

    public int SessionCount => sessions.Length;

    public int ChunkCount => chunks.Count;

    public ParallelD3D12VideoFileWriter(
        string outputPath,
        VideoInfo videoInfo,
        Scene scene,
        int startFrame,
        int endFrame,
        int sessionCount,
        IReadOnlyList<(int Start, int End)> chunks,
        ExportTiming timing,
        bool useItemRenderCache)
    {
        this.scene = scene;
        this.videoInfo = videoInfo;
        this.startFrame = startFrame;
        totalFrames = endFrame - startFrame;
        this.chunks = chunks;
        this.timing = timing;
        this.useItemRenderCache = useItemRenderCache;
        staticFrameDetector = new StaticFrameDetector(scene);
        width = scene.Width;
        height = scene.Height;
        origin = new Vector2(width / 2f, height / 2f);
        hasAudio = videoInfo.Hz > 0;

        sessions = new D3D12PacketEncoderSession[sessionCount];
        try
        {
            Parallel.For(0, sessionCount, i =>
            {
                sessions[i] = D3D12PacketEncoderSession.Create(videoInfo, OnWorkerPacket);
            });

            var firstSps = sessions[0].SpsPps;
            for (var i = 1; i < sessionCount; i++)
            {
                if (!firstSps.AsSpan().SequenceEqual(sessions[i].SpsPps))
                    throw new InvalidOperationException("マルチセッション間で H.264 SPS/PPS が一致しませんでした。");
            }

            muxer = D3D12Mp4Muxer.Create(outputPath, videoInfo, firstSps, sessions[0].ProfileIdc, sessions[0].LevelIdc);

            workerTasks = new Task[sessionCount];
            for (var i = 0; i < sessionCount; i++)
            {
                var idx = i;
                workerTasks[i] = Task.Factory.StartNew(() => RunWorker(idx), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }
        catch
        {
            DisposeSessions();
            muxer?.Dispose();
            cancellation.Dispose();
            throw;
        }
    }

    [Obsolete]
    public void WriteVideo(byte[] frame)
    {
    }

    public void WriteAudio(float[] samples)
    {
        if (hasAudio && samples.Length > 0)
        {
            var audioStart = Stopwatch.GetTimestamp();
            muxer.WriteAudio(samples);
            timing.Add(ExportTiming.Stage.Mux, Stopwatch.GetElapsedTime(audioStart));
        }

        if (nextOutputFrame >= totalFrames)
            return;

        WriteNextVideoFrame();
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        var status = "dispose_error";
        try
        {
            while (nextOutputFrame < totalFrames)
                WriteNextVideoFrame();

            StopWorkers();
            if (fallbackCache is not null)
            {
                Interlocked.Add(ref totalCacheHits, fallbackCache.Hits);
                Interlocked.Add(ref totalCacheBakes, fallbackCache.Bakes);
            }

            FlushAndDisposeFallback();
            DisposeSessions();

            var muxStart = Stopwatch.GetTimestamp();
            try
            {
                muxer.FinalizeOutput();
                status = fallbackSequential ? "writer_disposed_fallback" : "writer_disposed";
            }
            finally
            {
                muxer.Dispose();
                timing.Add(ExportTiming.Stage.Mux, Stopwatch.GetElapsedTime(muxStart));
            }
        }
        finally
        {
            cancellation.Dispose();
            var skipped = Volatile.Read(ref totalSkippedFrames);
            if (useItemRenderCache || skipped > 0)
                Log.Default.Write($"[YMM4 Fast Video Encoder] キャッシュ・スキップ統計: hits={Volatile.Read(ref totalCacheHits)} bakes={Volatile.Read(ref totalCacheBakes)} skipped={skipped}");
            timing.WriteLog(status);
        }
    }

    private void OnWorkerPacket(EncodedVideoPacket packet)
    {
        lock (sync)
        {
            pendingPackets[packet.FrameIndex] = packet;
            pendingPacketBytes += packet.Data.Length;
            Monitor.PulseAll(sync);
        }
    }

    private void WriteNextVideoFrame()
    {
        var frameOffset = nextOutputFrame;
        if (fallbackSequential)
        {
            RenderAndEncodeSequentialFrame(frameOffset);
            nextOutputFrame = frameOffset + 1;
            return;
        }

        EncodedVideoPacket packet;
        var waitStart = Stopwatch.GetTimestamp();
        lock (sync)
        {
            while (!pendingPackets.Remove((ulong)frameOffset, out packet) && workerError is null && !cancellation.IsCancellationRequested)
                Monitor.Wait(sync);

            if (packet.Data is not null)
            {
                pendingPacketBytes -= packet.Data.Length;
                Monitor.PulseAll(sync);
            }
            else
            {
                fallbackSequential = true;
                if (workerError is not null)
                    Log.Default.Write($"[YMM4 Fast Video Encoder] マルチセッションエンコードに失敗したためフレーム {startFrame + frameOffset} から逐次エンコードに切り替えます。", workerError);
            }
        }

        if (fallbackSequential)
        {
            StopWorkers();
            RenderAndEncodeSequentialFrame(frameOffset);
            nextOutputFrame = frameOffset + 1;
            return;
        }

        var waitElapsed = Stopwatch.GetElapsedTime(waitStart);
        if (waitElapsed.TotalMicroseconds > 1)
            timing.Add(ExportTiming.Stage.EncodeWait, waitElapsed);

        var muxStart = Stopwatch.GetTimestamp();
        muxer.WriteVideoPacket(packet);
        timing.Add(ExportTiming.Stage.Mux, Stopwatch.GetElapsedTime(muxStart));
        nextOutputFrame = frameOffset + 1;
    }

    private void RenderAndEncodeSequentialFrame(int frameOffset)
    {
        if (fallbackSource is null)
        {
            fallbackDevices = new GraphicsDevices();
            fallbackContext = fallbackDevices.CreateContext();
            if (!scene.TryCreateVideoSource(fallbackContext, out fallbackSource) || fallbackSource is null)
                throw new InvalidOperationException("逐次フォールバック用のタイムラインを作成できませんでした。");

            if (useItemRenderCache)
                fallbackCache = new ItemRenderCache(width, height);
            fallbackTarget = fallbackContext.DeviceContext.CreateNotInitializedBitmap(width, height, BitmapOptions.Target | BitmapOptions.CannotDraw);
            using var surf = fallbackTarget.Surface;
            fallbackTexture = surf.QueryInterface<ID3D11Texture2D>();
            fallbackEncoder = D3D12PacketEncoderSession.Create(videoInfo, p => fallbackPackets.Enqueue(p), fallbackDevices.D3D.Device.NativePointer);
            fallbackEncoder.BeginChunk((ulong)frameOffset, 1u);
        }

        var absoluteFrame = startFrame + frameOffset;
        var renderStart = Stopwatch.GetTimestamp();
        fallbackSource.Update(scene.Timeline.VideoInfo.GetTimeFrom(absoluteFrame), TimelineSourceUsage.Exporting);
        fallbackCache?.Attach(fallbackSource);
        RenderScheduler.Draw(fallbackContext!.DeviceContext, fallbackTarget!, fallbackSource, origin);
        timing.Add(ExportTiming.Stage.Render, Stopwatch.GetElapsedTime(renderStart));

        var encodeStart = Stopwatch.GetTimestamp();
        fallbackEncoder!.EncodeGpuTexture(fallbackTexture!, false);
        if (frameOffset + 1 >= totalFrames)
            fallbackEncoder.FlushChunk();
        timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));

        while (fallbackPackets.Count > 0)
        {
            var muxStart = Stopwatch.GetTimestamp();
            muxer.WriteVideoPacket(fallbackPackets.Dequeue());
            timing.Add(ExportTiming.Stage.Mux, Stopwatch.GetElapsedTime(muxStart));
        }
    }

    private void RunWorker(int workerIndex)
    {
        try
        {
            var session = sessions[workerIndex];
            using var devices = new GraphicsDevices();
            using var context = devices.CreateContext();
            if (!scene.TryCreateVideoSource(context, out var source) || source is null)
                throw new InvalidOperationException("描画用のタイムラインを作成できませんでした。");

            using (var cache = useItemRenderCache ? new ItemRenderCache(width, height) : null)
            using (source)
            {
                var d2d = context.DeviceContext;
                using var target = d2d.CreateNotInitializedBitmap(width, height, BitmapOptions.Target | BitmapOptions.CannotDraw);
                using var targetSurface = target.Surface;
                using var targetTexture = targetSurface.QueryInterface<ID3D11Texture2D>();

                var timelineVideoInfo = scene.Timeline.VideoInfo;
                long localRenderTicks = 0;
                long localTransferTicks = 0;
                long localSkippedFrames = 0;

                while (!cancellation.IsCancellationRequested)
                {
                    var chunkIndex = Interlocked.Increment(ref nextChunkIndex);
                    if (chunkIndex >= chunks.Count)
                        break;

                    var (from, to) = chunks[chunkIndex];
                    var relativeStart = from - startFrame;

                    lock (sync)
                    {
                        while (pendingPacketBytes >= MaxPendingPacketBytes
                            && relativeStart > nextOutputFrame
                            && !cancellation.IsCancellationRequested)
                        {
                            Monitor.Wait(sync);
                        }

                        if (cancellation.IsCancellationRequested)
                            return;
                    }

                    session.BeginChunk((ulong)relativeStart, (uint)(chunkIndex & 1));
                    for (var frame = from; frame < to; frame++)
                    {
                        if (cancellation.IsCancellationRequested)
                            return;

                        var isDuplicate = frame > from && staticFrameDetector.CanSkipFrame(frame, source);
                        if (!isDuplicate)
                        {
                            var renderStart = Stopwatch.GetTimestamp();
                            source.Update(timelineVideoInfo.GetTimeFrom(frame), TimelineSourceUsage.Exporting);
                            cache?.Attach(source);
                            RenderScheduler.Draw(d2d, target, source, origin);
                            localRenderTicks += Stopwatch.GetTimestamp() - renderStart;

                            var encodeStart = Stopwatch.GetTimestamp();
                            session.EncodeGpuTexture(targetTexture, false);
                            localTransferTicks += Stopwatch.GetTimestamp() - encodeStart;
                        }
                        else
                        {
                            localSkippedFrames++;
                            var encodeStart = Stopwatch.GetTimestamp();
                            session.EncodeDuplicateFrame();
                            localTransferTicks += Stopwatch.GetTimestamp() - encodeStart;
                        }
                    }

                    var flushStart = Stopwatch.GetTimestamp();
                    session.FlushChunk();
                    localTransferTicks += Stopwatch.GetTimestamp() - flushStart;
                }

                if (localRenderTicks > 0)
                    timing.Add(ExportTiming.Stage.Render, Stopwatch.GetElapsedTime(0, localRenderTicks));
                if (localTransferTicks > 0)
                    timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(0, localTransferTicks));
                if (localSkippedFrames > 0)
                    Interlocked.Add(ref totalSkippedFrames, localSkippedFrames);
                if (cache is not null)
                {
                    Interlocked.Add(ref totalCacheHits, cache.Hits);
                    Interlocked.Add(ref totalCacheBakes, cache.Bakes);
                }
            }
        }
        catch (Exception ex) when (!cancellation.IsCancellationRequested)
        {
            lock (sync)
            {
                workerError ??= ex;
                Monitor.PulseAll(sync);
            }
        }
    }

    private void StopWorkers()
    {
        lock (sync)
        {
            cancellation.Cancel();
            Monitor.PulseAll(sync);
        }

        if (workerTasks is not null)
        {
            try
            {
                Task.WaitAll(workerTasks);
            }
            catch (AggregateException)
            {
            }
        }
    }

    private void FlushAndDisposeFallback()
    {
        if (fallbackEncoder is not null)
        {
            try
            {
                fallbackEncoder.FlushChunk();
                while (fallbackPackets.Count > 0)
                    muxer.WriteVideoPacket(fallbackPackets.Dequeue());
            }
            catch
            {
            }

            fallbackEncoder.Dispose();
            fallbackEncoder = null;
        }

        fallbackTexture?.Dispose();
        fallbackSource?.Dispose();
        fallbackCache?.Dispose();
        fallbackTarget?.Dispose();
        fallbackContext?.Dispose();
        fallbackDevices?.Dispose();
    }

    private void DisposeSessions()
    {
        for (var i = 0; i < sessions.Length; i++)
        {
            sessions[i]?.Dispose();
            sessions[i] = null!;
        }
    }
}
