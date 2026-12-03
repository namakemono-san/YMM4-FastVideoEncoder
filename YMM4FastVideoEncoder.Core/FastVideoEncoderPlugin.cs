using System.Windows;
using YMM4FastVideoEncoder.Core.Internals;
using YMM4FastVideoEncoder.Core.Rendering;
using YMM4FastVideoEncoder.Core.Settings;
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
    public string Name => "YMM4 Fast Video Encoder";

    public IPluginUpdater? Updater { get; } = new GitHubReleasesPluginUpdater<FastVideoEncoderPlugin>("namakemono-san", "YMM4-FastVideoEncoder");

    public VideoFileWriterOutputPath OutputPathMode => VideoFileWriterOutputPath.File;

    public string GetFileExtention() => FallbackWriters.Selected.GetFileExtention();

    public UIElement GetVideoConfigView(string projectName, VideoInfo videoInfo, int length)
        => new VideoConfigView(projectName, videoInfo, length);

    public bool NeedDownloadResources() => FallbackWriters.Selected.NeedDownloadResources();

    public Task DownloadResources(ProgressMessage progress, CancellationToken token)
        => FallbackWriters.Selected.DownloadResources(progress, token);

    public IVideoFileWriter CreateVideoFileWriter(string path, VideoInfo videoInfo)
    {
        var fallback = FallbackWriters.Selected;
        var timing = new ExportTiming(fallback.GetType().FullName ?? fallback.Name, videoInfo);
        IVideoFileWriter innerWriter;
        try
        {
            innerWriter = fallback.CreateVideoFileWriter(path, videoInfo);
        }
        catch
        {
            timing.WriteLog("create_error");
            throw;
        }

        if (!innerWriter.SupportedStreams.HasFlag(VideoFileWriterSupportedStreams.Video))
            return MeasuredVideoFileWriter.Wrap(innerWriter, timing);

        if (!RenderScheduler.HasEvenDimensions(videoInfo))
        {
            Log.Default.Write($"[{Name}] 解像度 {videoInfo.Width}x{videoInfo.Height} は偶数ではないため {fallback.Name} で書き出します");
            return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
        }

        var probe = SceneLocator.Probe(videoInfo);
        if (probe.Scene is not { } scene)
        {
            Log.Default.Write($"[{Name}] {fallback.Name} で書き出します: {probe.Reason}");
            return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
        }

        var (start, end) = ResolveEncodeRange(scene);
        var supportsBitmapWriter = innerWriter is IVideoFileWriter2;
        var plan = RenderScheduler.CreatePlan(scene, start, end, supportsBitmapWriter);
        if (plan.Workers < 2)
        {
            Log.Default.Write($"[{Name}] 並列対象外のため {fallback.Name} で逐次書き出しします ({end - start}フレーム)");
            return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
        }

        try
        {
            var useCache = FastVideoEncoderSettings.Default.UseItemRenderCache;
            var parallelWriter = new ParallelVideoFileWriter(innerWriter, scene, plan, timing, useCache);
            Log.Default.Write($"[{Name}] 並列描画を開始します: {scene.Width}x{scene.Height} {scene.FPS}fps frames={start}..{end} workers={plan.Workers} window={plan.WindowSize} chunks={plan.Chunks.Count} path={(parallelWriter.IsGpuDirect ? "gpu" : "cpu")} cache={(useCache ? "on" : "off")} writer={fallback.Name}");
            return parallelWriter;
        }
        catch (Exception ex)
        {
            Log.Default.Write($"[{Name}] 並列描画の初期化に失敗したため {fallback.Name} で逐次書き出しします。", ex);
            return MeasuredVideoFileWriter.Wrap(innerWriter, timing);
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
        return end > start ? (start, end) : (0, length);
    }
}
