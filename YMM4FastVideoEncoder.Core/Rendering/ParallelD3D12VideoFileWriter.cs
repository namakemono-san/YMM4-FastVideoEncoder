using System.Diagnostics;
using System.Numerics;
using System.Threading.Channels;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4FastVideoEncoder.Core.Encoding;
using YMM4FastVideoEncoder.Core.Telemetry;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Rendering;

internal sealed class ParallelD3D12VideoFileWriter : IVideoFileWriter
{
    private const long MaxPendingPacketBytes = 256L * 1024 * 1024;
    private const int MaxPendingAudioChunks = 4096;

    private readonly Scene _scene;
    private readonly VideoInfo _videoInfo;
    private readonly int _startFrame;
    private readonly int _totalFrames;
    private readonly IReadOnlyList<(int Start, int End)> _chunks;
    private readonly List<(int StartChunk, int EndChunk)> _chunkBatches;
    private readonly PluginLaneDispatcher _lanes;
    private readonly ExportTiming _timing;
    private readonly bool _useItemRenderCache;
    private readonly ChunkCacheStore? _chunkCacheStore;
    private readonly ChunkCacheStore.Context? _chunkCacheContext;
    private readonly Channel<(string Key, List<EncodedVideoPacket> Packets)>? _cacheSaveChannel;
    private readonly Task? _cacheSaveTask;
    private readonly byte[] _spsPps;
    private readonly StaticFrameDetector _staticFrameDetector;
    private readonly int _width;
    private readonly int _height;
    private readonly Vector2 _origin;
    private readonly bool _hasAudio;
    private readonly D3D12PacketEncoderSession?[] _sessions;
    private readonly List<EncodedVideoPacket>?[] _workerCaptureBuffers;
    private readonly D3D12Mp4Muxer _muxer;
    private readonly EncoderBackend? _encoderBackend;
    private readonly Dictionary<ulong, EncodedVideoPacket> _pendingPackets = [];
    private readonly Queue<float[]> _pendingAudio = new();
    private readonly object _sync = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task[] _workerTasks;
    private readonly Task _muxTask;
    private int _nextOutputFrame;
    private int _activeWorkers;
    private int _audioFramesReceived;
    private long _pendingPacketBytes;
    private bool _audioCompleted;
    private bool _aborted;
    private Exception? _workerError;
    private Exception? _muxError;
    private bool _fallbackSequential;
    private GraphicsDevices? _fallbackDevices;
    private IGraphicsDevicesAndContext? _fallbackContext;
    private ITimelineSource? _fallbackSource;
    private ItemRenderCache? _fallbackCache;
    private ID2D1Bitmap1? _fallbackTarget;
    private ID3D11Texture2D? _fallbackTexture;
    private D3D12PacketEncoderSession? _fallbackEncoder;
    private readonly Queue<EncodedVideoPacket> _fallbackPackets = new();
    private long _totalCacheHits;
    private long _totalCacheBakes;
    private long _totalSkippedFrames;
    private long _chunkCacheHits;
    private long _chunkCacheMisses;
    private bool _disposed;

    public VideoFileWriterSupportedStreams SupportedStreams => VideoFileWriterSupportedStreams.Audio;

