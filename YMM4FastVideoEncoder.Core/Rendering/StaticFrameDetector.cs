using System.Collections.Concurrent;
using YMM4FastVideoEncoder.Core.Internals;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4FastVideoEncoder.Core.Rendering;

internal sealed class StaticFrameDetector
{
    private readonly int _fps;
    private readonly List<IVideoItem> _visibleVideoItems = [];
    private readonly List<IItem> _visibleFaceItems = [];
    private readonly ConcurrentDictionary<string, bool> _vowelMouthCache = new(StringComparer.OrdinalIgnoreCase);

    public StaticFrameDetector(Scene scene)
    {
        var timeline = scene.Timeline;
        _fps = Math.Max(1, scene.FPS);
        foreach (var item in timeline.Items)
        {
            if (item.IsHidden || !IsLayerVisible(timeline, item.Layer))
                continue;

            if (item is IVideoItem videoItem)
                _visibleVideoItems.Add(videoItem);
            if (item is TachieFaceItem or VoiceItem)
                _visibleFaceItems.Add(item);
        }
    }

    public bool CanSkipFrame(int frame, ITimelineSource? renderedSource)
    {
        if (frame <= 0)
            return false;

        var prevFrame = frame - 1;
        foreach (var faceItem in _visibleFaceItems)
        {
            var prevActive = IsActiveAt(faceItem, prevFrame);
            var currActive = IsActiveAt(faceItem, frame);
            if (prevActive != currActive)
                return false;
            if (currActive && !IsFaceItemStaticBetween(faceItem, prevFrame, frame))
                return false;
        }

        Dictionary<IVideoItem, ISource>? tachieSources = null;
        foreach (var item in _visibleVideoItems)
        {
            var prevActive = IsActiveAt(item, prevFrame);
            var currActive = IsActiveAt(item, frame);
            if (prevActive != currActive)
                return false;
            if (!currActive)
                continue;

            if (!IsStaticItemBetween(item, prevFrame, frame, renderedSource, ref tachieSources))
                return false;
        }

        return true;
    }

    private bool IsStaticItemBetween(
        IVideoItem item,
        int prevFrame,
        int currFrame,
        ITimelineSource? renderedSource,
        ref Dictionary<IVideoItem, ISource>? tachieSources)
    {
        var itemLength = Math.Max(1, item.Length);
        var prevItemFrame = Math.Max(0, prevFrame - item.Frame);
        var currItemFrame = Math.Max(0, currFrame - item.Frame);

        if (!IsItemTypeStaticBetween(item, prevItemFrame, currItemFrame, itemLength, renderedSource, ref tachieSources))
            return false;

        if (!IsFadeStatic(item.FadeIn, item.FadeOut, prevItemFrame, currItemFrame, itemLength, _fps))
            return false;

        if (!IsAnimationEqual(item.X, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Y, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Z, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Opacity, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Zoom, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Rotation, prevItemFrame, currItemFrame, itemLength, _fps))
            return false;

        foreach (var effect in item.VideoEffects)
        {
            if (!effect.IsEnabled)
                continue;
            if (!ItemRenderCache.IsDeterministicEffect(effect))
                return false;
            if (effect is Animatable animatable && !AreAnimatablesEqual(animatable, prevItemFrame, currItemFrame, itemLength, _fps))
                return false;
        }

        return true;
    }

    private bool IsItemTypeStaticBetween(
        IVideoItem item,
        int prevItemFrame,
        int currItemFrame,
        int itemLength,
        ITimelineSource? renderedSource,
        ref Dictionary<IVideoItem, ISource>? tachieSources)
    {
        switch (item)
        {
            case ImageItem:
                return true;

            case TextItem text:
                if (text.DisplayInterval > 0 || text.HideInterval > 0 || HasControlTag(text.Text))
                    return false;
                return IsAnimationEqual(text.FontSize, prevItemFrame, currItemFrame, itemLength, _fps)
                    && IsAnimationEqual(text.LineHeight2, prevItemFrame, currItemFrame, itemLength, _fps)
                    && IsAnimationEqual(text.LetterSpacing2, prevItemFrame, currItemFrame, itemLength, _fps)
                    && IsAnimationEqual(text.MaxWidth, prevItemFrame, currItemFrame, itemLength, _fps);

            case VoiceItem voice:
                return IsVoiceJimakuStaticBetween(voice, voice.Character, prevItemFrame, currItemFrame, itemLength);

            case ShapeItem shape:
                if (shape.ShapeParameter is not GeometryShapeParameterBase geometry)
                    return false;
                if (geometry is Animatable brushAnimatable && !ItemRenderCache.HasOnlyDeterministicBrushes(brushAnimatable))
                    return false;
                if (geometry.ToParameterHashCode(prevItemFrame, itemLength, _fps).ToHashCode()
                    != geometry.ToParameterHashCode(currItemFrame, itemLength, _fps).ToHashCode())
                    return false;
                return geometry is not Animatable shapeAnimatable
                    || AreAnimatablesEqual(shapeAnimatable, prevItemFrame, currItemFrame, itemLength, _fps);

            case TachieItem:
                if (renderedSource is null)
                    return false;
                tachieSources ??= CollectTachieSources(renderedSource);
                return tachieSources.TryGetValue(item, out var tachieSource) && YmmAccessors.IsTachieStatic(tachieSource, _vowelMouthCache);

            default:
                return false;
        }
    }

