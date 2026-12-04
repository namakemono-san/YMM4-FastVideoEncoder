using System.Diagnostics;
using System.Numerics;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4FastVideoEncoder.Core.Encoding;
using YMM4FastVideoEncoder.Core.Telemetry;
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
                MiscFlags = ResourceOptionFlags.SharedKeyedMutex
            };

            ID3D11Texture2D? sharedTexture = null;
            IDXGIKeyedMutex? outputMutex = null;
            ID2D1Bitmap1? outputBitmap = null;
            try
            {
                sharedTexture = outputDevices.D3D.Device.CreateTexture2D(description);
                using var resource = sharedTexture.QueryInterface<IDXGIResource>();
                var sharedHandle = resource.SharedHandle;
                outputMutex = sharedTexture.QueryInterface<IDXGIKeyedMutex>();
                using var surface = sharedTexture.QueryInterface<IDXGISurface>();
                var properties = new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    96f,
                    96f,
                    BitmapOptions.Target | BitmapOptions.CannotDraw);
                outputBitmap = outputContext.DeviceContext.CreateBitmapFromDxgiSurface(surface, properties);

                SharedTexture = sharedTexture;
                SharedHandle = sharedHandle;
                OutputMutex = outputMutex;
                OutputBitmap = outputBitmap;
            }
            catch
            {
                outputBitmap?.Dispose();
                outputMutex?.Dispose();
                sharedTexture?.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            OutputBitmap.Dispose();
            OutputMutex.Dispose();
            SharedTexture.Dispose();
        }
    }

    private readonly IVideoFileWriter _innerWriter;
    private readonly Scene _scene;
    private readonly RenderScheduler.Plan _plan;
    private readonly PluginLaneDispatcher _lanes;
    private readonly ExportTiming _timing;
    private readonly bool _useItemRenderCache;
    private readonly StaticFrameDetector _staticFrameDetector;
    private readonly int _width;
    private readonly int _height;
    private readonly int _pitch;
    private readonly Vector2 _origin;
    private readonly bool _forwardAudio;
    private readonly GraphicsDevices _outputDevices;
    private readonly IGraphicsDevicesAndContext? _outputContext;
    private readonly GpuRingSlot[]? _gpuSlots;
    private readonly ID3D11Texture2D? _lastGpuTexture;
    private readonly ID2D1Bitmap1? _lastGpuBitmap;
    private readonly byte[][]? _cpuSlots;
    private readonly ID2D1Bitmap1? _cpuUploadTarget;
    private readonly ID2D1Bitmap1? _cpuReadableBitmap;
    private readonly int[] _slotFrames;
    private readonly bool[] _slotDuplicate;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task[] _workerTasks;
    private int _activeWorkers;
    private int _nextOutputFrame;
    private Exception? _workerError;
    private bool _fallbackSequential;
    private ITimelineSource? _fallbackSource;
    private ItemRenderCache? _fallbackCache;
    private ID2D1Bitmap1? _fallbackTarget;
    private ID2D1Bitmap1? _fallbackReadable;
    private byte[] _fallbackPixels = [];
    private byte[]? _lastCpuPixels;
    private bool _hasLastFrame;
    private long _totalCacheHits;
    private long _totalCacheBakes;
    private long _totalSkippedFrames;
    private bool _disposed;

    public VideoFileWriterSupportedStreams SupportedStreams => VideoFileWriterSupportedStreams.Audio;

    public bool IsGpuDirect => _gpuSlots is not null;

    public ParallelVideoFileWriter(IVideoFileWriter innerWriter, Scene scene, RenderScheduler.Plan plan, ExportTiming timing, bool useItemRenderCache)
    {
        _innerWriter = innerWriter;
        _scene = scene;
        _plan = plan;
        _timing = timing;
        _useItemRenderCache = useItemRenderCache;
        _staticFrameDetector = new StaticFrameDetector(scene);
        _width = scene.Width;
        _height = scene.Height;
        _pitch = _width * 4;
        _origin = new Vector2(_width / 2f, _height / 2f);
        _forwardAudio = innerWriter.SupportedStreams.HasFlag(VideoFileWriterSupportedStreams.Audio);
        _nextOutputFrame = plan.Start;
        var (laneFlags, lanePlugins) = RenderScheduler.FindPluginLaneRanges(scene, plan.Chunks);
        _lanes = new PluginLaneDispatcher(laneFlags);
        timing.SetPluginLane(_lanes.LaneCount, plan.Chunks.Count, lanePlugins);
        if (_lanes.LaneCount > 0)
            Log.Default.Write($"[YMM4 Fast Video Encoder] Plugin lane: {_lanes.LaneCount}/{plan.Chunks.Count} chunks rendered on a single worker for {string.Join(", ", lanePlugins)}");

        _slotFrames = new int[plan.WindowSize];
        _slotDuplicate = new bool[plan.WindowSize];
        Array.Fill(_slotFrames, -1);

        _outputDevices = new GraphicsDevices();
        try
        {
            _outputContext = _outputDevices.CreateContext();
            if (plan.UseGpuRing && innerWriter is IVideoFileWriter2)
            {
                try
                {
                    _gpuSlots = CreateGpuSlots(_outputDevices, _outputContext, plan.WindowSize, _width, _height);
                    switch (innerWriter)
                    {
                        case NativeEncoderVideoFileWriter:
                            break;
                        case IVideoFileWriter3 { IsGpuFrameSupported: true }:
                        {
                            var lastDesc = new Texture2DDescription
                            {
                                Width = _width,
                                Height = _height,
                                MipLevels = 1,
                                ArraySize = 1,
                                Format = Format.B8G8R8A8_UNorm,
                                SampleDescription = new SampleDescription(1, 0),
                                Usage = ResourceUsage.Default,
                                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                                CPUAccessFlags = CpuAccessFlags.None,
                                MiscFlags = ResourceOptionFlags.None
                            };
                            _lastGpuTexture = _outputDevices.D3D.Device.CreateTexture2D(lastDesc);
                            using var lastSurface = _lastGpuTexture.QueryInterface<IDXGISurface>();
                            var lastProps = new BitmapProperties1(
                                new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                                96f,
                                96f,
                                BitmapOptions.Target | BitmapOptions.CannotDraw);
                            _lastGpuBitmap = _outputContext.DeviceContext.CreateBitmapFromDxgiSurface(lastSurface, lastProps);
                            break;
                        }
                        default:
                            _cpuReadableBitmap = _outputContext.DeviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.CannotDraw | BitmapOptions.CpuRead);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Log.Default.Write($"[YMM4 Fast Video Encoder] Failed to create shared GPU textures, switching to CPU path: {ex.Message}");
                    if (_gpuSlots is not null)
                    {
                        foreach (var slot in _gpuSlots)
                            slot.Dispose();
                    }
                    _gpuSlots = null;
                    _lastGpuBitmap?.Dispose();
                    _lastGpuBitmap = null;
                    _lastGpuTexture?.Dispose();
                    _lastGpuTexture = null;
                    _cpuReadableBitmap?.Dispose();
                    _cpuReadableBitmap = null;
                }
            }

            if (_gpuSlots is null)
            {
                _cpuSlots = new byte[plan.WindowSize][];
                for (var i = 0; i < _cpuSlots.Length; i++)
                    _cpuSlots[i] = new byte[_pitch * _height];

                if (innerWriter is IVideoFileWriter2)
                {
                    _cpuUploadTarget = _outputContext.DeviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.Target | BitmapOptions.CannotDraw);
                    if (innerWriter is not IVideoFileWriter3 { IsGpuFrameSupported: true })
                        _cpuReadableBitmap = _outputContext.DeviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.CannotDraw | BitmapOptions.CpuRead);
                }
            }

            _activeWorkers = plan.Workers;
            _workerTasks = new Task[plan.Workers];
            for (var i = 0; i < plan.Workers; i++)
            {
                var workerIndex = i;
                _workerTasks[i] = Task.Factory.StartNew(() => RunWorker(workerIndex), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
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
        if (_forwardAudio)
        {
            var audioStart = Stopwatch.GetTimestamp();
            _innerWriter.WriteAudio(samples);
            _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(audioStart));
        }

        if (_nextOutputFrame >= _plan.End)
            return;

        WriteNextVideoFrame();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        var status = "dispose_error";
        var cancelled = _nextOutputFrame < _plan.End;
        var writtenFrames = Math.Max(0, _nextOutputFrame - _plan.Start);
        try
        {
            StopWorkers();
            if (_fallbackCache is not null)
            {
                Interlocked.Add(ref _totalCacheHits, _fallbackCache.Hits);
                Interlocked.Add(ref _totalCacheBakes, _fallbackCache.Bakes);
            }

            DisposeOwnedResources();

            var muxStart = Stopwatch.GetTimestamp();
            try
            {
                _innerWriter.Dispose();
                status = cancelled
                    ? "writer_cancelled"
                    : _fallbackSequential
                        ? "writer_disposed_fallback"
                        : "writer_disposed";
            }
            finally
            {
                _timing.AddMux(ExportTiming.Stage.MuxFinalize, Stopwatch.GetElapsedTime(muxStart));
            }
        }
        finally
        {
            var hits = Volatile.Read(ref _totalCacheHits);
            var bakes = Volatile.Read(ref _totalCacheBakes);
            var skipped = Volatile.Read(ref _totalSkippedFrames);
            if (_useItemRenderCache || skipped > 0)
                Log.Default.Write($"[YMM4 Fast Video Encoder] Cache/skip stats: hits={hits} bakes={bakes} skipped={skipped}");
            _timing.WriteLog(
                status,
                writtenFrames,
                _useItemRenderCache,
                false,
                hits,
                bakes,
                skipped);
        }
    }

    private void WriteNextVideoFrame()
    {
        var frame = _nextOutputFrame;
        if (_fallbackSequential)
        {
            RenderAndWriteSequentialFrame(frame);
            _nextOutputFrame = frame + 1;
            return;
        }

        var slot = frame % _plan.WindowSize;
        var isDuplicate = false;
        lock (_sync)
        {
            while (_slotFrames[slot] != frame && _workerError is null && _activeWorkers > 0 && !_cancellation.IsCancellationRequested)
                Monitor.Wait(_sync);

            if (_slotFrames[slot] != frame)
            {
                _fallbackSequential = true;
                if (_workerError is not null)
                {
                    Log.Default.Write($"[YMM4 Fast Video Encoder] Parallel rendering failed, falling back to sequential rendering from frame {frame}.", _workerError);
                    SentryReporter.ReportException("parallel_worker", _workerError, _scene.Timeline.VideoInfo, _timing.GpuName);
                }
                else if (_activeWorkers <= 0)
                {
                    Log.Default.Write($"[YMM4 Fast Video Encoder] All parallel render workers exited before frame {frame}, falling back to sequential rendering.");
                }
            }
            else
            {
                isDuplicate = _slotDuplicate[slot];
            }
        }

        if (_fallbackSequential)
        {
            _hasLastFrame = false;
            StopWorkers();
            RenderAndWriteSequentialFrame(frame);
            _nextOutputFrame = frame + 1;
            return;
        }

        try
        {
            if (isDuplicate && _hasLastFrame)
            {
                WriteDuplicateFrameToInner();
            }
            else if (_gpuSlots is not null)
            {
                var gpuSlot = _gpuSlots[slot];
                gpuSlot.OutputMutex.AcquireSync(1, int.MaxValue);
                try
                {
                    switch (_innerWriter)
                    {
                        case IVideoFileWriter3 { IsGpuFrameSupported: true } gpuWriter:
                        {
                            if (_lastGpuTexture is not null && _lastGpuBitmap is not null)
                            {
                                _outputDevices.D3D.DeviceContext.CopyResource(_lastGpuTexture, gpuSlot.SharedTexture);
                                var encodeStart = Stopwatch.GetTimestamp();
                                gpuWriter.WriteVideo(_lastGpuBitmap);
                                _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
                            }
                            else
                            {
                                var encodeStart = Stopwatch.GetTimestamp();
                                gpuWriter.WriteVideo(gpuSlot.OutputBitmap);
                                _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
                            }
                            break;
                        }
                        case IVideoFileWriter2 bitmapWriter when _cpuReadableBitmap is not null:
                        {
                            var readbackStart = Stopwatch.GetTimestamp();
                            _cpuReadableBitmap.CopyFromBitmap(gpuSlot.OutputBitmap).CheckError();
                            _timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(readbackStart));

                            var encodeStart = Stopwatch.GetTimestamp();
                            bitmapWriter.WriteVideo(_cpuReadableBitmap);
                            _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
                            break;
                        }
                    }
                }
                finally
                {
                    gpuSlot.OutputMutex.ReleaseSync(0);
                }

                _hasLastFrame = true;
            }
            else if (_cpuSlots is not null)
            {
                WriteCpuFrameToInner(_cpuSlots[slot]);
                _hasLastFrame = true;
            }
        }
        finally
        {
            lock (_sync)
            {
                _slotFrames[slot] = -1;
                _slotDuplicate[slot] = false;
                _nextOutputFrame = frame + 1;
                Monitor.PulseAll(_sync);
            }
        }
    }

    private void WriteDuplicateFrameToInner()
    {
        var encodeStart = Stopwatch.GetTimestamp();
        switch (_innerWriter)
        {
            case NativeEncoderVideoFileWriter nativeWriter:
                nativeWriter.WriteDuplicateVideo();
                break;
            case IVideoFileWriter3 { IsGpuFrameSupported: true } gpuWriter:
            {
                var bitmap = _gpuSlots is not null ? _lastGpuBitmap! : _cpuUploadTarget!;
                gpuWriter.WriteVideo(bitmap);
                break;
            }
            case IVideoFileWriter2 bitmapWriter when _cpuReadableBitmap is not null:
                bitmapWriter.WriteVideo(_cpuReadableBitmap);
                break;
            default:
                if (_lastCpuPixels is not null)
                {
#pragma warning disable CS0618
                    _innerWriter.WriteVideo(_lastCpuPixels);
#pragma warning restore CS0618
                }
                break;
        }

        _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
    }

    private void WriteCpuFrameToInner(byte[] pixels)
    {
        switch (_innerWriter)
        {
            case IVideoFileWriter3 { IsGpuFrameSupported: true } gpuWriter when _cpuUploadTarget is not null:
            {
                var transferStart = Stopwatch.GetTimestamp();
                _cpuUploadTarget.CopyFromMemory(pixels, _pitch).CheckError();
                _timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(transferStart));

                var encodeStart = Stopwatch.GetTimestamp();
                gpuWriter.WriteVideo(_cpuUploadTarget);
                _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
                return;
            }
            case IVideoFileWriter2 bitmapWriter when _cpuUploadTarget is not null && _cpuReadableBitmap is not null:
            {
                var transferStart = Stopwatch.GetTimestamp();
                _cpuUploadTarget.CopyFromMemory(pixels, _pitch).CheckError();
                _cpuReadableBitmap.CopyFromBitmap(_cpuUploadTarget).CheckError();
                _timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(transferStart));

                var encodeStart = Stopwatch.GetTimestamp();
                bitmapWriter.WriteVideo(_cpuReadableBitmap);
                _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
                return;
            }
        }

        _lastCpuPixels ??= new byte[_pitch * _height];
        Buffer.BlockCopy(pixels, 0, _lastCpuPixels, 0, Math.Min(pixels.Length, _lastCpuPixels.Length));
        var legacyStart = Stopwatch.GetTimestamp();
