using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using YMM4FastVideoEncoder.Core.Internals;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project.Items;

namespace YMM4FastVideoEncoder.Core.Rendering;

internal sealed class ItemRenderCache : IDisposable
{
    private const long MaxWorkerCacheBytes = 64L * 1024 * 1024;
    private const int MaxBitmapDimension = 4096;

    private static readonly HashSet<string> DeterministicStandardEffects = new(StringComparer.Ordinal)
    {
        "YukkuriMovieMaker.Project.Effects.ArcBendEffect",
        "YukkuriMovieMaker.Project.Effects.BorderBlurEffect",
        "YukkuriMovieMaker.Project.Effects.CenterPointEffect",
        "YukkuriMovieMaker.Project.Effects.ChromaKeyEffect",
        "YukkuriMovieMaker.Project.Effects.ChromaKeyEffect2",
        "YukkuriMovieMaker.Project.Effects.ChromaticAberrationEffect",
        "YukkuriMovieMaker.Project.Effects.CircularDuplicatorEffect",
        "YukkuriMovieMaker.Project.Effects.CopyAndReverseEffect",
        "YukkuriMovieMaker.Project.Effects.CropByAngleEffect",
        "YukkuriMovieMaker.Project.Effects.CropEffect",
        "YukkuriMovieMaker.Project.Effects.DiffusionLightEffect",
        "YukkuriMovieMaker.Project.Effects.DirectionalBlurEffect",
        "YukkuriMovieMaker.Project.Effects.DrawPositionEffect",
        "YukkuriMovieMaker.Project.Effects.ExposureEffect",
        "YukkuriMovieMaker.Project.Effects.FillBackgroundEffect",
        "YukkuriMovieMaker.Project.Effects.FillForegroundEffect",
        "YukkuriMovieMaker.Project.Effects.FrameLineEffect",
        "YukkuriMovieMaker.Project.Effects.GammaCorrectionEffect",
        "YukkuriMovieMaker.Project.Effects.GaussianBlurEffect",
        "YukkuriMovieMaker.Project.Effects.GradientEffect",
        "YukkuriMovieMaker.Project.Effects.HalfToneBorderBlurEffect",
        "YukkuriMovieMaker.Project.Effects.HalfToneEffect",
        "YukkuriMovieMaker.Project.Effects.HalfToneOutlineEffect",
        "YukkuriMovieMaker.Project.Effects.HalfToneShadowEffect",
        "YukkuriMovieMaker.Project.Effects.HightlightsAndShadowsEffect",
        "YukkuriMovieMaker.Project.Effects.InnerHalfToneShadowEffect",
        "YukkuriMovieMaker.Project.Effects.InnerShadowEffect",
        "YukkuriMovieMaker.Project.Effects.InvertEffect",
        "YukkuriMovieMaker.Project.Effects.LinearTransferEffect",
        "YukkuriMovieMaker.Project.Effects.MarginEffect",
        "YukkuriMovieMaker.Project.Effects.MonocolorizationEffect",
        "YukkuriMovieMaker.Project.Effects.MorphologyEffect",
        "YukkuriMovieMaker.Project.Effects.MosaicEffect",
        "YukkuriMovieMaker.Project.Effects.NoiseReductionEffect",
        "YukkuriMovieMaker.Project.Effects.OpacityEffect",
        "YukkuriMovieMaker.Project.Effects.OutlineEffect",
        "YukkuriMovieMaker.Project.Effects.PolarDrawPositionEffect",
        "YukkuriMovieMaker.Project.Effects.PolarTransformEffect",
        "YukkuriMovieMaker.Project.Effects.PosterizeEffect",
        "YukkuriMovieMaker.Project.Effects.RadialBlurEffect",
        "YukkuriMovieMaker.Project.Effects.RadialLightEffect",
        "YukkuriMovieMaker.Project.Effects.RotateEffect",
        "YukkuriMovieMaker.Project.Effects.RoundCornerEffect",
        "YukkuriMovieMaker.Project.Effects.SepiaEffect",
        "YukkuriMovieMaker.Project.Effects.ShadowEffect",
        "YukkuriMovieMaker.Project.Effects.SharpenEffect",
        "YukkuriMovieMaker.Project.Effects.SkewEffect",
        "YukkuriMovieMaker.Project.Effects.TilingEffect",
        "YukkuriMovieMaker.Project.Effects.TintEffect",
        "YukkuriMovieMaker.Project.Effects.XYToPolarTransformEffect",
        "YukkuriMovieMaker.Project.Effects.ZoomEffect",
    };

