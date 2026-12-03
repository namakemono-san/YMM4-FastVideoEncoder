using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using YMM4FastVideoEncoder.Core.Rendering;
using YMM4FastVideoEncoder.Core.Settings;
using YMM4FastVideoEncoder.Core.Telemetry;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Views;

internal sealed class VideoConfigView : UserControl
{
    private readonly ContentControl _fallbackView = new();
    private readonly string _projectName;
    private readonly VideoInfo _videoInfo;
    private readonly int _length;

    public VideoConfigView(string projectName, VideoInfo videoInfo, int length)
    {
        _projectName = projectName;
        _videoInfo = videoInfo;
        _length = length;

        var selector = new ComboBox
        {
            ItemsSource = FallbackWriters.Candidates,
            DisplayMemberPath = nameof(IVideoFileWriterPlugin.Name),
            SelectedItem = FallbackWriters.Selected,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedItem is not IVideoFileWriterPlugin plugin) return;
            FallbackWriters.Select(plugin);
            ShowFallbackView(plugin);
        };

        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(new Label { Content = "失敗したときの出力" });
        Grid.SetColumn(selector, 1);
        row.Children.Add(selector);

        var encoderCheckBox = new CheckBox
        {
            Content = "内蔵ハードウェアエンコーダを使う（D3D12 H.264）",
            IsChecked = FastVideoEncoderSettings.Default.UseBuiltInD3D12Encoder,
            Margin = new Thickness(0, 4, 0, 2)
        };
        encoderCheckBox.Checked += (_, _) => SetUseBuiltInD3D12Encoder(true);
        encoderCheckBox.Unchecked += (_, _) => SetUseBuiltInD3D12Encoder(false);

        var cacheCheckBox = new CheckBox
        {
            Content = "項目単位の描画キャッシュを使う（オフで完全一致モード）",
            IsChecked = FastVideoEncoderSettings.Default.UseItemRenderCache,
            Margin = new Thickness(0, 2, 0, 2)
        };
        cacheCheckBox.Checked += (_, _) => SetUseItemRenderCache(true);
        cacheCheckBox.Unchecked += (_, _) => SetUseItemRenderCache(false);

        var chunkCacheCheckBox = new CheckBox
        {
            Content = "差分の再書き出しキャッシュを使う（2回目以降を高速化）",
            IsChecked = FastVideoEncoderSettings.Default.UseChunkDiffCache,
            Margin = new Thickness(0, 2, 0, 2)
        };
        chunkCacheCheckBox.Checked += (_, _) => SetUseChunkDiffCache(true);
        chunkCacheCheckBox.Unchecked += (_, _) => SetUseChunkDiffCache(false);

        var telemetryCheckBox = new CheckBox
        {
            Content = "匿名のエラー・書き出し統計を送信して開発に協力する（ファイル名・個人情報は含まれません）",
            IsChecked = FastVideoEncoderSettings.Default.SendAnonymousTelemetry,
            Margin = new Thickness(0, 2, 0, 4)
        };
        telemetryCheckBox.Checked += (_, _) => SetSendAnonymousTelemetry(true);
        telemetryCheckBox.Unchecked += (_, _) => SetSendAnonymousTelemetry(false);

        var reportStatus = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        var copyReportButton = new Button
        {
            Content = "直近の計測レポートをコピー",
            Padding = new Thickness(8, 2, 8, 2)
        };
        copyReportButton.Click += (_, _) =>
        {
            var latest = SentryReporter.LatestReportLine;
            if (string.IsNullOrEmpty(latest))
            {
                reportStatus.Text = "まだ書き出し結果がありません";
                return;
            }

            Clipboard.SetText(latest);
            reportStatus.Text = "コピーしました";
        };
        var reportRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 6)
        };
        reportRow.Children.Add(copyReportButton);
        reportRow.Children.Add(reportStatus);

        var panel = new StackPanel();
        if (!RenderScheduler.HasEvenDimensions(videoInfo))
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"解像度の幅・高さは偶数のみ対応しています（現在: {videoInfo.Width}x{videoInfo.Height}）。このまま書き出すと標準の逐次出力にフォールバックします。",
                Foreground = Brushes.IndianRed,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 4)
            });
        }

        panel.Children.Add(row);
        panel.Children.Add(encoderCheckBox);
        panel.Children.Add(cacheCheckBox);
        panel.Children.Add(chunkCacheCheckBox);
        panel.Children.Add(telemetryCheckBox);
        panel.Children.Add(reportRow);
        panel.Children.Add(_fallbackView);
        Content = panel;

        ShowFallbackView(FallbackWriters.Selected);
    }

    private static void SetUseBuiltInD3D12Encoder(bool value)
    {
        var settings = FastVideoEncoderSettings.Default;
        settings.UseBuiltInD3D12Encoder = value;
        settings.Save();
    }

    private static void SetUseItemRenderCache(bool value)
    {
        var settings = FastVideoEncoderSettings.Default;
        settings.UseItemRenderCache = value;
        settings.Save();
    }

    private static void SetUseChunkDiffCache(bool value)
    {
        var settings = FastVideoEncoderSettings.Default;
        settings.UseChunkDiffCache = value;
        settings.Save();
    }

    private static void SetSendAnonymousTelemetry(bool value)
    {
        var settings = FastVideoEncoderSettings.Default;
        settings.SendAnonymousTelemetry = value;
        settings.Save();
    }

    private void ShowFallbackView(IVideoFileWriterPlugin plugin)
        => _fallbackView.Content = plugin.GetVideoConfigView(_projectName, _videoInfo, _length);
}
