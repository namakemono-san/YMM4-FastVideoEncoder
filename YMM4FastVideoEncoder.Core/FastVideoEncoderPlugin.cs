using System.Windows;
using YMM4FastVideoEncoder.Core.Internals;
using YMM4FastVideoEncoder.Core.Views;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Plugin.Update;
using YukkuriMovieMaker.Project;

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
        var probe = SceneLocator.Probe(videoInfo);
        Log.Default.Write(probe.Scene is null
            ? $"[{Name}] {fallback.Name} で書き出します: {probe.Reason}"
            : $"[{Name}] シーンを取得しました: {probe.Scene.Width}x{probe.Scene.Height} {probe.Scene.FPS}fps / {fallback.Name} で書き出します");

        return fallback.CreateVideoFileWriter(path, videoInfo);
    }
}
