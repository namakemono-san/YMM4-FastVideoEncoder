using YMM4FastVideoEncoder.Core.Rendering;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4FastVideoEncoder.Tests;

public class StaticFrameDetectorTests
{
    [Fact]
    public void CanSkipFrame_DetectsStaticIntervalsAndBoundaries()
    {
        var timeline = new Timeline("メイン", 1920, 1080, 60, 48000, new TimelineVerticalLine());
        var image = new ImageItem { Frame = 0, Length = 120, Layer = 0 };
        var text = new TextItem { Frame = 30, Length = 60, Layer = 1, Text = "テスト字幕" };
        timeline.TryAddItems([image, text], 0, 0);

        var scenes = new Scenes(false);
        scenes.AddScene(timeline);
        var detector = new StaticFrameDetector(new Scene(timeline, scenes, []));

        Assert.False(detector.CanSkipFrame(0, null));
        Assert.True(detector.CanSkipFrame(1, null));
        Assert.False(detector.CanSkipFrame(30, null));
        Assert.True(detector.CanSkipFrame(31, null));
        Assert.False(detector.CanSkipFrame(90, null));
        Assert.True(detector.CanSkipFrame(91, null));
    }

    [Fact]
    public async Task CanSkipFrame_RejectsAnimatedFadeTypewriterAndVideoItems()
    {
        var timeline = new Timeline("メイン", 1920, 1080, 60, 48000, new TimelineVerticalLine());
        var moving = new ImageItem { Frame = 0, Length = 60, Layer = 0 };
        moving.X.BeginEdit();
        moving.X.AnimationType = AnimationType.直線移動;
        await moving.X.EndEditAsync();
        moving.X.Values[0].Value = 0;
        moving.X.Values[1].Value = 100;
        moving.X.SetAnimationParameters(60, 60);

        var fading = new ImageItem { Frame = 60, Length = 120, Layer = 0, FadeIn = 0.5, FadeOut = 0.5 };
        var typewriter = new TextItem { Frame = 180, Length = 60, Layer = 0, Text = "文字送り", DisplayInterval = 0.1 };
        var video = new VideoItem { Frame = 240, Length = 60, Layer = 0 };
        timeline.TryAddItems([moving, fading, typewriter, video], 0, 0);

        var scenes = new Scenes(false);
        scenes.AddScene(timeline);
        var detector = new StaticFrameDetector(new Scene(timeline, scenes, []));

        Assert.False(detector.CanSkipFrame(10, null));
        Assert.False(detector.CanSkipFrame(65, null));
        Assert.True(detector.CanSkipFrame(120, null));
        Assert.False(detector.CanSkipFrame(160, null));
        Assert.False(detector.CanSkipFrame(185, null));
        Assert.False(detector.CanSkipFrame(245, null));
    }
}
