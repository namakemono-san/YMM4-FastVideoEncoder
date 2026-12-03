using YMM4FastVideoEncoder.Core.Settings;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4FastVideoEncoder.Core;

internal static class FallbackWriters
{
    public static IReadOnlyList<IVideoFileWriterPlugin> Candidates
        => PluginLoader.VideoFileWriterPlugins
            .Where(x => x is not FastVideoEncoderPlugin && x.OutputPathMode == VideoFileWriterOutputPath.File)
            .ToArray();

    public static IVideoFileWriterPlugin Selected
    {
        get
        {
            var candidates = Candidates;
            return Find(candidates, FastVideoEncoderSettings.Default.FallbackPluginTypeName)
                ?? Find(candidates, FastVideoEncoderSettings.DefaultFallbackPluginTypeName)
                ?? (candidates.Count > 0 ? candidates[0] : null)
                ?? throw new InvalidOperationException("No file-output video writer plugin was found.");
        }
    }

    public static void Select(IVideoFileWriterPlugin plugin)
    {
        var settings = FastVideoEncoderSettings.Default;
        settings.FallbackPluginTypeName = plugin.GetType().FullName ?? string.Empty;
        settings.Save();
    }

    private static IVideoFileWriterPlugin? Find(IEnumerable<IVideoFileWriterPlugin> candidates, string typeName)
        => candidates.FirstOrDefault(x => x.GetType().FullName == typeName);
}