    private readonly Dictionary<ISourceOutput, CachingDrawingEffect> wrappers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ISourceOutput> activeOutputs = new(ReferenceEqualityComparer.Instance);
    private readonly long maxSingleBitmapBytes;
    private long cachedBytes;
    private long hits;
    private long bakes;
    private bool disabled;
    private bool disposed;

    public long Hits => Volatile.Read(ref hits);

    public long Bakes => Volatile.Read(ref bakes);

    public ItemRenderCache(int frameWidth, int frameHeight)
    {
        maxSingleBitmapBytes = Math.Min(16L * 1024 * 1024, (long)frameWidth * frameHeight * 4L * 3L / 2L);
    }

    public void Attach(ITimelineSource timelineSource)
    {
        if (disabled || disposed)
            return;

        try
        {
            activeOutputs.Clear();
            foreach (var entry in YmmAccessors.EnumerateTimelineResources(timelineSource))
            {
                if (!IsCacheableItem(entry.Item, entry.Source, entry.ParentEffectCount))
                    continue;

                var outputs = entry.Source.Outputs;
                for (var i = 0; i < outputs.Count; i++)
                {
                    var output = outputs[i];
                    if (output is null)
                        continue;

                    activeOutputs.Add(output);
                    if (output.DrawingEffect is CachingDrawingEffect)
                        continue;
                    if (output.DrawingEffect is not DrawingEffect)
                        continue;

                    var wrapper = new CachingDrawingEffect(this, entry.Devices, entry.Item, entry.Source);
                    if (YmmAccessors.TryReplaceSourceOutputDrawingEffect(output, wrapper))
                        wrappers[output] = wrapper;
                    else
                        wrapper.Dispose();
                }
            }

            if (wrappers.Count > activeOutputs.Count)
                PruneInactiveWrappers();
        }
        catch (Exception ex)
        {
            disabled = true;
            Log.Default.Write($"[YMM4 Fast Video Encoder] 項目単位キャッシュを無効化して描画を続行します: {ex.Message}");
        }
    }

    public static bool IsDeterministicEffect(IVideoEffect effect)
        => effect.GetType().FullName is { } fullName && DeterministicStandardEffects.Contains(fullName);

