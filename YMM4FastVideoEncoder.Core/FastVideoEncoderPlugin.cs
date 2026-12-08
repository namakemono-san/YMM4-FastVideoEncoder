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
    internal const string EncoderOverrideVariable = "FVE_ENCODER";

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
        var canUseNative = CanUseBuiltInD3D12(path, videoInfo, out var sessionSkipReason);
        D3D12VideoEncoderSession.ProbeSummary encoderProbe = default;
        EncoderBackend? nativeBackend = null;
        GraphicsDevices? probeDevices = null;
        var d3d11DevicePtr = nint.Zero;
        try
        {
            if (canUseNative)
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

                nativeBackend = SelectNativeBackend(videoInfo, d3d11DevicePtr, fallback, out encoderProbe);
                if (nativeBackend is null)
                    sessionSkipReason = "no_hw_encoder";
            }

            var gpuName = nativeBackend?.GpuName ?? encoderProbe.AdapterName ?? string.Empty;

            var accessorsOk = YmmAccessors.TryVerifyAccessors(out var accessorReason);
            if (!accessorsOk)
            {
                Log.Default.Write($"{LogPrefix} Non-public YMM4 accessor check failed, parallel rendering disabled: {accessorReason}");
                SentryReporter.ReportWarning("accessor", accessorReason, videoInfo, gpuName);
            }

            SceneLocator.Result? cachedSceneProbe = null;
            if (nativeBackend is not null)
            {
                sessionSkipReason = !accessorsOk
                    ? "accessor"
                    : videoInfo.Hz <= 0
                        ? "no_audio_rate"
                        : null;
            }

            if (nativeBackend is not null && sessionSkipReason is null)
            {
                try
                {
                    cachedSceneProbe = SceneLocator.Probe(videoInfo);
                    if (cachedSceneProbe.Value.Scene is not { } scene)
                    {
                        sessionSkipReason = "scene_not_found";
                    }
                    else
                    {
                        var (start, end) = ResolveEncodeRange(scene);
                        var basePlan = RenderScheduler.CreatePlan(scene, start, end, true);
                        var useCache = FastVideoEncoderSettings.Default.UseItemRenderCache;
                        var useChunkCache = FastVideoEncoderSettings.Default.UseChunkDiffCache;
                        var (plannedSessions, multiChunks, planSkipReason) = RenderScheduler.CreateMultiSessionD3D12Plan(scene, basePlan, useChunkCache);
                        var sessionCount = Math.Min(plannedSessions, nativeBackend.SessionCap);
                        sessionSkipReason = sessionCount >= 2
                            ? null
                            : planSkipReason ?? "session_cap";
                        var canUseSingleSessionChunkCache = useChunkCache
                            && multiChunks.Count >= 1
                            && end - start >= 30
                            && ChunkCacheStore.HasAnyCacheableChunk(scene, multiChunks, useCache);
                        var canUseSingleSessionPipeline = end - start >= 30 && multiChunks.Count >= 1;
                        if (sessionCount >= 2 || canUseSingleSessionPipeline)
                        {
                            var multiBackend = nativeBackend;
                            var enableChunkCache = sessionCount >= 2 ? useChunkCache : canUseSingleSessionChunkCache;
                            var effectiveChunks = sessionCount >= 2 || canUseSingleSessionChunkCache
                                ? multiChunks
                                : [(start, end)];
                            var multiTiming = new ExportTiming($"{multiBackend.TimingWriterId}.x{sessionCount}", videoInfo, gpuName, path)
                            {
                                EncoderSessions = sessionCount,
                                SessionSkipReason = sessionSkipReason,
                                Project = ProjectProfile.TryAnalyze(scene, start, end)
                            };
                            var multiWriter = new ParallelD3D12VideoFileWriter(
                                path,
                                videoInfo,
                                scene,
                                start,
                                end,
                                sessionCount,
                                effectiveChunks,
                                basePlan.VideoBoundaries,
                                multiTiming,
                                useCache,
                                enableChunkCache,
                                encoderBackend: multiBackend);
                            Log.Default.Write($"{LogPrefix} Using built-in encoder: {multiBackend.DisplayName} (multi-session x{sessionCount}, planned x{plannedSessions}, cap {multiBackend.SessionCap})");
                            Log.Default.Write($"{LogPrefix} Starting parallel render + encode: {scene.Width}x{scene.Height} {scene.FPS}fps frames={start}..{end} sessions={sessionCount} chunks={effectiveChunks.Count} cache={(useCache ? "on" : "off")} diff_cache={(enableChunkCache ? "on" : "off")} encoder={multiBackend.DisplayName}");
                            return multiWriter;
                        }
                    }
                }
                catch (Exception ex)
                {
                    sessionSkipReason = "init_error";
                    Log.Default.Write($"{LogPrefix} Failed to initialize {nativeBackend.DisplayName} multi-session encoder, falling back to single session.", ex);
                    SentryReporter.ReportException(nativeBackend is EncoderBackend.MediaFoundationH264 or EncoderBackend.MediaFoundationHevc ? "init_multi_mf" : "init_multi_d3d12", ex, videoInfo, gpuName);
                }
            }

            var (innerWriter, backend) = CreateEncoderWriter(path, videoInfo, fallback, nativeBackend, gpuName);
            var nativeWriter = backend is not EncoderBackend.FallbackPlugin;
            var timing = new ExportTiming(backend.TimingWriterId, videoInfo, gpuName, path)
            {
                EncoderSessions = nativeWriter ? 1 : 0,
                SessionSkipReason = nativeBackend is not null && !nativeWriter ? "encoder_init_error" : sessionSkipReason
            };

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
                timing.Project = ProjectProfile.TryAnalyze(parallelScene, rangeStart, rangeEnd);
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
                SentryReporter.ReportException("init_parallel", ex, videoInfo, gpuName);
                return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
            }
        }
        finally
        {
            probeDevices?.Dispose();
        }
    }

    internal static bool CanUseBuiltInD3D12(string path, VideoInfo videoInfo, out string? skipReason)
    {
        skipReason = FindBuiltInSkipReason(path, videoInfo);
        return skipReason is null;
    }

    private static string? FindBuiltInSkipReason(string path, VideoInfo videoInfo)
    {
        if (!FastVideoEncoderSettings.Default.UseBuiltInD3D12Encoder)
            return "builtin_off";
        if (!RenderScheduler.HasEvenDimensions(videoInfo))
            return "odd_dimensions";
        if (!D3D12VideoEncoderSession.IsSupportedAacSampleRate(videoInfo.Hz))
            return "audio_rate";

        var ext = Path.GetExtension(path);
        if (!string.IsNullOrEmpty(ext) && !string.Equals(ext, ".mp4", StringComparison.OrdinalIgnoreCase))
            return "extension";

        var audioBitrateKbps = D3D12VideoEncoderSession.ResolveAudioBitrateKbps();
        if (D3D12VideoEncoderSession.NeedsFfmpegAac(videoInfo.Hz, audioBitrateKbps)
            && !FfmpegAacAudioBridge.TryFindFfmpegExe(out _))
        {
            return "ffmpeg_missing";
        }

        return null;
    }

    private static EncoderBackend? SelectNativeBackend(
        VideoInfo videoInfo,
        nint d3d11DevicePtr,
        IVideoFileWriterPlugin fallback,
        out D3D12VideoEncoderSession.ProbeSummary d3d12Probe)
    {
        var codec = FastVideoEncoderSettings.Default.VideoCodec;
        var encoderOverride = Environment.GetEnvironmentVariable(EncoderOverrideVariable);
        var forceMediaFoundation = string.Equals(encoderOverride, "mf", StringComparison.OrdinalIgnoreCase);
        d3d12Probe = D3D12VideoEncoderSession.Probe(
            videoInfo,
            d3d11DevicePtr,
            forceMediaFoundation ? $"D3D12 probe skipped by {EncoderOverrideVariable}={encoderOverride}" : null,
            codec);
        if (d3d12Probe.Supported)
        {
            return codec == FveVideoCodec.Hevc
                ? new EncoderBackend.D3D12Hevc(d3d12Probe.AdapterName)
                : new EncoderBackend.D3D12H264(d3d12Probe.AdapterName);
        }

        var mfProbe = MediaFoundationH264Probe.Probe(videoInfo, d3d11DevicePtr, codec);
        if (!forceMediaFoundation)
            SentryReporter.ReportProbeFailure(d3d12Probe, videoInfo, mfProbe);

        if (mfProbe.Supported)
        {
            Log.Default.Write($"{LogPrefix} D3D12 encoder unavailable ({d3d12Probe.Reason}), using Media Foundation hardware encoder \"{mfProbe.EncoderName}\" on {mfProbe.AdapterName} (max sessions {mfProbe.MaxSessions})");
            return codec == FveVideoCodec.Hevc
                ? new EncoderBackend.MediaFoundationHevc(mfProbe.AdapterName, mfProbe.EncoderName, mfProbe.MaxSessions)
                : new EncoderBackend.MediaFoundationH264(mfProbe.AdapterName, mfProbe.EncoderName, mfProbe.MaxSessions);
        }

        Log.Default.Write($"{LogPrefix} No hardware encoder available, falling back to {fallback.Name}. D3D12: {d3d12Probe.Reason} / Media Foundation: {mfProbe.Reason} / adapters: {d3d12Probe.Adapters}");
        return null;
    }

    private static (IVideoFileWriter Writer, EncoderBackend Backend) CreateEncoderWriter(
        string path,
        VideoInfo videoInfo,
        IVideoFileWriterPlugin fallback,
        EncoderBackend? nativeBackend,
        string gpuName)
    {
        if (nativeBackend is not null)
        {
            try
            {
                var session = D3D12VideoEncoderSession.Create(path, videoInfo, nativeBackend);
                var writer = new NativeEncoderVideoFileWriter(session, videoInfo);
                Log.Default.Write($"{LogPrefix} Using built-in encoder: {session.Backend.DisplayName}");
                return (writer, session.Backend);
            }
            catch (Exception ex)
            {
                Log.Default.Write($"{LogPrefix} Failed to initialize built-in encoder {nativeBackend.DisplayName}, falling back to {fallback.Name}.", ex);
                SentryReporter.ReportException(nativeBackend is EncoderBackend.MediaFoundationH264 or EncoderBackend.MediaFoundationHevc ? "init_mf" : "init_d3d12", ex, videoInfo, gpuName);
            }
        }

        var fallbackBackend = new EncoderBackend.FallbackPlugin(fallback);
        var fallbackTiming = new ExportTiming(fallbackBackend.TimingWriterId, videoInfo, gpuName, path);
        try
        {
            return (fallback.CreateVideoFileWriter(path, videoInfo), fallbackBackend);
        }
        catch (Exception ex)
        {
            SentryReporter.ReportException("init_fallback", ex, videoInfo, gpuName);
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
