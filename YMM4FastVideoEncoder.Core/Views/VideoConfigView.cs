using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using YMM4FastVideoEncoder.Core.Encoding;
using YMM4FastVideoEncoder.Core.Rendering;
using YMM4FastVideoEncoder.Core.Settings;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Views;

internal sealed class VideoConfigView : UserControl
{
    private readonly ContentControl _fallbackView = new();
    private readonly string _projectName;
    private readonly VideoInfo _videoInfo;
    private readonly int _length;
    private bool _updatingBitrateText;

    public VideoConfigView(string projectName, VideoInfo videoInfo, int length)
    {
        _projectName = projectName;
        _videoInfo = videoInfo;
        _length = length;

        var settings = FastVideoEncoderSettings.Default;
        var autoBitrateKbps = (int)(D3D12VideoEncoderSession.ComputeTargetBitrate(
            videoInfo.Width,
            videoInfo.Height,
            Math.Max(1, videoInfo.FPS)) / 1000UL);

        var grid = new Grid();
        for (var i = 0; i < 4; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition());

        var row = 0;

        var videoCodecCombo = CreateEnumComboBox(
            typeof(FveVideoCodec),
            settings,
            nameof(FastVideoEncoderSettings.VideoCodec));
        videoCodecCombo.EndEdit += (_, _) => settings.Save();

        var videoBitRateModeCombo = CreateEnumComboBox(
            typeof(FveVideoBitRateMode),
            settings,
            nameof(FastVideoEncoderSettings.VideoBitRateMode));
        var videoBitRateControlCombo = CreateEnumComboBox(
            typeof(FveVideoBitRateControlMode),
            settings,
            nameof(FastVideoEncoderSettings.VideoBitRateControlMode));

        var bitrateBox = new TextBox
        {
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var bitrateUnit = new TextBlock
        {
            Text = "kbps",
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 6, 0),
            IsHitTestVisible = false
        };
        var bitratePanel = new Grid();
        bitratePanel.Children.Add(bitrateBox);
        bitratePanel.Children.Add(bitrateUnit);

        var qualitySlider = new TextBoxSlider
        {
            Min = 1,
            Max = 100,
            DefaultMin = 1,
            DefaultMax = 100,
            DefaultValue = 70,
            Delta = 1,
            StringFormat = "F0",
            Unit = string.Empty
        };
        qualitySlider.SetBinding(TextBoxSlider.ValueProperty, new Binding(nameof(FastVideoEncoderSettings.VideoQuality))
        {
            Source = settings,
            Mode = BindingMode.TwoWay
        });
        qualitySlider.EndEdit += (_, _) =>
        {
            settings.VideoQuality = Math.Clamp(settings.VideoQuality, 1, 100);
            settings.Save();
        };

        var valueHost = new Grid();
        valueHost.Children.Add(bitratePanel);
        valueHost.Children.Add(qualitySlider);

        var audioBitRateCombo = CreateEnumComboBox(
            typeof(FveAudioBitRate),
            settings,
            nameof(FastVideoEncoderSettings.AudioBitRate));
        audioBitRateCombo.EndEdit += (_, _) => settings.Save();

        var fallbackExpander = new Expander
        {
            Header = "フォールバック時の出力設定",
            IsExpanded = !settings.UseBuiltInD3D12Encoder,
            Content = _fallbackView
        };

        void SyncEncodingControls()
        {
            var encoderEnabled = settings.UseBuiltInD3D12Encoder;
            var isAuto = settings.VideoBitRateMode == FveVideoBitRateMode.Auto;
            var isCustom = encoderEnabled && !isAuto;
            var isQuality = !isAuto && settings.VideoBitRateControlMode == FveVideoBitRateControlMode.Quality;

            videoCodecCombo.IsEnabled = encoderEnabled;
            videoBitRateModeCombo.IsEnabled = encoderEnabled;
            videoBitRateControlCombo.IsEnabled = isCustom;
            valueHost.IsEnabled = isCustom;
            audioBitRateCombo.IsEnabled = encoderEnabled;

            bitratePanel.Visibility = isQuality ? Visibility.Collapsed : Visibility.Visible;
            qualitySlider.Visibility = isQuality ? Visibility.Visible : Visibility.Collapsed;

            var displayKbps = isAuto ? autoBitrateKbps : settings.VideoBitrateKbps;
            _updatingBitrateText = true;
            bitrateBox.Text = FormatBitrate(displayKbps);
            _updatingBitrateText = false;
        }

        void CommitBitrateText()
        {
            if (settings.VideoBitRateMode == FveVideoBitRateMode.Auto)
                return;
            if (int.TryParse(bitrateBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                settings.VideoBitrateKbps = Math.Clamp(parsed, 500, 100_000);
                settings.Save();
            }
            _updatingBitrateText = true;
            bitrateBox.Text = FormatBitrate(settings.VideoBitrateKbps);
            _updatingBitrateText = false;
        }

        bitrateBox.TextChanged += (_, _) =>
        {
            if (_updatingBitrateText || settings.VideoBitRateMode == FveVideoBitRateMode.Auto)
                return;
            if (int.TryParse(bitrateBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                && parsed is >= 500 and <= 100_000)
            {
                settings.VideoBitrateKbps = parsed;
                settings.Save();
            }
        };
        bitrateBox.LostFocus += (_, _) => CommitBitrateText();
        bitrateBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
                CommitBitrateText();
        };

        videoBitRateModeCombo.EndEdit += (_, _) =>
        {
            if (settings.VideoBitRateMode == FveVideoBitRateMode.Auto)
                settings.VideoBitRateControlMode = FveVideoBitRateControlMode.UnconstrainedVbr;
            settings.Save();
            SyncEncodingControls();
        };
        videoBitRateControlCombo.EndEdit += (_, _) =>
        {
            settings.Save();
            SyncEncodingControls();
        };

        AddFullRow(grid, row++, "映像コーデック", "使用する映像コーデックを選択します（H.265 は対応 GPU のみ）", videoCodecCombo);

        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Place(
            grid,
            CreateLabel("映像ビットレート", "映像に割り当てるデータ量を指定します。大きな数値を指定するほどきれいな映像になりますが、ファイルサイズも大きくなります。"),
            row,
            0);
        Place(grid, videoBitRateModeCombo, row, 1);
        Place(grid, videoBitRateControlCombo, row, 2);
        Place(grid, valueHost, row, 3);
        row++;

        AddFullRow(grid, row++, "音声ビットレート", "音声に割り当てるデータ量を指定します", audioBitRateCombo);

        AddSeparator(grid, row++);

        var diffCacheToggle = CreateToggle(settings, nameof(FastVideoEncoderSettings.UseChunkDiffCache));
        diffCacheToggle.IsEnabled = settings.UseBuiltInD3D12Encoder;
        var encoderToggle = CreateToggle(
            settings,
            nameof(FastVideoEncoderSettings.UseBuiltInD3D12Encoder),
            () =>
            {
                SyncEncodingControls();
                diffCacheToggle.IsEnabled = settings.UseBuiltInD3D12Encoder;
                fallbackExpander.IsExpanded = !settings.UseBuiltInD3D12Encoder;
            });
        var cacheToggle = CreateToggle(settings, nameof(FastVideoEncoderSettings.UseItemRenderCache));
        AddSwitchPairRow(
            grid,
            row++,
            "内蔵エンコーダ",
            "D3D12 ハードウェアエンコーダを使用します",
            encoderToggle,
            "描画キャッシュ",
            "静止アイテムを再利用して高速化します（オフで完全一致）",
            cacheToggle);

        var telemetryToggle = CreateToggle(settings, nameof(FastVideoEncoderSettings.SendAnonymousTelemetry));
        AddSwitchPairRow(
            grid,
            row++,
            "差分キャッシュ",
            "2回目以降の書き出しで未編集区間を再利用します",
            diffCacheToggle,
            "匿名統計送信",
            "品質改善のため匿名のエラー・書き出し統計を送信します（個人情報なし）",
            telemetryToggle);

        AddSeparator(grid, row++);

        var selector = new ComboBox
        {
            ItemsSource = FallbackWriters.Candidates,
            DisplayMemberPath = nameof(IVideoFileWriterPlugin.Name),
            SelectedItem = FallbackWriters.Selected
        };
        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedItem is not IVideoFileWriterPlugin plugin)
                return;
            FallbackWriters.Select(plugin);
            ShowFallbackView(plugin);
        };
        AddFullRow(
            grid,
            row++,
            "フォールバック時の出力",
            "内蔵エンコーダ未使用時や失敗時に使用する出力プラグイン",
            selector,
            shrinkLabel: true);

