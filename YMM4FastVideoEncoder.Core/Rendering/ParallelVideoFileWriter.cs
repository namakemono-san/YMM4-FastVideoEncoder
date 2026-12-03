using System.Diagnostics;
using System.Numerics;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4FastVideoEncoder.Core.Encoding;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Rendering;

internal sealed class ParallelVideoFileWriter : IVideoFileWriter
{
    private sealed class GpuRingSlot : IDisposable
    {
        public ID3D11Texture2D SharedTexture { get; }

        public nint SharedHandle { get; }

        public IDXGIKeyedMutex OutputMutex { get; }

        public ID2D1Bitmap1 OutputBitmap { get; }

        public GpuRingSlot(GraphicsDevices outputDevices, IGraphicsDevicesAndContext outputContext, int width, int height)
        {
            var description = new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.SharedKeyedMutex,
            };

            SharedTexture = outputDevices.D3D.Device.CreateTexture2D(description);
            try
            {
                using var resource = SharedTexture.QueryInterface<IDXGIResource>();
                SharedHandle = resource.SharedHandle;
                OutputMutex = SharedTexture.QueryInterface<IDXGIKeyedMutex>();
                using var surface = SharedTexture.QueryInterface<IDXGISurface>();
                var properties = new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    96f,
                    96f,
                    BitmapOptions.Target | BitmapOptions.CannotDraw);
                OutputBitmap = outputContext.DeviceContext.CreateBitmapFromDxgiSurface(surface, properties);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            OutputBitmap?.Dispose();
            OutputMutex?.Dispose();
            SharedTexture?.Dispose();
        }
    }

    private readonly IVideoFileWriter innerWriter;
    private readonly Scene scene;
    private readonly RenderScheduler.Plan plan;
    private readonly ExportTiming timing;
    private readonly bool useItemRenderCache;
    private readonly StaticFrameDetector staticFrameDetector;
    private readonly int width;
    private readonly int height;
    private readonly int pitch;
    private readonly Vector2 origin;
    private readonly bool forwardAudio;
    private readonly GraphicsDevices outputDevices;
    private readonly IGraphicsDevicesAndContext outputContext;
    private readonly GpuRingSlot[]? gpuSlots;
    private readonly ID3D11Texture2D? lastGpuTexture;
    private readonly ID2D1Bitmap1? lastGpuBitmap;
    private readonly byte[][]? cpuSlots;
    private readonly ID2D1Bitmap1? cpuUploadTarget;
    private readonly ID2D1Bitmap1? cpuReadableBitmap;
    private readonly int[] slotFrames;
    private readonly bool[] slotDuplicate;
    private readonly object sync = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task[] workerTasks;
    private int nextChunkIndex = -1;
    private int nextOutputFrame;
    private Exception? workerError;
    private bool fallbackSequential;
    private ITimelineSource? fallbackSource;
    private ItemRenderCache? fallbackCache;
    private ID2D1Bitmap1? fallbackTarget;
    private ID2D1Bitmap1? fallbackReadable;
    private byte[] fallbackPixels = [];
    private byte[]? lastCpuPixels;
    private bool hasLastFrame;
    private long totalCacheHits;
    private long totalCacheBakes;
    private long totalSkippedFrames;
    private bool disposed;

    public VideoFileWriterSupportedStreams SupportedStreams => VideoFileWriterSupportedStreams.Audio;

    public bool IsGpuDirect => gpuSlots is not null;

    public ParallelVideoFileWriter(IVideoFileWriter innerWriter, Scene scene, RenderScheduler.Plan plan, ExportTiming timing, bool useItemRenderCache)
    {
        this.innerWriter = innerWriter;
        this.scene = scene;
        this.plan = plan;
        this.timing = timing;
        this.useItemRenderCache = useItemRenderCache;
        staticFrameDetector = new StaticFrameDetector(scene);
        width = scene.Width;
        height = scene.Height;
        pitch = width * 4;
        origin = new Vector2(width / 2f, height / 2f);
        forwardAudio = innerWriter.SupportedStreams.HasFlag(VideoFileWriterSupportedStreams.Audio);
        nextOutputFrame = plan.Start;

        slotFrames = new int[plan.WindowSize];
        slotDuplicate = new bool[plan.WindowSize];
        Array.Fill(slotFrames, -1);

        outputDevices = new GraphicsDevices();
        try
        {
            outputContext = outputDevices.CreateContext();
            if (plan.UseGpuRing && innerWriter is IVideoFileWriter2)
            {
                try
                {
                    gpuSlots = CreateGpuSlots(outputDevices, outputContext, plan.WindowSize, width, height);
                    if (innerWriter is NativeEncoderVideoFileWriter)
                    {
                    }
                    else if (innerWriter is IVideoFileWriter3 { IsGpuFrameSupported: true })
                    {
                        var lastDesc = new Texture2DDescription
                        {
                            Width = width,
                            Height = height,
                            MipLevels = 1,
                            ArraySize = 1,
                            Format = Format.B8G8R8A8_UNorm,
                            SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Default,
                            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                            CPUAccessFlags = CpuAccessFlags.None,
                            MiscFlags = ResourceOptionFlags.None,
                        };
                        lastGpuTexture = outputDevices.D3D.Device.CreateTexture2D(lastDesc);
                        using var lastSurface = lastGpuTexture.QueryInterface<IDXGISurface>();
                        var lastProps = new BitmapProperties1(
                            new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                            96f,
                            96f,
                            BitmapOptions.Target | BitmapOptions.CannotDraw);
                        lastGpuBitmap = outputContext.DeviceContext.CreateBitmapFromDxgiSurface(lastSurface, lastProps);
                    }
                    else
                    {
                        cpuReadableBitmap = outputContext.DeviceContext.CreateNotInitializedBitmap(width, height, BitmapOptions.CannotDraw | BitmapOptions.CpuRead);
                    }
                }
                catch (Exception ex)
                {
                    Log.Default.Write($"[YMM4 Fast Video Encoder] GPU共有テクスチャの作成に失敗したためCPU経由に切り替えます: {ex.Message}");
                    if (gpuSlots is not null)
                    {
                        foreach (var slot in gpuSlots)
                            slot?.Dispose();
                    }
                    gpuSlots = null;
                    lastGpuBitmap?.Dispose();
                    lastGpuBitmap = null;
                    lastGpuTexture?.Dispose();
                    lastGpuTexture = null;
                    cpuReadableBitmap?.Dispose();
                    cpuReadableBitmap = null;
                }
            }

            if (gpuSlots is null)
            {
                cpuSlots = new byte[plan.WindowSize][];
                for (var i = 0; i < cpuSlots.Length; i++)
                    cpuSlots[i] = new byte[pitch * height];

                if (innerWriter is IVideoFileWriter2)
                {
                    cpuUploadTarget = outputContext.DeviceContext.CreateNotInitializedBitmap(width, height, BitmapOptions.Target | BitmapOptions.CannotDraw);
                    if (innerWriter is not IVideoFileWriter3 { IsGpuFrameSupported: true })
                        cpuReadableBitmap = outputContext.DeviceContext.CreateNotInitializedBitmap(width, height, BitmapOptions.CannotDraw | BitmapOptions.CpuRead);
                }
            }

            workerTasks = new Task[plan.Workers];
            for (var i = 0; i < plan.Workers; i++)
                workerTasks[i] = Task.Factory.StartNew(RunWorker, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            DisposeOwnedResources();
            throw;
        }
    }

    [Obsolete]
    public void WriteVideo(byte[] frame)
    {
    }

    public void WriteAudio(float[] samples)
    {
        if (forwardAudio)
        {
            var audioStart = Stopwatch.GetTimestamp();
            innerWriter.WriteAudio(samples);
            timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(audioStart));
        }

        if (nextOutputFrame >= plan.End)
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
            StopWorkers();
            if (fallbackCache is not null)
            {
                Interlocked.Add(ref totalCacheHits, fallbackCache.Hits);
                Interlocked.Add(ref totalCacheBakes, fallbackCache.Bakes);
            }

            DisposeOwnedResources();

            var muxStart = Stopwatch.GetTimestamp();
            try
            {
                innerWriter.Dispose();
                status = fallbackSequential ? "writer_disposed_fallback" : "writer_disposed";
            }
            finally
            {
                timing.Add(ExportTiming.Stage.Mux, Stopwatch.GetElapsedTime(muxStart));
            }
        }
        finally
        {
            var skipped = Volatile.Read(ref totalSkippedFrames);
            if (useItemRenderCache || skipped > 0)
                Log.Default.Write($"[YMM4 Fast Video Encoder] キャッシュ・スキップ統計: hits={Volatile.Read(ref totalCacheHits)} bakes={Volatile.Read(ref totalCacheBakes)} skipped={skipped}");
            timing.WriteLog(status);
        }
    }

    private void WriteNextVideoFrame()
    {
        var frame = nextOutputFrame;
        if (fallbackSequential)
        {
            RenderAndWriteSequentialFrame(frame);
            nextOutputFrame = frame + 1;
            return;
        }

        var slot = frame % plan.WindowSize;
        var isDuplicate = false;
        lock (sync)
        {
            while (slotFrames[slot] != frame && workerError is null && !cancellation.IsCancellationRequested)
                Monitor.Wait(sync);

            if (slotFrames[slot] != frame)
            {
                fallbackSequential = true;
                if (workerError is not null)
                    Log.Default.Write($"[YMM4 Fast Video Encoder] 並列描画に失敗したためフレーム {frame} から逐次描画に切り替えます。", workerError);
            }
            else
            {
                isDuplicate = slotDuplicate[slot];
            }
        }

        if (fallbackSequential)
        {
            hasLastFrame = false;
            StopWorkers();
            RenderAndWriteSequentialFrame(frame);
            nextOutputFrame = frame + 1;
            return;
        }

        try
        {
            if (isDuplicate && hasLastFrame)
            {
                WriteDuplicateFrameToInner();
            }
            else if (gpuSlots is not null)
            {
                var gpuSlot = gpuSlots[slot];
                gpuSlot.OutputMutex.AcquireSync(1, int.MaxValue);
                try
                {
                    if (innerWriter is IVideoFileWriter3 { IsGpuFrameSupported: true } gpuWriter)
                    {
                        if (lastGpuTexture is not null && lastGpuBitmap is not null)
                        {
                            outputDevices.D3D.DeviceContext.CopyResource(lastGpuTexture, gpuSlot.SharedTexture);
                            var encodeStart = Stopwatch.GetTimestamp();
                            gpuWriter.WriteVideo(lastGpuBitmap);
                            timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
                        }
                        else
                        {
                            var encodeStart = Stopwatch.GetTimestamp();
                            gpuWriter.WriteVideo(gpuSlot.OutputBitmap);
                            timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
                        }
                    }
                    else if (innerWriter is IVideoFileWriter2 bitmapWriter && cpuReadableBitmap is not null)
                    {
                        var readbackStart = Stopwatch.GetTimestamp();
                        cpuReadableBitmap.CopyFromBitmap(gpuSlot.OutputBitmap).CheckError();
                        timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(readbackStart));

                        var encodeStart = Stopwatch.GetTimestamp();
                        bitmapWriter.WriteVideo(cpuReadableBitmap);
                        timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
                    }
                }
                finally
                {
                    gpuSlot.OutputMutex.ReleaseSync(0);
                }

                hasLastFrame = true;
            }
            else if (cpuSlots is not null)
            {
                WriteCpuFrameToInner(cpuSlots[slot]);
                hasLastFrame = true;
            }
        }
        finally
        {
            lock (sync)
            {
                slotFrames[slot] = -1;
                slotDuplicate[slot] = false;
                nextOutputFrame = frame + 1;
                Monitor.PulseAll(sync);
            }
        }
    }

    private void WriteDuplicateFrameToInner()
    {
        var encodeStart = Stopwatch.GetTimestamp();
        if (innerWriter is NativeEncoderVideoFileWriter nativeWriter)
        {
            nativeWriter.WriteDuplicateVideo();
        }
        else if (innerWriter is IVideoFileWriter3 { IsGpuFrameSupported: true } gpuWriter)
        {
            var bitmap = gpuSlots is not null ? lastGpuBitmap! : cpuUploadTarget!;
            gpuWriter.WriteVideo(bitmap);
        }
        else if (innerWriter is IVideoFileWriter2 bitmapWriter && cpuReadableBitmap is not null)
        {
            bitmapWriter.WriteVideo(cpuReadableBitmap);
        }
        else if (lastCpuPixels is not null)
        {
#pragma warning disable CS0618
            innerWriter.WriteVideo(lastCpuPixels);
#pragma warning restore CS0618
        }

        timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
    }

    private void WriteCpuFrameToInner(byte[] pixels)
    {
        if (innerWriter is IVideoFileWriter3 { IsGpuFrameSupported: true } gpuWriter && cpuUploadTarget is not null)
        {
            var transferStart = Stopwatch.GetTimestamp();
            cpuUploadTarget.CopyFromMemory(pixels, pitch).CheckError();
            timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(transferStart));

            var encodeStart = Stopwatch.GetTimestamp();
            gpuWriter.WriteVideo(cpuUploadTarget);
            timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
            return;
        }

        if (innerWriter is IVideoFileWriter2 bitmapWriter && cpuUploadTarget is not null && cpuReadableBitmap is not null)
        {
            var transferStart = Stopwatch.GetTimestamp();
            cpuUploadTarget.CopyFromMemory(pixels, pitch).CheckError();
            cpuReadableBitmap.CopyFromBitmap(cpuUploadTarget).CheckError();
            timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(transferStart));

            var encodeStart = Stopwatch.GetTimestamp();
            bitmapWriter.WriteVideo(cpuReadableBitmap);
            timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
            return;
        }

        lastCpuPixels = pixels;
        var legacyStart = Stopwatch.GetTimestamp();
