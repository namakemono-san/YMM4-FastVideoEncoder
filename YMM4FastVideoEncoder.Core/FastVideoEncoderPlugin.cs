using System.IO;
using System.Windows;
using YMM4FastVideoEncoder.Core.Encoding;
using YMM4FastVideoEncoder.Core.Internals;
using YMM4FastVideoEncoder.Core.Rendering;
using YMM4FastVideoEncoder.Core.Settings;
using YMM4FastVideoEncoder.Core.Telemetry;
using YMM4FastVideoEncoder.Core.Views;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Plugin.Update;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.VideoFileWriter;

namespace YMM4FastVideoEncoder.Core;

[PluginDetails(AuthorName = "namakemono-san", ContentId = "")]
public class FastVideoEncoderPlugin : IVideoFileWriterPlugin
{
    private const string LogPrefix = "[YMM4 Fast Video Encoder]";

    public string Name => "高速動画出力 (FVE)";

    public IPluginUpdater? Updater { get; } = new GitHubReleasesPluginUpdater<FastVideoEncoderPlugin>("namakemono-san", "YMM4-FastVideoEncoder");

    public VideoFileWriterOutputPath OutputPathMode => VideoFileWriterOutputPath.File;

    public string GetFileExtention()
        => FastVideoEncoderSettings.Default.UseBuiltInD3D12Encoder
            ? ".mp4"
            : FallbackWriters.Selected.GetFileExtention();

    public UIElement GetVideoConfigView(string projectName, VideoInfo videoInfo, int length)
        => new VideoConfigView(projectName, videoInfo, length);

    public bool NeedDownloadResources() => FallbackWriters.Selected.NeedDownloadResources();

    public Task DownloadResources(ProgressMessage progress, CancellationToken token)
        => FallbackWriters.Selected.DownloadResources(progress, token);