        if (!RenderScheduler.HasEvenDimensions(videoInfo))
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var warningBox = new GroupBox
            {
                Header = "警告",
                Margin = new Thickness(6),
                Content = new TextBlock
                {
                    Text = $"解像度の幅・高さは偶数のみ対応です（現在: {videoInfo.Width}x{videoInfo.Height}）。フォールバック出力を使用します。",
                    Margin = new Thickness(12),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            Place(grid, warningBox, row++, 0, columnSpan: 4);
        }

        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Place(grid, fallbackExpander, row++, 0, columnSpan: 4);

        AddSeparator(grid, row);

        Content = new StackPanel
        {
            Children =
            {
                new Expander
                {
                    Header = "エンコード設定",
                    IsExpanded = true,
                    Content = grid
                }
            }
        };

        SyncEncodingControls();
        ShowFallbackView(FallbackWriters.Selected);
    }

    private static string FormatBitrate(int kbps)
        => Math.Clamp(kbps, 500, 100_000).ToString(CultureInfo.InvariantCulture);

    private static EnumComboBox CreateEnumComboBox(Type enumType, FastVideoEncoderSettings settings, string propertyName)
    {
        var combo = new EnumComboBox { EnumType = enumType };
        combo.SetBinding(EnumComboBox.ValueProperty, new Binding(propertyName)
        {
            Source = settings,
            Mode = BindingMode.TwoWay
        });
        return combo;
    }