    public static bool IsCacheableItem(IVideoItem item, ISource source, int parentEffectCount)
    {
        if (parentEffectCount > 0 || item.IsClippingWithObjectAbove || item.IsZOrderEnabled)
            return false;

        var supported = item switch
        {
            ImageItem => true,
            TextItem => true,
            VoiceItem => true,
            ShapeItem shape => shape.ShapeParameter is GeometryShapeParameterBase,
            TachieItem => YmmAccessors.TryGetTachieStateHash(source, out _),
            _ => false,
        };
        if (!supported)
            return false;

        foreach (var effect in item.VideoEffects)
        {
            if (!effect.IsEnabled)
                continue;
            if (!IsDeterministicEffect(effect))
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        foreach (var wrapper in wrappers.Values)
            wrapper.ReleaseCache();

        wrappers.Clear();
        activeOutputs.Clear();
        cachedBytes = 0;
    }

    private void PruneInactiveWrappers()
    {
        List<ISourceOutput>? stale = null;
        foreach (var key in wrappers.Keys)
        {
            if (activeOutputs.Contains(key))
                continue;

            stale ??= [];
            stale.Add(key);
        }

        if (stale is null)
            return;

        foreach (var key in stale)
        {
            if (wrappers.Remove(key, out var wrapper))
                wrapper.ReleaseCache();
        }
    }

    private bool TryReserveBytes(long bytes)
    {
        if (bytes <= 0 || bytes > maxSingleBitmapBytes)
            return false;

        while (true)
        {
            var current = Volatile.Read(ref cachedBytes);
            if (current + bytes > MaxWorkerCacheBytes)
                return false;
            if (Interlocked.CompareExchange(ref cachedBytes, current + bytes, current) == current)
                return true;
        }
    }

    private void ReleaseBytes(long bytes)
    {
        if (bytes > 0)
            Interlocked.Add(ref cachedBytes, -bytes);
    }

    private void RecordHit() => Interlocked.Increment(ref hits);

    private void RecordBake() => Interlocked.Increment(ref bakes);

    private sealed class CachingDrawingEffect : DrawingEffect
    {
        private readonly ItemRenderCache owner;
        private readonly IGraphicsDevicesAndContext devices;
        private readonly IVideoItem item;
        private readonly ISource source;
        private readonly ID2D1Image? baseOutput;
        private ID2D1Bitmap1? bakedBitmap;
        private ID2D1CommandList? cachedCommandList;
        private long bakedBytes;
        private long previousHash;
        private long cachedHash;
        private bool hasPreviousHash;
        private bool hasCachedBitmap;

        public CachingDrawingEffect(ItemRenderCache owner, IGraphicsDevicesAndContext devices, IVideoItem item, ISource source)
            : base(devices)
        {
            this.owner = owner;
            this.devices = devices;
            this.item = item;
            this.source = source;
            baseOutput = effectOutput;
        }

        public override DrawDescription Update(EffectDescription effectDescription)
        {
            if (!TryComputeStateHash(effectDescription, out var stateHash))
            {
                InvalidateCache();
                hasPreviousHash = false;
                effectOutput = baseOutput;
                return base.Update(effectDescription);
            }

            if (hasCachedBitmap && stateHash == cachedHash && cachedCommandList is not null)
            {
                effectOutput = cachedCommandList;
                owner.RecordHit();
                return effectDescription.DrawDescription;
            }

            effectOutput = baseOutput;
            var result = base.Update(effectDescription);
            if (IsEmptyDraw(effectDescription.DrawDescription))
            {
                InvalidateCache();
                previousHash = stateHash;
                hasPreviousHash = true;
                return result;
            }

            if (hasPreviousHash && stateHash == previousHash && baseOutput is not null && TryBake(baseOutput, stateHash))
            {
                effectOutput = cachedCommandList;
                owner.RecordBake();
                return result;
            }

            InvalidateCache();
            previousHash = stateHash;
            hasPreviousHash = true;
            return result;
        }

        public void ReleaseCache()
        {
            InvalidateCache();
            effectOutput = baseOutput;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                InvalidateCache();
                effectOutput = baseOutput;
            }

            base.Dispose(disposing);
        }

        private bool TryComputeStateHash(EffectDescription desc, out long hashValue)
        {
            hashValue = 0;
            if (input is null)
                return false;

            var hash = new HashCode();
            if (item is TachieItem)
            {
                if (!YmmAccessors.TryGetTachieStateHash(source, out var tachieHash))
                    return false;
                hash.Add(tachieHash);
            }
            else
            {
                hash.Add(input.NativePointer);
            }

            var d = desc.DrawDescription;
            hash.Add(d.Draw);
            hash.Add(d.CenterPoint);
            hash.Add(d.Zoom);
            hash.Add(d.Rotation);
            hash.Add(d.Camera);
            hash.Add(d.ZoomInterpolationMode);
            hash.Add(d.Opacity);
            hash.Add(d.Invert);

            var frame = desc.ItemPosition.Frame;
            var length = Math.Max(1, desc.ItemDuration.Frame);
            var fps = Math.Max(1, desc.FPS);

            if (item is ShapeItem { ShapeParameter: GeometryShapeParameterBase shapeParam })
                hash.Add(shapeParam.ToParameterHashCode(frame, length, fps).ToHashCode());

            foreach (var effect in item.VideoEffects)
            {
                if (!effect.IsEnabled)
                    continue;
                if (!IsDeterministicEffect(effect))
                    return false;

                hash.Add(effect.GetType().TypeHandle);
                if (effect is Animatable animatable)
                    AddAnimatableValues(ref hash, animatable, frame, length, fps);
            }

            hashValue = ((long)hash.ToHashCode() << 32) ^ (uint)HashCode.Combine(
                d.Draw.X, d.Draw.Y, d.Zoom.X, d.Zoom.Y, d.Rotation.Z, d.Opacity, desc.InputIndex, desc.InputCount);
            return true;
        }

        private static void AddAnimatableValues(ref HashCode hash, Animatable animatable, int frame, int length, int fps)
        {
            foreach (var child in YmmAccessors.GetAnimatables(animatable))
            {
                switch (child)
                {
                    case Animation animation:
                        hash.Add(animation.GetValue(frame, length, fps));
                        break;
                    case Animatable nested:
                        AddAnimatableValues(ref hash, nested, frame, length, fps);
                        break;
                }
            }
        }

        private bool TryBake(ID2D1Image sourceImage, long stateHash)
        {
            var dc = devices.DeviceContext;
            var bounds = dc.GetImageLocalBounds(sourceImage);
            if (!float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Top)
                || !float.IsFinite(bounds.Right) || !float.IsFinite(bounds.Bottom))
                return false;

            var left = (int)MathF.Floor(bounds.Left);
            var top = (int)MathF.Floor(bounds.Top);
            var right = (int)MathF.Ceiling(bounds.Right);
            var bottom = (int)MathF.Ceiling(bounds.Bottom);
            var width = right - left;
            var height = bottom - top;
            if (width <= 0 || height <= 0 || width > MaxBitmapDimension || height > MaxBitmapDimension)
                return false;

            var bytes = (long)width * height * 4L;
            InvalidateCache();
            if (!owner.TryReserveBytes(bytes))
                return false;

            ID2D1Bitmap1? bitmap = null;
            ID2D1CommandList? commandList = null;
            try
            {
                bitmap = dc.CreateNotInitializedBitmap(width, height, BitmapOptions.Target);
                dc.Target = bitmap;
                dc.BeginDraw();
                try
                {
                    dc.Clear(new Color4(0, 0, 0, 0));
                    dc.DrawImage(sourceImage, new Vector2(-left, -top));
                }
                finally
                {
                    dc.EndDraw().CheckError();
                    dc.Target = null;
                }

                commandList = dc.CreateCommandList();
                dc.Target = commandList;
                dc.BeginDraw();
                try
                {
                    dc.DrawImage(bitmap, new Vector2(left, top));
                }
                finally
                {
                    dc.EndDraw().CheckError();
                    dc.Target = null;
                }

                commandList.Close();
                bakedBitmap = bitmap;
                cachedCommandList = commandList;
                bakedBytes = bytes;
                cachedHash = stateHash;
                hasCachedBitmap = true;
                return true;
            }
            catch
            {
                commandList?.Dispose();
                bitmap?.Dispose();
                owner.ReleaseBytes(bytes);
                return false;
            }
        }

        private void InvalidateCache()
        {
            if (cachedCommandList is not null)
            {
                cachedCommandList.Dispose();
                cachedCommandList = null;
            }

            if (bakedBitmap is not null)
            {
                bakedBitmap.Dispose();
                bakedBitmap = null;
            }

            if (bakedBytes > 0)
            {
                owner.ReleaseBytes(bakedBytes);
                bakedBytes = 0;
            }

            hasCachedBitmap = false;
        }

        private static bool IsEmptyDraw(DrawDescription d)
            => d.Zoom.X == 0f || d.Zoom.Y == 0f || d.Opacity == 0.0;
    }
}
