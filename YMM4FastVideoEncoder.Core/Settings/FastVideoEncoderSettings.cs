using YukkuriMovieMaker.Plugin;

namespace YMM4FastVideoEncoder.Core.Settings;

public class FastVideoEncoderSettings : SettingsBase<FastVideoEncoderSettings>
{
    public const string DefaultFallbackPluginTypeName = "YukkuriMovieMaker.Plugin.FileWriter.MediaFoundation.MFVideoFileWriterPlugin";

    public override SettingsCategory Category => SettingsCategory.VideoFileWriter;

    public override string Name => "YMM4 Fast Video Encoder";

    public override bool HasSettingView => false;

    public override object? SettingView => null;

    public string FallbackPluginTypeName
    {
        get;
        set => Set(ref field, value);
    } = DefaultFallbackPluginTypeName;

    public bool UseItemRenderCache
    {
        get;
        set => Set(ref field, value);
    } = true;

    public bool UseBuiltInD3D12Encoder
    {
        get;
        set => Set(ref field, value);
    } = true;

    public bool UseChunkDiffCache
    {
        get;
        set => Set(ref field, value);
    } = true;

    public bool SendAnonymousTelemetry
    {
        get;
        set => Set(ref field, value);
    } = true;

    public override void Initialize()
    {
    }
}
