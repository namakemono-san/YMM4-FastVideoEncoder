using System.ComponentModel.DataAnnotations;
using YukkuriMovieMaker.Plugin;

namespace YMM4FastVideoEncoder.Core.Settings;

public enum FveVideoCodec
{
    [Display(Name = "H.264", Description = "互換性の高い標準形式（AVC）")]
    H264 = 0,

    [Display(Name = "H.265 (HEVC)", Description = "高圧縮な形式（HEVC）。対応 GPU で利用できます")]
    Hevc = 1
}

public enum FveVideoBitRateMode
{
    [Display(Name = "自動", Description = "解像度とフレームレートから自動的にビットレートを設定します")]
    Auto,

    [Display(Name = "手動", Description = "ビットレートまたは映像品質を手動で設定します")]
    Custom
}

public enum FveVideoBitRateControlMode
{
    [Display(Name = "固定ビットレート", Description = "常に一定のビットレートでエンコードします。")]
    Cbr = 0,

    [Display(Name = "平均ビットレート", Description = "指定したビットレートを目標に、映像の動きに合わせて割り当てるビットレートを増減させます。")]
    UnconstrainedVbr = 2,

    [Display(Name = "映像品質", Description = "映像品質が常に一定になるようにビットレートを割り当てます。")]
    Quality = 3
}

public enum FveAudioBitRate
{
    [Display(Name = "576 kbps", Description = "576 kbps")]
    Kb576 = 576,

    [Display(Name = "512 kbps", Description = "512 kbps")]
    Kb512 = 512,

    [Display(Name = "384 kbps", Description = "384 kbps")]
    Kb384 = 384,

    [Display(Name = "320 kbps", Description = "320 kbps")]
    Kb320 = 320,

    [Display(Name = "256 kbps", Description = "256 kbps")]
    Kb256 = 256,

    [Display(Name = "192 kbps", Description = "192 kbps")]
    Kb192 = 192,

    [Display(Name = "160 kbps", Description = "160 kbps")]
    Kb160 = 160,

    [Display(Name = "128 kbps", Description = "128 kbps")]
    Kb128 = 128,

    [Display(Name = "96 kbps", Description = "96 kbps")]
    Kb96 = 96,

    [Display(Name = "32 kbps", Description = "32 kbps")]
    Kb32 = 32
}

public class FastVideoEncoderSettings : SettingsBase<FastVideoEncoderSettings>
{
    public const string DefaultFallbackPluginTypeName = "YukkuriMovieMaker.Plugin.FileWriter.MediaFoundation.MFVideoFileWriterPlugin";

    public override SettingsCategory Category => SettingsCategory.VideoFileWriter;

    public override string Name => "高速動画出力 (FVE)";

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

    public FveVideoCodec VideoCodec
    {
        get;
        set => Set(ref field, value);
    } = FveVideoCodec.H264;

    public FveVideoBitRateMode VideoBitRateMode
    {
        get;
        set => Set(ref field, value);
    } = FveVideoBitRateMode.Auto;

    public FveVideoBitRateControlMode VideoBitRateControlMode
    {
        get;
        set => Set(ref field, value);
    } = FveVideoBitRateControlMode.UnconstrainedVbr;

    public int VideoBitrateKbps
    {
        get;
        set => Set(ref field, value);
    } = 12_000;

    public int VideoQuality
    {
        get;
        set => Set(ref field, value);
    } = 70;

    public FveAudioBitRate AudioBitRate
    {
        get;
        set => Set(ref field, value);
    } = FveAudioBitRate.Kb192;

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
