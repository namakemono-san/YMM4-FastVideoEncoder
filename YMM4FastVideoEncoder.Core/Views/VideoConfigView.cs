using System.Windows;
using System.Windows.Controls;
using YMM4FastVideoEncoder.Core.Settings;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Views;

internal sealed class VideoConfigView : UserControl
{
    private readonly ContentControl fallbackView = new();
    private readonly string projectName;
    private readonly VideoInfo videoInfo;
    private readonly int length;

    public VideoConfigView(string projectName, VideoInfo videoInfo, int length)
    {
        this.projectName = projectName;
        this.videoInfo = videoInfo;
        this.length = length;

        var selector = new ComboBox
        {
            ItemsSource = FallbackWriters.Candidates,
            DisplayMemberPath = nameof(IVideoFileWriterPlugin.Name),
            SelectedItem = FallbackWriters.Selected,
            HorizontalAlignment = HorizontalAlignment.Stretch,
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
            Margin = new Thickness(0, 4, 0, 2),
        };
        encoderCheckBox.Checked += (_, _) => SetUseBuiltInD3D12Encoder(true);
        encoderCheckBox.Unchecked += (_, _) => SetUseBuiltInD3D12Encoder(false);

        var cacheCheckBox = new CheckBox
        {
            Content = "項目単位の描画キャッシュを使う（オフで完全一致モード）",
            IsChecked = FastVideoEncoderSettings.Default.UseItemRenderCache,
            Margin = new Thickness(0, 2, 0, 4),
        };
        cacheCheckBox.Checked += (_, _) => SetUseItemRenderCache(true);
        cacheCheckBox.Unchecked += (_, _) => SetUseItemRenderCache(false);

        var panel = new StackPanel();
        panel.Children.Add(row);
        panel.Children.Add(encoderCheckBox);
        panel.Children.Add(cacheCheckBox);
        panel.Children.Add(fallbackView);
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

    private void ShowFallbackView(IVideoFileWriterPlugin plugin)
        => fallbackView.Content = plugin.GetVideoConfigView(projectName, videoInfo, length);
}