    private static ToggleSlider CreateToggle(FastVideoEncoderSettings settings, string propertyName, Action? onChanged = null)
    {
        var toggle = new ToggleSlider
        {
            HorizontalAlignment = HorizontalAlignment.Right
        };
        toggle.SetBinding(ToggleSlider.ValueProperty, new Binding(propertyName)
        {
            Source = settings,
            Mode = BindingMode.TwoWay
        });
        toggle.EndEdit += (_, _) =>
        {
            settings.Save();
            onChanged?.Invoke();
        };
        return toggle;
    }

    private static void AddFullRow(
        Grid grid,
        int rowIndex,
        string labelText,
        string toolTip,
        FrameworkElement control,
        bool shrinkLabel = false)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var label = CreateLabel(labelText, toolTip);
        FrameworkElement labelHost = shrinkLabel
            ? new Viewbox
            {
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = label
            }
            : label;
        Place(grid, labelHost, rowIndex, 0);

        control.ToolTip ??= toolTip;
        Place(grid, control, rowIndex, 1, columnSpan: 3);
    }

    private static void AddSwitchPairRow(
        Grid grid,
        int rowIndex,
        string leftLabel,
        string leftToolTip,
        FrameworkElement leftControl,
        string rightLabel,
        string rightToolTip,
        FrameworkElement rightControl)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Place(grid, CreateLabel(leftLabel, leftToolTip), rowIndex, 0, columnSpan: 2);
        leftControl.ToolTip ??= leftToolTip;
        Place(grid, leftControl, rowIndex, 0, columnSpan: 2);

        Place(grid, CreateLabel(rightLabel, rightToolTip), rowIndex, 2, columnSpan: 2);
        rightControl.ToolTip ??= rightToolTip;
        Place(grid, rightControl, rowIndex, 2, columnSpan: 2);
    }

    private static void AddSeparator(Grid grid, int rowIndex)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Place(grid, new Separator(), rowIndex, 0, columnSpan: 4);
    }

    private static void Place(Grid grid, UIElement element, int row, int column, int columnSpan = 1)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        if (columnSpan > 1)
            Grid.SetColumnSpan(element, columnSpan);
        grid.Children.Add(element);
    }

    private static Label CreateLabel(string text, string toolTip) => new()
    {
        Content = text,
        ToolTip = toolTip
    };

    private void ShowFallbackView(IVideoFileWriterPlugin plugin)
        => _fallbackView.Content = plugin.GetVideoConfigView(_projectName, _videoInfo, _length);
}
