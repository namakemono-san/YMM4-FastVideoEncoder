using YMM4FastVideoEncoder.Core.Rendering;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4FastVideoEncoder.Tests;

public class ItemRenderCacheTests
{
    private sealed class DummySource : ISource
    {
        public IReadOnlyList<ISourceOutput> Outputs => [];
        public IEnumerable<VideoController> Controllers => [];
        public void Update(TimelineItemSourceDescription desc) { }
        public void Dispose() { }
    }

    private sealed class ExternalVideoEffect : VideoEffectBase
    {
        public override string Label => string.Empty;
        public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];
        public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices) => throw new NotImplementedException();
        protected override IEnumerable<IAnimatable> GetAnimatables() => [];
    }

    [Fact]
    public void IsCacheableItem_ExcludesVideoClippingZOrderParentExternalEffectsAndTimedText()
    {
        var source = new DummySource();

        var plainImage = new ImageItem();
        Assert.True(ItemRenderCache.IsCacheableItem(plainImage, source, 0));
        Assert.False(ItemRenderCache.IsCacheableItem(plainImage, source, 1));

        plainImage.IsClippingWithObjectAbove = true;
        Assert.False(ItemRenderCache.IsCacheableItem(plainImage, source, 0));

        var zOrdered = new ImageItem { IsZOrderEnabled = true };
        Assert.False(ItemRenderCache.IsCacheableItem(zOrdered, source, 0));

        Assert.False(ItemRenderCache.IsCacheableItem(new VideoItem(), source, 0));

        var withExternal = new ImageItem();
        withExternal.VideoEffects = withExternal.VideoEffects.Add(new ExternalVideoEffect { IsEnabled = true });
        Assert.False(ItemRenderCache.IsCacheableItem(withExternal, source, 0));

        var withDisabledExternal = new ImageItem();
        withDisabledExternal.VideoEffects = withDisabledExternal.VideoEffects.Add(new ExternalVideoEffect { IsEnabled = false });
        Assert.True(ItemRenderCache.IsCacheableItem(withDisabledExternal, source, 0));

        Assert.True(ItemRenderCache.IsCacheableItem(new TextItem { Text = "字幕" }, source, 0));
        Assert.False(ItemRenderCache.IsCacheableItem(new TextItem { Text = "文字送り", DisplayInterval = 0.1 }, source, 0));
        Assert.False(ItemRenderCache.IsCacheableItem(new TextItem { Text = "<c#FF0000>タグ" }, source, 0));
        Assert.True(ItemRenderCache.IsCacheableItem(new VoiceItem { Serif = "字幕", JimakuVisibility = JimakuVisibility.Visible, Character = new Character() }, source, 0));
        Assert.False(ItemRenderCache.IsCacheableItem(new VoiceItem { Serif = "字幕", JimakuVisibility = JimakuVisibility.Visible, Character = new Character { DisplayInterval = 0.1 } }, source, 0));
    }
}