    private bool IsVoiceJimakuStaticBetween(VoiceItem voice, Character? character, int prevItemFrame, int currItemFrame, int itemLength)
    {
        var useCharacter = voice.JimakuVisibility != JimakuVisibility.Custom;
        if (useCharacter && character is null)
            return false;

        var displayInterval = useCharacter ? character!.DisplayInterval : voice.DisplayInterval;
        var hideInterval = useCharacter ? character!.HideInterval : voice.HideInterval;
        if (displayInterval > 0 || hideInterval > 0 || HasControlTag(voice.Serif))
            return false;

        var fontSize = useCharacter ? character!.FontSize : voice.FontSize;
        var lineHeight = useCharacter ? character!.LineHeight2 : voice.LineHeight2;
        var letterSpacing = useCharacter ? character!.LetterSpacing2 : voice.LetterSpacing2;
        var maxWidth = useCharacter ? character!.MaxWidth : voice.MaxWidth;
        return IsAnimationEqual(fontSize, prevItemFrame, currItemFrame, itemLength, _fps)
            && IsAnimationEqual(lineHeight, prevItemFrame, currItemFrame, itemLength, _fps)
            && IsAnimationEqual(letterSpacing, prevItemFrame, currItemFrame, itemLength, _fps)
            && IsAnimationEqual(maxWidth, prevItemFrame, currItemFrame, itemLength, _fps);
    }

    private bool IsFaceItemStaticBetween(IItem faceItem, int prevFrame, int currFrame)
    {
        var itemLength = Math.Max(1, faceItem.Length);
        var prevItemFrame = Math.Max(0, prevFrame - faceItem.Frame);
        var currItemFrame = Math.Max(0, currFrame - faceItem.Frame);

        IEnumerable<IVideoEffect> faceEffects;
        Animatable? faceParam;
        switch (faceItem)
        {
            case TachieFaceItem face:
                faceEffects = face.TachieFaceEffects;
                faceParam = face.TachieFaceParameter as Animatable;
                break;
            case VoiceItem voice:
                faceEffects = voice.TachieFaceEffects;
                faceParam = voice.TachieFaceParameter as Animatable;
                break;
            default:
                return false;
        }

        if (faceParam is not null && !AreAnimatablesEqual(faceParam, prevItemFrame, currItemFrame, itemLength, _fps))
            return false;

        foreach (var effect in faceEffects)
        {
            if (!effect.IsEnabled)
                continue;
            if (!ItemRenderCache.IsDeterministicEffect(effect))
                return false;
            if (effect is Animatable animatable && !AreAnimatablesEqual(animatable, prevItemFrame, currItemFrame, itemLength, _fps))
                return false;
        }

        return true;
    }

    private static Dictionary<IVideoItem, ISource> CollectTachieSources(ITimelineSource renderedSource)
    {
        var map = new Dictionary<IVideoItem, ISource>(ReferenceEqualityComparer.Instance);
        foreach (var entry in YmmAccessors.EnumerateTimelineResources(renderedSource))
        {
            if (entry.Item is TachieItem)
                map[entry.Item] = entry.Source;
        }

        return map;
    }

    private static bool IsActiveAt(IItem item, int frame)
        => frame >= item.Frame && frame < item.Frame + Math.Max(1, item.Length);

    private static bool IsLayerVisible(Timeline timeline, int layer)
        => layer < 0 || timeline.LayerSettings.IsVisibles[layer];

    private static bool HasControlTag(string? text)
        => !string.IsNullOrEmpty(text) && text.Contains('<');

    private static bool IsFadeStatic(double fadeIn, double fadeOut, int prevFrame, int currFrame, int itemLength, int fps)
    {
        if (fadeIn > 0)
        {
            var prevSec = (double)prevFrame / fps;
            if (prevSec < fadeIn)
                return false;
        }

        if (fadeOut <= 0)
            return true;

        var remainingSec = (double)(itemLength - currFrame) / fps;
        return remainingSec > fadeOut;
    }

    private static bool AreAnimatablesEqual(Animatable animatable, int prevFrame, int currFrame, int itemLength, int fps)
    {
        foreach (var child in YmmAccessors.GetAnimatables(animatable))
        {
            switch (child)
            {
                case Animation animation:
                    if (!IsAnimationEqual(animation, prevFrame, currFrame, itemLength, fps))
                        return false;
                    break;
                case Animatable nested:
                    if (!AreAnimatablesEqual(nested, prevFrame, currFrame, itemLength, fps))
                        return false;
                    break;
            }
        }

        return true;
    }

    private static bool IsAnimationEqual(Animation animation, int prevFrame, int currFrame, int itemLength, int fps)
        => animation.AnimationType == AnimationType.なし
            || BitConverter.DoubleToInt64Bits(animation.GetValue(prevFrame, itemLength, fps))
                == BitConverter.DoubleToInt64Bits(animation.GetValue(currFrame, itemLength, fps));
}
