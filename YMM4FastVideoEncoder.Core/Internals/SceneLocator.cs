using System.Windows;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Internals;

internal static class SceneLocator
{
    public readonly record struct Result(Scene? Scene, string Reason);

    public static Result Probe(VideoInfo videoInfo)
    {
        try
        {
            var app = Application.Current;
            if (app is null) return new(null, "WPF のアプリケーションがありません");

            var scene = app.Dispatcher.Invoke(() => Find(app, videoInfo));
            return scene is null
                ? new(null, "書き出し中のシーンが見つかりません")
                : new(scene, string.Empty);
        }
        catch (Exception ex)
        {
            return new(null, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static Scene? Find(Application app, VideoInfo videoInfo)
        => app.Windows.OfType<Window>()
            .Select(x => x.DataContext)
            .Where(YmmAccessors.IsMainViewModel)
            .Select(x => YmmAccessors.CreateScene(x!))
            .FirstOrDefault(x => ReferenceEquals(x.Timeline.VideoInfo, videoInfo));
}