#pragma warning disable CS0618
        innerWriter.WriteVideo(pixels);
#pragma warning restore CS0618
        timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(legacyStart));
    }

    private void RenderAndWriteSequentialFrame(int frame)
    {
        if (fallbackSource is null)
        {
            if (!scene.TryCreateVideoSource(outputContext, out fallbackSource) || fallbackSource is null)
                throw new InvalidOperationException("逐次フォールバック用のタイムラインを作成できませんでした。");

            if (useItemRenderCache)
                fallbackCache = new ItemRenderCache(width, height);
            fallbackTarget = outputContext.DeviceContext.CreateNotInitializedBitmap(width, height, BitmapOptions.Target | BitmapOptions.CannotDraw);
            if (innerWriter is not IVideoFileWriter3 { IsGpuFrameSupported: true })
                fallbackReadable = outputContext.DeviceContext.CreateNotInitializedBitmap(width, height, BitmapOptions.CannotDraw | BitmapOptions.CpuRead);
        }

        var renderStart = Stopwatch.GetTimestamp();
        fallbackSource.Update(scene.Timeline.VideoInfo.GetTimeFrom(frame), TimelineSourceUsage.Exporting);
        fallbackCache?.Attach(fallbackSource);
        RenderScheduler.Draw(outputContext.DeviceContext, fallbackTarget!, fallbackSource, origin);
        timing.Add(ExportTiming.Stage.Render, Stopwatch.GetElapsedTime(renderStart));

        if (innerWriter is IVideoFileWriter3 { IsGpuFrameSupported: true } gpuWriter)
        {
            var encodeStart = Stopwatch.GetTimestamp();
            gpuWriter.WriteVideo(fallbackTarget!);
            timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
            return;
        }

        var transferStart = Stopwatch.GetTimestamp();
        fallbackReadable!.CopyFromBitmap(fallbackTarget!).CheckError();
        if (innerWriter is IVideoFileWriter2 bitmapWriter)
        {
            timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(transferStart));
            var encodeStart = Stopwatch.GetTimestamp();
            bitmapWriter.WriteVideo(fallbackReadable);
            timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
            return;
        }

        fallbackReadable.ToBytes(ref fallbackPixels);
        timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(transferStart));
        var legacyStart = Stopwatch.GetTimestamp();
