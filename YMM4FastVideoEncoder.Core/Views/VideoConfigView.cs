using System.Windows;
using System.Windows.Controls;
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

        var panel = new StackPanel();
        panel.Children.Add(row);
        panel.Children.Add(fallbackView);
        Content = panel;

        ShowFallbackView(FallbackWriters.Selected);
    }

    private void ShowFallbackView(IVideoFileWriterPlugin plugin)
        => fallbackView.Content = plugin.GetVideoConfigView(projectName, videoInfo, length);
}