    public ParallelD3D12VideoFileWriter(
        string outputPath,
        VideoInfo videoInfo,
        Scene scene,
        int startFrame,
        int endFrame,
        int sessionCount,
        IReadOnlyList<(int Start, int End)> chunks,
        IReadOnlyList<int> videoBoundaries,
        ExportTiming timing,
        bool useItemRenderCache,
        bool useChunkDiffCache = false,
        ChunkCacheStore? chunkCacheStore = null,
        EncoderBackend? encoderBackend = null)
    {
        _encoderBackend = encoderBackend;
        _scene = scene;
        _videoInfo = videoInfo;
        _startFrame = startFrame;
        _totalFrames = endFrame - startFrame;
        _chunks = chunks;
        _chunkBatches = RenderScheduler.CreateChunkBatches(chunks, videoBoundaries, sessionCount);
        var batchRanges = new List<(int Start, int End)>(_chunkBatches.Count);
        foreach (var (firstChunk, endChunk) in _chunkBatches)
            batchRanges.Add((chunks[firstChunk].Start, chunks[endChunk - 1].End));
        var (laneFlags, lanePlugins) = RenderScheduler.FindPluginLaneRanges(scene, batchRanges);
        _lanes = new PluginLaneDispatcher(laneFlags);
        var laneChunks = 0;
        for (var i = 0; i < laneFlags.Length; i++)
        {
            if (laneFlags[i])
                laneChunks += _chunkBatches[i].EndChunk - _chunkBatches[i].StartChunk;
        }

        timing.SetPluginLane(laneChunks, chunks.Count, lanePlugins);
        if (laneChunks > 0)
            Log.Default.Write($"[YMM4 Fast Video Encoder] Plugin lane: {laneChunks}/{chunks.Count} chunks rendered on a single worker for {string.Join(", ", lanePlugins)}");
        _timing = timing;
        _useItemRenderCache = useItemRenderCache;
        _staticFrameDetector = new StaticFrameDetector(scene);
        _width = scene.Width;
        _height = scene.Height;
        _origin = new Vector2(_width / 2f, _height / 2f);
        _hasAudio = videoInfo.Hz > 0;

        _sessions = new D3D12PacketEncoderSession?[sessionCount];
        _workerCaptureBuffers = new List<EncodedVideoPacket>?[sessionCount];
        D3D12Mp4Muxer? createdMuxer = null;
        try
        {
            Parallel.For(0, sessionCount, i =>
            {
                var workerIdx = i;
                _sessions[workerIdx] = D3D12PacketEncoderSession.Create(videoInfo, packet => OnSessionPacket(workerIdx, packet), backend: _encoderBackend);
            });

            var firstSession = _sessions[0]!;
            _spsPps = firstSession.SpsPps;
            for (var i = 1; i < sessionCount; i++)
            {
                if (!_spsPps.AsSpan().SequenceEqual(_sessions[i]!.SpsPps))
                    throw new InvalidOperationException("H.264 SPS/PPS mismatch across multi-session encoders.");
            }

            if (useChunkDiffCache)
            {
                var fps = Math.Max(1, videoInfo.FPS);
                var videoParams = D3D12VideoEncoderSession.ResolveVideoEncodingParameters(videoInfo);
                var gopLength = (uint)Math.Clamp(fps * 2, 30, 120);
                _chunkCacheStore = chunkCacheStore ?? new ChunkCacheStore();
                _chunkCacheContext = new ChunkCacheStore.Context(
                    scene,
                    videoInfo,
                    videoParams.TargetBitrate,
                    videoParams.PeakBitrate,
                    gopLength,
                    videoParams.Qp,
                    _spsPps,
                    firstSession.ProfileIdc,
                    firstSession.LevelIdc,
                    useItemRenderCache,
                    videoParams.RateControlFlag);
                _cacheSaveChannel = Channel.CreateBounded<(string, List<EncodedVideoPacket>)>(
                    new BoundedChannelOptions(32) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
                _cacheSaveTask = Task.Run(RunCacheSaveLoop);
            }

            createdMuxer = D3D12Mp4Muxer.Create(outputPath, videoInfo, _spsPps, firstSession.ProfileIdc, firstSession.LevelIdc);
            _muxer = createdMuxer;

            _activeWorkers = sessionCount;
            _workerTasks = new Task[sessionCount];
            for (var i = 0; i < sessionCount; i++)
            {
                var idx = i;
                _workerTasks[i] = Task.Factory.StartNew(() => RunWorker(idx), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            _muxTask = Task.Factory.StartNew(RunMuxLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            _cacheSaveChannel?.Writer.TryComplete();
            DisposeSessions();
            createdMuxer?.Dispose();
            _cancellation.Dispose();
            throw;
        }
    }

    [Obsolete]
    public void WriteVideo(byte[] frame)
    {
    }

    public void WriteAudio(float[] samples)
    {
        Interlocked.Increment(ref _audioFramesReceived);
        if (!_hasAudio || samples.Length == 0)
        {
            lock (_sync)
            {
                if (_muxError is not null)
                    throw new InvalidOperationException("An error occurred on the MP4 muxer thread.", _muxError);
            }

            return;
        }

        var copy = samples.ToArray();
        lock (_sync)
        {
            while (_pendingAudio.Count >= MaxPendingAudioChunks && _muxError is null && !_cancellation.IsCancellationRequested)
                Monitor.Wait(_sync);

            if (_muxError is not null)
                throw new InvalidOperationException("An error occurred on the MP4 muxer thread.", _muxError);

            _pendingAudio.Enqueue(copy);
            Monitor.PulseAll(_sync);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        var status = "dispose_error";
        try
        {
            bool cancelled;
            bool muxFailed;
            lock (_sync)
            {
                muxFailed = _muxError is not null;
                cancelled = muxFailed || Volatile.Read(ref _audioFramesReceived) < _totalFrames;
                _audioCompleted = true;
                if (cancelled)
                {
                    _aborted = true;
                    _cancellation.Cancel();
                }

                Monitor.PulseAll(_sync);
            }

            var waitMuxStart = Stopwatch.GetTimestamp();
            if (cancelled)
            {
                try
                {
                    _muxTask.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Log.Default.Write($"[YMM4 Fast Video Encoder] Ignoring mux task error after cancellation: {ex.Message}");
                }
            }
            else
            {
                _muxTask.GetAwaiter().GetResult();
            }

            var waitMuxElapsed = Stopwatch.GetElapsedTime(waitMuxStart);
            if (waitMuxElapsed.TotalMicroseconds > 1)
                _timing.Add(ExportTiming.Stage.EncodeWait, waitMuxElapsed);

            StopWorkers();
            if (_fallbackCache is not null)
            {
                Interlocked.Add(ref _totalCacheHits, _fallbackCache.Hits);
                Interlocked.Add(ref _totalCacheBakes, _fallbackCache.Bakes);
            }

            FlushAndDisposeFallback();
            DisposeSessions();

            var muxStart = Stopwatch.GetTimestamp();
            try
            {
                if (cancelled)
                {
                    status = muxFailed ? "writer_mux_error" : "writer_cancelled";
                }
                else
                {
                    _muxer.FinalizeOutput();
                    status = _fallbackSequential ? "writer_disposed_fallback" : "writer_disposed";
                }
            }
            finally
            {
                _muxer.Dispose();
                _timing.AddMux(ExportTiming.Stage.MuxFinalize, Stopwatch.GetElapsedTime(muxStart));
            }
        }
        finally
        {
            StopWorkers();
            CompleteCacheSaveLoop();
            FlushAndDisposeFallback();
            DisposeSessions();
            _muxer.Dispose();
            _cancellation.Dispose();
            _chunkCacheStore?.PruneIfNeeded();
            var hits = Volatile.Read(ref _totalCacheHits);
            var bakes = Volatile.Read(ref _totalCacheBakes);
            var skipped = Volatile.Read(ref _totalSkippedFrames);
            var chunkHits = Volatile.Read(ref _chunkCacheHits);
            var chunkMisses = Volatile.Read(ref _chunkCacheMisses);
            if (_useItemRenderCache || skipped > 0 || chunkHits > 0 || chunkMisses > 0)
                Log.Default.Write($"[YMM4 Fast Video Encoder] Cache/skip stats: hits={hits} bakes={bakes} skipped={skipped} chunk_hits={chunkHits} chunk_misses={chunkMisses}");
            _timing.WriteLog(
                status,
                status is "writer_disposed" or "writer_disposed_fallback" ? _totalFrames : Volatile.Read(ref _nextOutputFrame),
                _useItemRenderCache,
                _chunkCacheStore is not null,
                hits,
                bakes,
                skipped,
                chunkHits,
                chunkMisses);
        }
    }

    private void OnSessionPacket(int workerIndex, EncodedVideoPacket packet)
    {
        _workerCaptureBuffers[workerIndex]?.Add(packet);
        OnWorkerPacket(packet);
    }

    private void OnWorkerPacket(EncodedVideoPacket packet)
    {
        lock (_sync)
        {
            _pendingPackets[packet.FrameIndex] = packet;
            _pendingPacketBytes += packet.Data.Length;
            Monitor.PulseAll(_sync);
        }
    }

    private void RunMuxLoop()
    {
        try
        {
            while (true)
            {
                float[]? audioChunk = null;
                EncodedVideoPacket videoPacket = default;
                var hasVideoPacket = false;
                var needSequential = false;
                var seqFrameOffset = 0;

                lock (_sync)
                {
                    while (true)
                    {
                        if (_aborted)
                            return;

                        if (_pendingAudio.Count >= MaxPendingAudioChunks / 2)
                        {
                            audioChunk = _pendingAudio.Dequeue();
                            Monitor.PulseAll(_sync);
                            break;
                        }

                        if (!_fallbackSequential && _nextOutputFrame < _totalFrames && _pendingPackets.Remove((ulong)_nextOutputFrame, out videoPacket))
                        {
                            _pendingPacketBytes -= videoPacket.Data.Length;
                            hasVideoPacket = true;
                            _nextOutputFrame++;
                            Monitor.PulseAll(_sync);
                            break;
                        }

                        if (_pendingAudio.Count > 0)
                        {
                            audioChunk = _pendingAudio.Dequeue();
                            Monitor.PulseAll(_sync);
                            break;
                        }

                        if (_nextOutputFrame < _totalFrames && (_fallbackSequential || _workerError is not null || _activeWorkers <= 0))
                        {
                            if (!_fallbackSequential)
                            {
                                _fallbackSequential = true;
                                _pendingPackets.Clear();
                                _pendingPacketBytes = 0;
                                if (_workerError is not null)
                                {
                                    Log.Default.Write($"[YMM4 Fast Video Encoder] Multi-session encoding failed, falling back to sequential encoding from frame {_startFrame + _nextOutputFrame}.", _workerError);
                                    SentryReporter.ReportException("d3d12_worker", _workerError, _videoInfo, _timing.GpuName);
                                }
                                else
                                {
                                    Log.Default.Write($"[YMM4 Fast Video Encoder] All encoder workers exited before frame {_startFrame + _nextOutputFrame}, falling back to sequential encoding.");
                                    SentryReporter.ReportWarning("d3d12_worker", $"missing frame {_nextOutputFrame}", _videoInfo, _timing.GpuName);
                                }
                            }

                            needSequential = true;
                            seqFrameOffset = _nextOutputFrame;
                            _nextOutputFrame++;
                            break;
                        }

                        if (_audioCompleted && _pendingAudio.Count == 0 && _nextOutputFrame >= _totalFrames)
                            return;

                        Monitor.Wait(_sync);
                    }
                }

                if (audioChunk is not null)
                {
                    var muxStart = Stopwatch.GetTimestamp();
                    _muxer.WriteAudio(audioChunk);
                    _timing.AddMux(ExportTiming.Stage.MuxAudio, Stopwatch.GetElapsedTime(muxStart));
                }

                if (hasVideoPacket)
                {
                    var muxStart = Stopwatch.GetTimestamp();
                    _muxer.WriteVideoPacket(videoPacket);
                    _timing.AddMux(ExportTiming.Stage.MuxVideo, Stopwatch.GetElapsedTime(muxStart));
                }

                if (!needSequential)
                    continue;

                StopWorkers();
                RenderAndEncodeSequentialFrame(seqFrameOffset);
            }
        }
        catch (Exception ex)
        {
            SentryReporter.ReportException("d3d12_mux", ex, _videoInfo, _timing.GpuName);
            lock (_sync)
            {
                _muxError = ex;
                _cancellation.Cancel();
                Monitor.PulseAll(_sync);
            }
            throw;
        }
    }

    private void RenderAndEncodeSequentialFrame(int frameOffset)
    {
        if (_fallbackSource is null)
        {
            // Workers are stopped by now; free their encoder sessions so the fallback
            // encoder does not exceed the hardware session cap (MF backend).
            DisposeSessions();
            _fallbackDevices = new GraphicsDevices();
            _fallbackContext = _fallbackDevices.CreateContext();
            if (!_scene.TryCreateVideoSource(_fallbackContext, out _fallbackSource) || _fallbackSource is null)
                throw new InvalidOperationException("Failed to create timeline source for sequential fallback.");

            if (_useItemRenderCache)
                _fallbackCache = new ItemRenderCache(_width, _height);
            _fallbackTarget = _fallbackContext.DeviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.Target | BitmapOptions.CannotDraw);
            using var surf = _fallbackTarget.Surface;
            _fallbackTexture = surf.QueryInterface<ID3D11Texture2D>();
            _fallbackEncoder = D3D12PacketEncoderSession.Create(_videoInfo, p =>
            {
                lock (_fallbackPackets)
                    _fallbackPackets.Enqueue(p);
            }, _fallbackDevices.D3D.Device.NativePointer, _encoderBackend);
            if (!_fallbackEncoder.SpsPps.AsSpan().SequenceEqual(_spsPps))
                throw new InvalidOperationException("H.264 SPS/PPS mismatch on sequential fallback encoder.");
            _fallbackEncoder.BeginChunk((ulong)frameOffset, (uint)(_startFrame + frameOffset) & 0xFFFFu);
        }

        var absoluteFrame = _startFrame + frameOffset;
        var renderStart = Stopwatch.GetTimestamp();
        _fallbackSource.Update(_scene.Timeline.VideoInfo.GetTimeFrom(absoluteFrame), TimelineSourceUsage.Exporting);
        _fallbackCache?.Attach(_fallbackSource);
        RenderScheduler.Draw(_fallbackContext!.DeviceContext, _fallbackTarget!, _fallbackSource, _origin);
        _timing.Add(ExportTiming.Stage.Render, Stopwatch.GetElapsedTime(renderStart));

        var encodeStart = Stopwatch.GetTimestamp();
        _fallbackEncoder!.EncodeGpuTexture(_fallbackTexture!, false);
        if (frameOffset + 1 >= _totalFrames)
            _fallbackEncoder.FlushChunk();
        _timing.Add(ExportTiming.Stage.EncodeWait, Stopwatch.GetElapsedTime(encodeStart));

        while (true)
        {
            EncodedVideoPacket packet;
            lock (_fallbackPackets)
            {
                if (_fallbackPackets.Count == 0)
                    break;
                packet = _fallbackPackets.Dequeue();
            }

            var muxStart = Stopwatch.GetTimestamp();
            _muxer.WriteVideoPacket(packet);
            _timing.AddMux(ExportTiming.Stage.MuxVideo, Stopwatch.GetElapsedTime(muxStart));
        }
    }

    private void RunWorker(int workerIndex)
    {
        GraphicsDevices? devices = null;
        IGraphicsDevicesAndContext? context = null;
        ITimelineSource? ownedSource = null;
        ItemRenderCache? cache = null;
        ID2D1Bitmap1? target = null;
        Vortice.DXGI.IDXGISurface? targetSurface = null;
        ID3D11Texture2D? targetTexture = null;
        try
        {
            var session = _sessions[workerIndex]!;
            var timelineVideoInfo = _scene.Timeline.VideoInfo;
            long localRenderTicks = 0;
            long localTransferTicks = 0;
            long localSkippedFrames = 0;
            long localChunkHits = 0;
            long localChunkMisses = 0;

            while (!_cancellation.IsCancellationRequested)
            {
                if (!_lanes.TryTake(workerIndex == 0, out var batchIndex))
                    break;

                var (batchStart, batchEnd) = _chunkBatches[batchIndex];
                for (var chunkIndex = batchStart; chunkIndex < batchEnd; chunkIndex++)
                {
                    if (_cancellation.IsCancellationRequested)
                        return;

                    var (from, to) = _chunks[chunkIndex];
                    var relativeStart = from - _startFrame;
                    var expectedCount = to - from;
                    var idrPicId = (uint)from & 0xFFFFu;

                    lock (_sync)
                    {
                        while (_pendingPacketBytes >= MaxPendingPacketBytes
                            && relativeStart > _nextOutputFrame
                            && _muxError is null
                            && !_cancellation.IsCancellationRequested)
                        {
                            Monitor.Wait(_sync);
                        }

                        if (_cancellation.IsCancellationRequested || _muxError is not null)
                            return;
                    }

                    string? cacheKey = null;
                    if (_chunkCacheStore is not null && _chunkCacheContext is not null
                        && _chunkCacheContext.TryComputeChunkKey(from, to, idrPicId, out var computedKey))
                    {
                        cacheKey = computedKey;
                        if (_chunkCacheStore.TryLoadChunk(cacheKey, expectedCount, _spsPps, (ulong)relativeStart, out var cachedPackets))
                        {
                            foreach (var packet in cachedPackets)
                                OnWorkerPacket(packet);
                            localChunkHits++;
                            continue;
                        }

                        localChunkMisses++;
                    }

                    if (ownedSource is null)
                    {
                        devices = new GraphicsDevices();
                        context = devices.CreateContext();
                        bool sourceCreated;
                        lock (_lanes.SourceLock)
                            sourceCreated = _scene.TryCreateVideoSource(context, out ownedSource);
                        if (!sourceCreated || ownedSource is null)
                            throw new InvalidOperationException("Failed to create timeline source for rendering.");

                        cache = _useItemRenderCache ? new ItemRenderCache(_width, _height) : null;
                        target = context.DeviceContext.CreateNotInitializedBitmap(_width, _height, BitmapOptions.Target | BitmapOptions.CannotDraw);
                        targetSurface = target.Surface;
                        targetTexture = targetSurface.QueryInterface<ID3D11Texture2D>();
                    }

                    var capture = cacheKey is not null ? new List<EncodedVideoPacket>(expectedCount) : null;
                    _workerCaptureBuffers[workerIndex] = capture;
                    try
                    {
                        session.BeginChunk((ulong)relativeStart, idrPicId);
                        var deviceContext = context!.DeviceContext;
                        for (var frame = from; frame < to; frame++)
                        {
                            if (_cancellation.IsCancellationRequested)
                                return;

                            var isDuplicate = frame > from && _staticFrameDetector.CanSkipFrame(frame, ownedSource);
                            if (!isDuplicate)
                            {
                                var renderStart = Stopwatch.GetTimestamp();
                                ownedSource.Update(timelineVideoInfo.GetTimeFrom(frame), TimelineSourceUsage.Exporting);
                                cache?.Attach(ownedSource);
                                RenderScheduler.Draw(deviceContext, target!, ownedSource, _origin);
                                localRenderTicks += Stopwatch.GetTimestamp() - renderStart;

                                var encodeStart = Stopwatch.GetTimestamp();
                                session.EncodeGpuTexture(targetTexture!, false);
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
                    finally
                    {
                        _workerCaptureBuffers[workerIndex] = null;
                    }

                    if (cacheKey is not null && capture is not null && capture.Count == expectedCount)
                        _cacheSaveChannel?.Writer.TryWrite((cacheKey, capture));
                }
            }

            if (localRenderTicks > 0)
                _timing.Add(ExportTiming.Stage.Render, Stopwatch.GetElapsedTime(0, localRenderTicks));
            if (localTransferTicks > 0)
                _timing.Add(ExportTiming.Stage.Transfer, Stopwatch.GetElapsedTime(0, localTransferTicks));
            if (localSkippedFrames > 0)
                Interlocked.Add(ref _totalSkippedFrames, localSkippedFrames);
            if (localChunkHits > 0)
                Interlocked.Add(ref _chunkCacheHits, localChunkHits);
            if (localChunkMisses > 0)
                Interlocked.Add(ref _chunkCacheMisses, localChunkMisses);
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

            targetTexture?.Dispose();
            targetSurface?.Dispose();
            target?.Dispose();
            if (ownedSource is not null)
            {
                lock (_lanes.SourceLock)
                    ownedSource.Dispose();
            }

            cache?.Dispose();
            context?.Dispose();
            devices?.Dispose();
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

    private void FlushAndDisposeFallback()
    {
        if (_fallbackEncoder is not null)
        {
            try
            {
                _fallbackEncoder.FlushChunk();
                while (true)
                {
                    EncodedVideoPacket packet;
                    lock (_fallbackPackets)
                    {
                        if (_fallbackPackets.Count == 0)
                            break;
                        packet = _fallbackPackets.Dequeue();
                    }

                    _muxer.WriteVideoPacket(packet);
                }
            }
            catch (Exception ex)
            {
                Log.Default.Write($"[YMM4 Fast Video Encoder] Failed to flush fallback encoder: {ex.Message}");
            }

            _fallbackEncoder.Dispose();
            _fallbackEncoder = null;
        }

        _fallbackSource?.Dispose();
        _fallbackSource = null;
        _fallbackCache?.Dispose();
        _fallbackCache = null;
        _fallbackTarget?.Dispose();
        _fallbackTarget = null;
        _fallbackTexture?.Dispose();
        _fallbackTexture = null;
        _fallbackContext?.Dispose();
        _fallbackContext = null;
        _fallbackDevices?.Dispose();
        _fallbackDevices = null;
    }

    private async Task RunCacheSaveLoop()
    {
        if (_cacheSaveChannel is null || _chunkCacheStore is null)
            return;

        await foreach (var (key, packets) in _cacheSaveChannel.Reader.ReadAllAsync())
            _chunkCacheStore.SaveChunk(key, _spsPps, packets);
    }

    private void CompleteCacheSaveLoop()
    {
        if (_cacheSaveChannel is null || _cacheSaveTask is null)
            return;

        _cacheSaveChannel.Writer.TryComplete();
        try
        {
            _cacheSaveTask.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Default.Write($"[YMM4 Fast Video Encoder] Background chunk cache save failed: {ex.Message}");
        }
    }

    private void DisposeSessions()
    {
        for (var i = 0; i < _sessions.Length; i++)
        {
            if (_sessions[i]?.TryGetWaitStats() is { } stats)
                _timing.AddEncoderWaits(stats);
            _sessions[i]?.Dispose();
            _sessions[i] = null;
        }
    }
}