#pragma warning disable CS0618
        _innerWriter.WriteVideo(pixels);
#pragma warning restore CS0618
        _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(legacyStart));
    }

    private void RenderAndWriteSequentialFrame(int frame)
    {
        var outputContext = _outputContext ?? throw new InvalidOperationException("Render context is not initialized.");
        if (_fallbackSource is null)
        {
            if (!_scene.TryCreateVideoSource(outputContext, out _fallbackSource) || _fallbackSource is null)
                throw new InvalidOperationException("Failed to create timeline source for sequential fallback.");

            if (_useItemRenderCache)
                _fallbackCache = new ItemRenderCache(_width, _height);
            _fallbackTarget = outputContext.DeviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.Target | BitmapOptions.CannotDraw);
            if (_innerWriter is not IVideoFileWriter3 { IsGpuFrameSupported: true })
                _fallbackReadable = outputContext.DeviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.CannotDraw | BitmapOptions.CpuRead);
        }

        var renderStart = Stopwatch.GetTimestamp();
        _fallbackSource.Update(_scene.Timeline.VideoInfo.GetTimeFrom(frame), TimelineSourceUsage.Exporting);
        _fallbackCache?.Attach(_fallbackSource);
        RenderScheduler.Draw(outputContext.DeviceContext, _fallbackTarget!, _fallbackSource, _origin);
        _timing.Add(ExportTiming.Stage.Render, Stopwatch.GetElapsedTime(renderStart));

        if (_innerWriter is IVideoFileWriter3 { IsGpuFrameSupported: true } gpuWriter)
        {
            var encodeStart = Stopwatch.GetTimestamp();
            gpuWriter.WriteVideo(_fallbackTarget!);
            _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
            return;
        }

        var transferStart = Stopwatch.GetTimestamp();
        _fallbackReadable!.CopyFromBitmap(_fallbackTarget!).CheckError();
        if (_innerWriter is IVideoFileWriter2 bitmapWriter)
        {
            _timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(transferStart));
            var encodeStart = Stopwatch.GetTimestamp();
            bitmapWriter.WriteVideo(_fallbackReadable);
            _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));
            return;
        }

        _fallbackReadable.ToBytes(ref _fallbackPixels);
        _timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(transferStart));
        var legacyStart = Stopwatch.GetTimestamp();
