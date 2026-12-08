using YMM4FastVideoEncoder.Core.Rendering;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4FastVideoEncoder.Tests;

public class RenderSchedulerTests
{
    private sealed class ExternalLaneEffect : VideoEffectBase
    {
        public override string Label => string.Empty;
        public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];
        public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices) => throw new NotImplementedException();
        protected override IEnumerable<IAnimatable> GetAnimatables() => [];
    }

    [Fact]
    public void PluginLane_RoutesOnlyRangesWithEnabledPluginItemsToTheLaneWorker()
    {
        var timeline = new Timeline("メイン", 1920, 1080, 60, 48000, new TimelineVerticalLine());
        var plain = new ImageItem { Frame = 0, Length = 600, Layer = 0 };
        var plugin = new ImageItem { Frame = 130, Length = 100, Layer = 1 };
        plugin.VideoEffects = plugin.VideoEffects.Add(new ExternalLaneEffect { IsEnabled = true });
        var disabled = new ImageItem { Frame = 400, Length = 100, Layer = 2 };
        disabled.VideoEffects = disabled.VideoEffects.Add(new ExternalLaneEffect { IsEnabled = false });
        timeline.TryAddItems([plain, plugin, disabled], 0, 0);
        var scenes = new Scenes(false);
        scenes.AddScene(timeline);

        var (flags, plugins) = RenderScheduler.FindPluginLaneRanges(
            new Scene(timeline, scenes, []),
            [(0, 120), (120, 240), (240, 360), (360, 480), (480, 600)]);

        Assert.Equal(new[] { false, true, false, false, false }, flags);
        Assert.Equal(new[] { typeof(RenderSchedulerTests).Assembly.GetName().Name }, plugins);

        var normalOnly = new PluginLaneDispatcher([false, true, false, true, false]);
        var normalTaken = new List<int>();
        while (normalOnly.TryTake(false, out var index))
            normalTaken.Add(index);
        Assert.Equal(new[] { 0, 2, 4 }, normalTaken);

        var laneFirst = new PluginLaneDispatcher([false, true, false, true, false]);
        var laneTaken = new List<int>();
        while (laneFirst.TryTake(true, out var index))
            laneTaken.Add(index);
        Assert.Equal(new[] { 1, 3, 0, 2, 4 }, laneTaken);
    }

    [Fact]
    public void PluginLane_DetectsExternalPluginsInsideNestedSceneItem()
    {
        var main = new Timeline("メイン", 1920, 1080, 60, 48000, new TimelineVerticalLine());
        var nested = new Timeline("サブ", 1920, 1080, 60, 48000, new TimelineVerticalLine());
        var nestedImage = new ImageItem { Frame = 0, Length = 240, Layer = 0 };
        nestedImage.VideoEffects = nestedImage.VideoEffects.Add(new ExternalLaneEffect { IsEnabled = true });
        nested.TryAddItems([nestedImage], 0, 0);

        var plain = new ImageItem { Frame = 0, Length = 480, Layer = 0 };
        var sceneItem = new SceneItem { Frame = 120, Length = 120, Layer = 1, SceneId = nested.ID };
        var missingSceneItem = new SceneItem { Frame = 360, Length = 120, Layer = 1, SceneId = Guid.NewGuid() };
        main.TryAddItems([plain, sceneItem, missingSceneItem], 0, 0);

        var scenes = new Scenes(false);
        scenes.AddScene(main);
        scenes.AddScene(nested);

        var (flags, plugins) = RenderScheduler.FindPluginLaneRanges(
            new Scene(main, scenes, []),
            [(0, 120), (120, 240), (240, 360), (360, 480)]);

        Assert.Equal(new[] { false, true, false, true }, flags);
        Assert.Contains(typeof(RenderSchedulerTests).Assembly.GetName().Name, plugins);
        Assert.Contains("SceneItem", plugins);
    }

    [Fact]
    public void CreateChunks_CoversRangeContinuouslyAndRespectsVideoBoundaries()
    {
        var chunks = RenderScheduler.CreateChunks(10, 310, 60, [0, 10, 100, 225, 310, 500]);

        Assert.Equal(10, chunks[0].Start);
        Assert.Equal(310, chunks[^1].End);

        for (var i = 0; i < chunks.Count; i++)
        {
            Assert.True(chunks[i].End > chunks[i].Start);
            if (i > 0)
                Assert.Equal(chunks[i - 1].End, chunks[i].Start);

            Assert.False(chunks[i].Start < 100 && chunks[i].End > 100);
            Assert.False(chunks[i].Start < 225 && chunks[i].End > 225);
        }

        Assert.Contains(chunks, c => c.End == 100);
        Assert.Contains(chunks, c => c.End == 225);
    }

    [Fact]
    public void CreateFixedChunks_KeepsLeadingBoundariesStableAndAvoidsSingleFrameChunks()
    {
        var shorter = RenderScheduler.CreateFixedChunks(0, 300, 120, []);
        var longer = RenderScheduler.CreateFixedChunks(0, 350, 120, []);

        Assert.Equal([(0, 120), (120, 240), (240, 300)], shorter);
        Assert.Equal([(0, 120), (120, 240), (240, 350)], longer);

        Assert.Equal([(0, 120), (120, 239), (239, 241)], RenderScheduler.CreateFixedChunks(0, 241, 120, []));
        Assert.Equal([(0, 100), (100, 200), (200, 299)], RenderScheduler.CreateFixedChunks(0, 299, 120, [100, 101, 200, 298]));
    }

    [Fact]
    public void CreateChunkBatches_KeepsVideoSegmentsContiguousAndSplitsLongSegments()
    {
        var chunks = RenderScheduler.CreateFixedChunks(0, 12000, 120, [720, 1800]);
        var batches = RenderScheduler.CreateChunkBatches(chunks, [720, 1800], 4);

        Assert.Equal(0, batches[0].StartChunk);
        Assert.Equal(chunks.Count, batches[^1].EndChunk);
        for (var i = 1; i < batches.Count; i++)
            Assert.Equal(batches[i - 1].EndChunk, batches[i].StartChunk);

        Assert.Equal((0, 6), batches[0]);
        Assert.Equal((6, 15), batches[1]);
        Assert.True(batches.Count > 8);
    }
}
