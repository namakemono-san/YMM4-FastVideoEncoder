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
            var guiScene = app?.Dispatcher.Invoke(() => FindInWindows(app, videoInfo));
            if (guiScene is not null)
                return new Result(guiScene, string.Empty);

            return TryLoadFromCommandLine(videoInfo, out var cliScene, out var cliReason)
                ? new Result(cliScene, string.Empty)
                : new Result(null, cliReason ?? "Active export scene not found");
        }
        catch (Exception ex)
        {
            return new Result(null, $"{ex.GetType().Name}: {ex.Message}");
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
            reason = $"Project file not found: {fullPath}";
            return false;
        }

        var project = YukkuriMovieMaker.Json.Json.Load<Project>(fullPath);
        if (project is null)
        {
            reason = $"Failed to load project file: {fullPath}";
            return false;
        }

        project.LoadOldTimeline();
        project.ReplaceFilePath(fullPath);
        project.Migrate(YmmAccessors.GetCharacterLoadMode());

        if (project.Timelines.Count == 0)
        {
            reason = "Project contains no timelines";
            return false;
        }

        var scenes = Task.Run(() => YmmAccessors.PrepareScenesAsync(project)).GetAwaiter().GetResult();
        var index = Math.Clamp(project.SelectedTimelineIndex, 0, project.Timelines.Count - 1);
        var timeline = project.Timelines[index];
        var candidate = new Scene(timeline, scenes, []);
        if (!MatchesVideoInfo(candidate.Timeline.VideoInfo, videoInfo))
        {
            reason = "Video settings of the scene loaded from command line do not match";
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
