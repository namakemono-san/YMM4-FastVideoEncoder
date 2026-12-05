using System.Globalization;
using YMM4FastVideoEncoder.Core.Encoding;
using YMM4FastVideoEncoder.Core.Rendering;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4FastVideoEncoder.Core.Telemetry;

/// <summary>
/// What the exported range is made of, as counts only (no names, text or paths), so export speed can be
/// compared between projects: the same PC can be fast on a tachie-only video and slow on a video-heavy one.
/// </summary>
internal sealed record ProjectProfile(
    int Items,
    int VideoItems,
    int VideoFiles,
    int ImageItems,
    int TextItems,
    int VoiceItems,
    int TachieItems,
    int ShapeItems,
    int AudioItems,
    int GroupItems,
    int OtherItems,
    int EnabledEffects,
    int PluginItems,
    int UncacheableItems,
    int MaxConcurrentItems,
    int MaxConcurrentVideos,
    double VideoCoverage)
{
    public static ProjectProfile? TryAnalyze(Scene scene, int start, int end)
    {
        try
        {
            return Analyze(scene.Timeline, start, end);
        }
        catch (Exception ex)
        {
            Log.Default.Write($"[YMM4 Fast Video Encoder] Project profile skipped: {ex.Message}");
            return null;
        }
    }

    private static ProjectProfile Analyze(Timeline timeline, int start, int end)
    {
        int items = 0, video = 0, image = 0, text = 0, voice = 0, tachie = 0, shape = 0, audio = 0, group = 0, other = 0;
        int effects = 0, plugin = 0, uncacheable = 0;
        var videoFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var itemDeltas = new SortedDictionary<int, int>();
        var videoDeltas = new SortedDictionary<int, int>();

        foreach (var item in timeline.Items)
        {
            if (item.IsHidden || !ChunkCacheStore.Context.IsLayerVisible(timeline, item.Layer))
                continue;

            var itemStart = Math.Max(start, item.Frame);
            var itemEnd = Math.Min(end, item.Frame + Math.Max(1, item.Length));
            if (itemEnd <= itemStart)
                continue;

            items++;
            switch (item)
            {
                case VideoItem videoItem:
                    video++;
                    if (!string.IsNullOrEmpty(videoItem.FilePath))
                        videoFiles.Add(videoItem.FilePath);
                    AddSpan(videoDeltas, itemStart, itemEnd);
                    break;
                case ImageItem:
                    image++;
                    break;
                case TextItem:
                    text++;
                    break;
                case VoiceItem:
                    voice++;
                    break;
                case TachieItem or TachieFaceItem:
                    tachie++;
                    break;
                case ShapeItem:
                    shape++;
                    break;
                case AudioItem:
                    audio++;
                    break;
                case GroupItem:
                    group++;
                    break;
                default:
                    other++;
                    break;
            }

            if (item is IVideoItem visual)
            {
                effects += visual.VideoEffects.Count(x => x.IsEnabled);
                AddSpan(itemDeltas, itemStart, itemEnd);
            }

            if (RenderScheduler.UsesExternalPlugin(item))
                plugin++;
            if (item is not AudioItem && !ChunkCacheStore.Context.IsItemCacheable(item))
                uncacheable++;
        }

        var (maxVideos, videoFrames) = Sweep(videoDeltas);
        var (maxItems, _) = Sweep(itemDeltas);
        var rangeFrames = Math.Max(1, end - start);
        return new ProjectProfile(
            items, video, videoFiles.Count, image, text, voice, tachie, shape, audio, group, other,
            effects, plugin, uncacheable, maxItems, maxVideos,
            Math.Round((double)videoFrames / rangeFrames, 3));
    }

    public string ToLogText() => FormattableString.Invariant(
        $"items={Items} video={VideoItems} video_files={VideoFiles} image={ImageItems} text={TextItems} voice={VoiceItems} tachie={TachieItems} shape={ShapeItems} audio={AudioItems} group={GroupItems} other={OtherItems} effects={EnabledEffects} plugin_items={PluginItems} uncacheable={UncacheableItems} max_items={MaxConcurrentItems} max_videos={MaxConcurrentVideos} video_coverage={VideoCoverage.ToString("F3", CultureInfo.InvariantCulture)}");

    public IEnumerable<(string Name, double Value)> ToNumbers()
    {
        yield return ("project_items", Items);
        yield return ("project_video_items", VideoItems);
        yield return ("project_video_files", VideoFiles);
        yield return ("project_image_items", ImageItems);
        yield return ("project_text_items", TextItems);
        yield return ("project_voice_items", VoiceItems);
        yield return ("project_tachie_items", TachieItems);
        yield return ("project_shape_items", ShapeItems);
        yield return ("project_audio_items", AudioItems);
        yield return ("project_group_items", GroupItems);
        yield return ("project_other_items", OtherItems);
        yield return ("project_effects", EnabledEffects);
        yield return ("project_plugin_items", PluginItems);
        yield return ("project_uncacheable_items", UncacheableItems);
        yield return ("project_max_items", MaxConcurrentItems);
        yield return ("project_max_videos", MaxConcurrentVideos);
        yield return ("project_video_coverage", VideoCoverage);
    }

    private static void AddSpan(SortedDictionary<int, int> deltas, int start, int end)
    {
        deltas[start] = deltas.GetValueOrDefault(start) + 1;
        deltas[end] = deltas.GetValueOrDefault(end) - 1;
    }

    /// <summary>Returns the peak overlap and the number of frames covered by at least one span.</summary>
    private static (int Max, int CoveredFrames) Sweep(SortedDictionary<int, int> deltas)
    {
        int current = 0, max = 0, covered = 0, previous = 0;
        foreach (var (frame, delta) in deltas)
        {
            if (current > 0)
                covered += frame - previous;
            current += delta;
            max = Math.Max(max, current);
            previous = frame;
        }

        return (max, covered);
    }
}