#pragma warning disable CS0618
        innerWriter.WriteVideo(fallbackPixels);
#pragma warning restore CS0618
        timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(legacyStart));
    }

    private void RunWorker()
    {
        ID3D11Texture2D?[]? workerSharedTextures = null;
        IDXGIKeyedMutex?[]? workerMutexes = null;
        try
        {
            using var devices = new GraphicsDevices();
            using var context = devices.CreateContext();
            if (!scene.TryCreateVideoSource(context, out var source) || source is null)
                throw new InvalidOperationException("描画用のタイムラインを作成できませんでした。");

            using (var cache = useItemRenderCache ? new ItemRenderCache(width, height) : null)
            using (source)
            {
                var d2d = context.DeviceContext;
                using var target = d2d.CreateNotInitializedBitmap(width, height, BitmapOptions.Target | BitmapOptions.CannotDraw);
                using var targetSurface = gpuSlots is not null ? target.Surface : null;
                using var targetTexture = targetSurface?.QueryInterface<ID3D11Texture2D>();
                using var readable = gpuSlots is null
                    ? d2d.CreateNotInitializedBitmap(width, height, BitmapOptions.CannotDraw | BitmapOptions.CpuRead)
                    : null;

                if (gpuSlots is not null)
                {
                    workerSharedTextures = new ID3D11Texture2D?[gpuSlots.Length];
                    workerMutexes = new IDXGIKeyedMutex?[gpuSlots.Length];
                }

                var videoInfo = scene.Timeline.VideoInfo;
                long localRenderTicks = 0;
                long localTransferTicks = 0;
                long localSkippedFrames = 0;

                while (!cancellation.IsCancellationRequested)
                {
                    var chunkIndex = Interlocked.Increment(ref nextChunkIndex);
                    if (chunkIndex >= plan.Chunks.Count)
                        break;

                    var (from, to) = plan.Chunks[chunkIndex];
                    for (var frame = from; frame < to; frame++)
                    {
                        if (cancellation.IsCancellationRequested)
                            return;

                        var isDuplicate = frame > from && staticFrameDetector.CanSkipFrame(frame, source);
                        if (!isDuplicate)
                        {
                            var renderStart = Stopwatch.GetTimestamp();
                            source.Update(videoInfo.GetTimeFrom(frame), TimelineSourceUsage.Exporting);
                            cache?.Attach(source);
                            RenderScheduler.Draw(d2d, target, source, origin);
                            localRenderTicks += Stopwatch.GetTimestamp() - renderStart;
                        }
                        else
                        {
                            localSkippedFrames++;
                        }

                        var slot = frame % plan.WindowSize;
                        lock (sync)
                        {
                            while (frame - nextOutputFrame >= plan.WindowSize && !cancellation.IsCancellationRequested)
                                Monitor.Wait(sync);

                            if (cancellation.IsCancellationRequested)
                                return;
                        }

                        if (!isDuplicate)
                        {
                            var transferStart = Stopwatch.GetTimestamp();
                            if (gpuSlots is not null && workerSharedTextures is not null && workerMutexes is not null && targetTexture is not null)
                            {
                                if (workerSharedTextures[slot] is null)
                                {
                                    var sharedTexture = devices.D3D.Device.OpenSharedResource<ID3D11Texture2D>(gpuSlots[slot].SharedHandle);
                                    workerSharedTextures[slot] = sharedTexture;
                                    workerMutexes[slot] = sharedTexture.QueryInterface<IDXGIKeyedMutex>();
                                }

                                var mutex = workerMutexes[slot]!;
                                mutex.AcquireSync(0, int.MaxValue);
                                try
                                {
                                    devices.D3D.DeviceContext.CopyResource(workerSharedTextures[slot]!, targetTexture);
                                }
                                finally
                                {
                                    mutex.ReleaseSync(1);
                                }
                            }
                            else if (cpuSlots is not null && readable is not null)
                            {
                                readable.CopyFromBitmap(target).CheckError();
                                readable.ToBytes(ref cpuSlots[slot]);
                            }

                            localTransferTicks += Stopwatch.GetTimestamp() - transferStart;
                        }

                        lock (sync)
                        {
                            slotDuplicate[slot] = isDuplicate;
                            slotFrames[slot] = frame;
                            Monitor.PulseAll(sync);
                        }
                    }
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
        finally
        {
            if (workerMutexes is not null)
            {
                foreach (var mutex in workerMutexes)
                    mutex?.Dispose();
            }

            if (workerSharedTextures is not null)
            {
                foreach (var texture in workerSharedTextures)
                    texture?.Dispose();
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

    private void DisposeOwnedResources()
    {
        fallbackSource?.Dispose();
        fallbackCache?.Dispose();
        fallbackTarget?.Dispose();
        fallbackReadable?.Dispose();
        cpuReadableBitmap?.Dispose();
        cpuUploadTarget?.Dispose();
        lastGpuBitmap?.Dispose();
        lastGpuTexture?.Dispose();
        if (gpuSlots is not null)
        {
            foreach (var slot in gpuSlots)
                slot?.Dispose();
        }

        outputContext?.Dispose();
        outputDevices?.Dispose();
        cancellation.Dispose();
    }

    private static GpuRingSlot[] CreateGpuSlots(GraphicsDevices outputDevices, IGraphicsDevicesAndContext outputContext, int count, int width, int height)
    {
        var slots = new GpuRingSlot[count];
        try
        {
            for (var i = 0; i < count; i++)
                slots[i] = new GpuRingSlot(outputDevices, outputContext, width, height);

            return slots;
        }
        catch
        {
            foreach (var slot in slots)
                slot?.Dispose();
            throw;
        }
    }
}