    public IVideoFileWriter CreateVideoFileWriter(string path, VideoInfo videoInfo)
    {
        var fallback = FallbackWriters.Selected;
        var canUseD3D12 = CanUseBuiltInD3D12(path, videoInfo);
        D3D12VideoEncoderSession.ProbeSummary encoderProbe = default;
        GraphicsDevices? probeDevices = null;
        var d3d11DevicePtr = nint.Zero;
        try
        {
            if (canUseD3D12)
            {
                try
                {
                    probeDevices = new GraphicsDevices();
                    d3d11DevicePtr = probeDevices.D3D.Device.NativePointer;
                }
                catch (Exception ex)
                {
                    Log.Default.Write($"{LogPrefix} Failed to create D3D11 device for adapter matching: {ex.Message}");
                }

                encoderProbe = D3D12VideoEncoderSession.Probe(videoInfo, d3d11DevicePtr);
                if (!encoderProbe.Supported)
                {
                    Log.Default.Write($"{LogPrefix} D3D12 encoder unavailable, falling back to {fallback.Name}: {encoderProbe.Reason}");
                    SentryReporter.ReportProbeFailure(encoderProbe, videoInfo);
                    canUseD3D12 = false;
                }
            }

            var accessorsOk = YmmAccessors.TryVerifyAccessors(out var accessorReason);
            if (!accessorsOk)
            {
                Log.Default.Write($"{LogPrefix} Non-public YMM4 accessor check failed, parallel rendering disabled: {accessorReason}");
                SentryReporter.ReportWarning("accessor", accessorReason, videoInfo, encoderProbe.AdapterName);
            }

            SceneLocator.Result? cachedSceneProbe = null;
            if (canUseD3D12 && accessorsOk && videoInfo.Hz > 0)
            {
                try
                {
                    cachedSceneProbe = SceneLocator.Probe(videoInfo);
                    if (cachedSceneProbe.Value.Scene is { } scene)
                    {
                        var (start, end) = ResolveEncodeRange(scene);
                        var basePlan = RenderScheduler.CreatePlan(scene, start, end, true);
                        var useCache = FastVideoEncoderSettings.Default.UseItemRenderCache;
                        var useChunkCache = FastVideoEncoderSettings.Default.UseChunkDiffCache;
                        var (sessionCount, multiChunks) = RenderScheduler.CreateMultiSessionD3D12Plan(scene, basePlan, useChunkCache);
                        var canUseSingleSessionChunkCache = useChunkCache
                            && multiChunks.Count >= 1
                            && end - start >= 30
                            && ChunkCacheStore.HasAnyCacheableChunk(scene, multiChunks, useCache);
                        if (sessionCount >= 2 || canUseSingleSessionChunkCache)
                        {
                            var multiBackend = new EncoderBackend.D3D12H264(encoderProbe.AdapterName);
                            var multiTiming = new ExportTiming($"{multiBackend.TimingWriterId}.x{sessionCount}", videoInfo, encoderProbe.AdapterName);
                            var multiWriter = new ParallelD3D12VideoFileWriter(
                                path,
                                videoInfo,
                                scene,
                                start,
                                end,
                                sessionCount,
                                multiChunks,
                                basePlan.VideoBoundaries,
                                multiTiming,
                                useCache,
                                useChunkCache,
                                d3d11Device: d3d11DevicePtr);
                            Log.Default.Write($"{LogPrefix} Using built-in encoder: {multiBackend.DisplayName} (multi-session x{sessionCount})");
                            Log.Default.Write($"{LogPrefix} Starting parallel render + encode: {scene.Width}x{scene.Height} {scene.FPS}fps frames={start}..{end} sessions={sessionCount} chunks={multiChunks.Count} cache={(useCache ? "on" : "off")} diff_cache={(useChunkCache ? "on" : "off")} encoder={multiBackend.DisplayName}");
                            return multiWriter;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Default.Write($"{LogPrefix} Failed to initialize D3D12 multi-session encoder, falling back to single session.", ex);
                    SentryReporter.ReportException("init_multi_d3d12", ex, videoInfo, encoderProbe.AdapterName);
                }
            }

            var (innerWriter, backend) = CreateEncoderWriter(path, videoInfo, fallback, canUseD3D12, encoderProbe, d3d11DevicePtr);
            var timing = new ExportTiming(backend.TimingWriterId, videoInfo, encoderProbe.AdapterName);

            if (!innerWriter.SupportedStreams.HasFlag(VideoFileWriterSupportedStreams.Video) || !accessorsOk || videoInfo.Hz <= 0)
            {
                timing.ParallelSkipReason = !innerWriter.SupportedStreams.HasFlag(VideoFileWriterSupportedStreams.Video)
                    ? "writer_no_video"
                    : !accessorsOk
                        ? "accessor"
                        : "no_audio_rate";
                return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
            }

            if (!RenderScheduler.HasEvenDimensions(videoInfo))
            {
                timing.ParallelSkipReason = "odd_dimensions";
                Log.Default.Write($"{LogPrefix} Resolution {videoInfo.Width}x{videoInfo.Height} is not even, exporting sequentially via {backend.DisplayName}");
                return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
            }

            try
            {
                var probe = cachedSceneProbe ?? SceneLocator.Probe(videoInfo);
                if (probe.Scene is not { } parallelScene)
                {
                    timing.ParallelSkipReason = "scene_not_found";
                    Log.Default.Write($"{LogPrefix} Exporting sequentially via {backend.DisplayName}: {probe.Reason}");
                    return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
                }

                var (rangeStart, rangeEnd) = ResolveEncodeRange(parallelScene);
                var supportsBitmapWriter = innerWriter is IVideoFileWriter2;
                var plan = RenderScheduler.CreatePlan(parallelScene, rangeStart, rangeEnd, supportsBitmapWriter);
                if (plan.Workers < 2)
                {
                    timing.ParallelSkipReason = plan.SequentialReason ?? "single_worker";
                    Log.Default.Write($"{LogPrefix} Parallel rendering not applicable, exporting sequentially via {backend.DisplayName} ({rangeEnd - rangeStart} frames)");
                    return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
                }

                var useCache = FastVideoEncoderSettings.Default.UseItemRenderCache;
                var parallelWriter = new ParallelVideoFileWriter(innerWriter, parallelScene, plan, timing, useCache);
                Log.Default.Write($"{LogPrefix} Starting parallel render: {parallelScene.Width}x{parallelScene.Height} {parallelScene.FPS}fps frames={rangeStart}..{rangeEnd} workers={plan.Workers} window={plan.WindowSize} chunks={plan.Chunks.Count} path={(parallelWriter.IsGpuDirect ? "gpu" : "cpu")} cache={(useCache ? "on" : "off")} encoder={backend.DisplayName}");
                return parallelWriter;
            }
            catch (Exception ex)
            {
                timing.ParallelSkipReason = "init_error";
                Log.Default.Write($"{LogPrefix} Failed to initialize parallel renderer, exporting sequentially via {backend.DisplayName}.", ex);
                SentryReporter.ReportException("init_parallel", ex, videoInfo, encoderProbe.AdapterName);
                return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
            }
        }
        finally
        {
            probeDevices?.Dispose();
        }
    }

    internal static bool CanUseBuiltInD3D12(string path, VideoInfo videoInfo)
    {
        var ext = Path.GetExtension(path);
        if (!FastVideoEncoderSettings.Default.UseBuiltInD3D12Encoder
            || !RenderScheduler.HasEvenDimensions(videoInfo)
            || !D3D12VideoEncoderSession.IsSupportedAacSampleRate(videoInfo.Hz)
            || (!string.IsNullOrEmpty(ext) && !string.Equals(ext, ".mp4", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var audioBitrateKbps = D3D12VideoEncoderSession.ResolveAudioBitrateKbps();
        if (D3D12VideoEncoderSession.NeedsFfmpegAac(videoInfo.Hz, audioBitrateKbps)
            && !FfmpegAacAudioBridge.TryFindFfmpegExe(out _))
        {
            return false;
        }

        return true;
    }

    private static (IVideoFileWriter Writer, EncoderBackend Backend) CreateEncoderWriter(
        string path,
        VideoInfo videoInfo,
        IVideoFileWriterPlugin fallback,
        bool canUseD3D12,
        D3D12VideoEncoderSession.ProbeSummary probe,
        nint d3d11DevicePtr)
    {
        if (canUseD3D12 && probe.Supported)
        {
            try
            {
                var session = D3D12VideoEncoderSession.Create(path, videoInfo, probe.AdapterName, d3d11DevicePtr);
                var writer = new NativeEncoderVideoFileWriter(session, videoInfo);
                Log.Default.Write($"{LogPrefix} Using built-in encoder: {session.Backend.DisplayName}");
                return (writer, session.Backend);
            }
            catch (Exception ex)
            {
                Log.Default.Write($"{LogPrefix} Failed to initialize built-in D3D12 encoder, falling back to {fallback.Name}.", ex);
                SentryReporter.ReportException("init_d3d12", ex, videoInfo, probe.AdapterName);
            }
        }

        var fallbackBackend = new EncoderBackend.FallbackPlugin(fallback);
        var fallbackTiming = new ExportTiming(fallbackBackend.TimingWriterId, videoInfo, probe.AdapterName);
        try
        {
            return (fallback.CreateVideoFileWriter(path, videoInfo), fallbackBackend);
        }
        catch (Exception ex)
        {
            SentryReporter.ReportException("init_fallback", ex, videoInfo, probe.AdapterName);
            fallbackTiming.WriteLog("create_error");
            throw;
        }
    }

    private static (int Start, int End) ResolveEncodeRange(Scene scene)
    {
        var length = scene.Timeline.Length;
        if (length <= 0)
            return (0, 0);

        var settings = SettingsBase<VideoFileWriterSettings>.Default;
        var start = Math.Max(0, Math.Min(Math.Min(settings.EncodeFrom, settings.EncodeTo), length - 1));
        var end = Math.Min(length, Math.Max(settings.EncodeFrom, settings.EncodeTo));
        return end > start ? (start, end) : (start, start);
    }
}
