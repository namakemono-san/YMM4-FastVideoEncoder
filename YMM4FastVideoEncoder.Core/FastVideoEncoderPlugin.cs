using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Update;

namespace YMM4FastVideoEncoder.Core;

[PluginDetails(AuthorName = "namakemono-san", ContentId = "")]
public class FastVideoEncoderPlugin : IPlugin
{
    public string Name => "YMM4 Fast Video Encoder";

    public IPluginUpdater? Updater { get; } = new GitHubReleasesPluginUpdater<FastVideoEncoderPlugin>("namakemono-san", "YMM4-FastVideoEncoder");
}