#pragma warning disable CS0618
        _innerWriter.WriteVideo(_fallbackPixels);
#pragma warning restore CS0618
        _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(legacyStart));
    }

    private void RunWorker(int workerIndex)
    {
        ID3D11Texture2D?[]? workerSharedTextures = null;
        IDXGIKeyedMutex?[]? workerMutexes = null;
        try
        {
            using var devices = new GraphicsDevices();
            using var context = devices.CreateContext();
            bool sourceCreated;
            ITimelineSource? source;
            lock (_lanes.SourceLock)
                sourceCreated = _scene.TryCreateVideoSource(context, out source);
            if (!sourceCreated || source is null)
                throw new InvalidOperationException("Failed to create timeline source for rendering.");

            using var cache = _useItemRenderCache ? new ItemRenderCache(_width, _height) : null;
            using var sourceRelease = _lanes.Own(source);
            var ownedSource = source;
            var deviceContext = context.DeviceContext;
            using var target = deviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.Target | BitmapOptions.CannotDraw);
            using var targetSurface = _gpuSlots is not null ? target.Surface : null;
            using var targetTexture = targetSurface?.QueryInterface<ID3D11Texture2D>();
            using var readable = _gpuSlots is null
                ? deviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.CannotDraw | BitmapOptions.CpuRead)
                : null;

            if (_gpuSlots is not null)
            {
                workerSharedTextures = new ID3D11Texture2D?[_gpuSlots.Length];
                workerMutexes = new IDXGIKeyedMutex?[_gpuSlots.Length];
            }

            var videoInfo = _scene.Timeline.VideoInfo;
            long localRenderTicks = 0;
            long localTransferTicks = 0;
            long localSkippedFrames = 0;

            while (!_cancellation.IsCancellationRequested)
            {
                if (!_lanes.TryTake(workerIndex == 0, out var chunkIndex))
                    break;

                var (from, to) = _plan.Chunks[chunkIndex];
                for (var frame = from; frame < to; frame++)
                {
                    if (_cancellation.IsCancellationRequested)
                        return;

                    var isDuplicate = frame > from && _staticFrameDetector.CanSkipFrame(frame, ownedSource);
                    if (!isDuplicate)
                    {
                        var renderStart = Stopwatch.GetTimestamp();
                        ownedSource.Update(videoInfo.GetTimeFrom(frame), TimelineSourceUsage.Exporting);
                        cache?.Attach(ownedSource);
                        RenderScheduler.Draw(deviceContext, target, ownedSource, _origin);
                        localRenderTicks += Stopwatch.GetTimestamp() - renderStart;
                    }
                    else
                    {
                        localSkippedFrames++;
                    }

                    var slot = frame % _plan.WindowSize;
                    lock (_sync)
                    {
                        while (frame - _nextOutputFrame >= _plan.WindowSize && !_cancellation.IsCancellationRequested)
                            Monitor.Wait(_sync);

                        if (_cancellation.IsCancellationRequested)
                            return;
                    }

                    if (!isDuplicate)
                    {
                        var transferStart = Stopwatch.GetTimestamp();
                        if (_gpuSlots is not null && workerSharedTextures is not null && workerMutexes is not null && targetTexture is not null)
                        {
                            if (workerSharedTextures[slot] is null)
                            {
                                var sharedTexture = devices.D3D.Device.OpenSharedResource<ID3D11Texture2D>(_gpuSlots[slot].SharedHandle);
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
                        else if (_cpuSlots is not null && readable is not null)
                        {
                            readable.CopyFromBitmap(target).CheckError();
                            readable.ToBytes(ref _cpuSlots[slot]);
                        }

                        localTransferTicks += Stopwatch.GetTimestamp() - transferStart;
                    }

                    lock (_sync)
                    {
                        _slotDuplicate[slot] = isDuplicate;
                        _slotFrames[slot] = frame;
                        Monitor.PulseAll(_sync);
                    }
                }
            }

            if (localRenderTicks > 0)
                _timing.Add(ExportTiming.Stage.Render, Stopwatch.GetElapsedTime(0, localRenderTicks));
            if (localTransferTicks > 0)
                _timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(0, localTransferTicks));
            if (localSkippedFrames > 0)
                Interlocked.Add(ref _totalSkippedFrames, localSkippedFrames);
            if (cache is null)
                return;

            Interlocked.Add(ref _totalCacheHits, cache.Hits);
            Interlocked.Add(ref _totalCacheBakes, cache.Bakes);
        }
        catch (Exception ex) when (!_cancellation.IsCancellationRequested)
        {
            lock (_sync)
            {
                _workerError ??= ex;
                Monitor.PulseAll(_sync);
            }
        }
        finally
        {
            lock (_sync)
            {
                _activeWorkers--;
                Monitor.PulseAll(_sync);
            }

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
        lock (_sync)
        {
            _cancellation.Cancel();
            Monitor.PulseAll(_sync);
        }

        try
        {
            Task.WaitAll(_workerTasks);
        }
        catch (AggregateException)
        {
        }
    }

    private void DisposeOwnedResources()
    {
        _fallbackSource?.Dispose();
        _fallbackCache?.Dispose();
        _fallbackTarget?.Dispose();
        _fallbackReadable?.Dispose();
        _cpuReadableBitmap?.Dispose();
        _cpuUploadTarget?.Dispose();
        _lastGpuBitmap?.Dispose();
        _lastGpuTexture?.Dispose();
        if (_gpuSlots is not null)
        {
            foreach (var slot in _gpuSlots)
                slot.Dispose();
        }

        _outputContext?.Dispose();
        _outputDevices.Dispose();
        _cancellation.Dispose();
    }

    private static GpuRingSlot[] CreateGpuSlots(GraphicsDevices outputDevices, IGraphicsDevicesAndContext outputContext, int count, int width, int height)
    {
        var slots = new GpuRingSlot?[count];
        try
        {
            for (var i = 0; i < count; i++)
                slots[i] = new GpuRingSlot(outputDevices, outputContext, width, height);

            return Array.ConvertAll(slots, static slot => slot!);
        }
        catch
        {
            foreach (var slot in slots)
                slot?.Dispose();
            throw;
        }
    }
}
