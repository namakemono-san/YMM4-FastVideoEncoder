using System.IO;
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
            if (app is not null)
            {
                var guiScene = app.Dispatcher.Invoke(() => FindInWindows(app, videoInfo));
                if (guiScene is not null)
                    return new(guiScene, string.Empty);
            }

            if (TryLoadFromCommandLine(videoInfo, out var cliScene, out var cliReason))
                return new(cliScene, string.Empty);

            return new(null, cliReason ?? "書き出し中のシーンが見つかりません");
        }
        catch (Exception ex)
        {
            return new(null, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static Scene? FindInWindows(Application app, VideoInfo videoInfo)
        => app.Windows.OfType<Window>()
            .Select(x => x.DataContext)
            .Where(YmmAccessors.IsMainViewModel)
            .Select(x => YmmAccessors.CreateScene(x!))
            .FirstOrDefault(x => ReferenceEquals(x.Timeline.VideoInfo, videoInfo));

    private static bool TryLoadFromCommandLine(VideoInfo videoInfo, out Scene? scene, out string? reason)
    {
        scene = null;
        reason = null;
        var args = Environment.GetCommandLineArgs();
        if (!YmmAccessors.TryParseCommandLineArguments(args, out var inputPath, out _))
            return false;

        var fullPath = Path.GetFullPath(inputPath);
        if (!File.Exists(fullPath))
        {
            reason = $"プロジェクトファイルが見つかりません: {fullPath}";
            return false;
        }

        var project = YukkuriMovieMaker.Json.Json.Load<YukkuriMovieMaker.Project.Project>(fullPath);
        if (project is null)
        {
            reason = $"プロジェクトの読み込みに失敗しました: {fullPath}";
            return false;
        }

        project.LoadOldTimeline();
        project.ReplaceFilePath(fullPath);
        project.Migrate(YmmAccessors.GetCharacterLoadMode());

        var scenes = Task.Run(() => YmmAccessors.PrepareScenesAsync(project)).GetAwaiter().GetResult();
        var index = Math.Clamp(project.SelectedTimelineIndex, 0, project.Timelines.Count - 1);
        var timeline = project.Timelines[index];
        var candidate = new Scene(timeline, scenes, []);
        if (!MatchesVideoInfo(candidate.Timeline.VideoInfo, videoInfo))
        {
            reason = "コマンドラインから読み込んだシーンの映像設定が一致しません";
            return false;
        }

        scene = candidate;
        return true;
    }

    private static bool MatchesVideoInfo(VideoInfo actual, VideoInfo expected)
        => actual.Width == expected.Width
            && actual.Height == expected.Height
            && actual.FPS == expected.FPS
            && actual.Hz == expected.Hz;
}
