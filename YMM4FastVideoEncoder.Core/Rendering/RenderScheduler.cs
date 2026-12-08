using System.Numerics;
using System.Reflection;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4FastVideoEncoder.Core.Internals;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Brush;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4FastVideoEncoder.Core.Rendering;

internal static class RenderScheduler
{
    internal sealed record Plan(
        int Start,
        int End,
        int Workers,
        int WindowSize,
        bool UseGpuRing,
        IReadOnlyList<(int Start, int End)> Chunks,
        int[] VideoBoundaries,
        ulong AvailableVramBytes,
        string? SequentialReason = null);

    private const int MinParallelFrames = 30;
    private const int MinGpuSlotsPerWorker = 4;
    private const int MaxGpuRingSlots = 48;
    private const int GpuSaturatedEffectThreshold = 24;

    public static bool HasEvenDimensions(VideoInfo videoInfo)
        => videoInfo is { Width: > 0, Height: > 0 } && (videoInfo.Width & 1) == 0 && (videoInfo.Height & 1) == 0;

    public static Plan CreatePlan(Scene scene, int start, int end, bool supportsBitmapWriter)
    {
        var frameCount = end - start;
        if (frameCount < MinParallelFrames)
            return new Plan(start, end, 1, 1, false, [(start, end)], [], 0, "short_range");
        if (!HasEvenDimensions(scene.Timeline.VideoInfo))
            return new Plan(start, end, 1, 1, false, [(start, end)], [], 0, "odd_dimensions");

        var (hasVideoItems, videoBoundaries, maxConcurrentEffects) = AnalyzeTimeline(scene.Timeline, start, end);
        if (maxConcurrentEffects >= GpuSaturatedEffectThreshold)
            return new Plan(start, end, 1, 1, false, [(start, end)], videoBoundaries, 0, "gpu_saturated_effects");
        if (hasVideoItems && maxConcurrentEffects < 4)
            return new Plan(start, end, 1, 1, false, [(start, end)], videoBoundaries, 0, "video_light_effects");

        var cpuLimit = Math.Min(4, Math.Min(frameCount, Math.Max(1, Environment.ProcessorCount / 2)));
        if (cpuLimit < 2)
            return new Plan(start, end, 1, 1, false, [(start, end)], videoBoundaries, 0, "cpu_cores");

        var availableVram = QueryAvailableVramBytes();
        var frameBytes = (ulong)scene.Width * (ulong)scene.Height * 4UL;
        var workerReserveBytes = Math.Max(128UL * 1024 * 1024, frameBytes * 8UL);
        var vramWorkers = availableVram > workerReserveBytes
            ? (int)Math.Clamp(availableVram / 2UL / workerReserveBytes, 1UL, (ulong)cpuLimit)
            : 1;
        if (vramWorkers < 2)
            return new Plan(start, end, 1, 1, false, [(start, end)], videoBoundaries, availableVram, "vram");

        var gpuRingBudget = availableVram / 5UL;
        var maxGpuWindow = supportsBitmapWriter && frameBytes > 0
            ? (int)Math.Min(MaxGpuRingSlots, gpuRingBudget / frameBytes)
            : 0;

        var workers = vramWorkers;
        bool useGpuRing;
        int windowSize;
        int chunkFrames;

        if (hasVideoItems)
        {
            var preferredChunk = Math.Clamp(scene.FPS, 30, 120);
            if (supportsBitmapWriter && maxGpuWindow >= workers * 16)
            {
                useGpuRing = true;
                windowSize = Math.Min(frameCount, maxGpuWindow);
                chunkFrames = Math.Max(16, windowSize / workers);
            }
            else
            {
                useGpuRing = false;
                chunkFrames = Math.Min(preferredChunk, Math.Max(16, frameCount / workers));
                windowSize = Math.Min(frameCount, Math.Max(workers * chunkFrames, workers * 16));
            }
        }
        else
        {
            var maxChunk = Math.Max(8, scene.FPS / 6);
            if (supportsBitmapWriter && maxGpuWindow >= workers * MinGpuSlotsPerWorker)
            {
                useGpuRing = true;
                var targetWindow = Math.Min(maxGpuWindow, workers * maxChunk);
                windowSize = Math.Min(frameCount, Math.Max(workers * MinGpuSlotsPerWorker, targetWindow));
                chunkFrames = Math.Clamp(windowSize / workers, MinGpuSlotsPerWorker, maxChunk);
            }
            else
            {
                useGpuRing = false;
                chunkFrames = Math.Clamp(frameCount / (workers * 4), 8, maxChunk);
                windowSize = Math.Min(frameCount, Math.Max(workers * chunkFrames, workers * 16));
            }
        }

        var chunks = CreateChunks(start, end, chunkFrames, videoBoundaries);
        workers = Math.Min(workers, chunks.Count);
        return workers < 2
            ? new Plan(start, end, 1, 1, false, [(start, end)], videoBoundaries, availableVram, "few_chunks")
            : new Plan(start, end, workers, windowSize, useGpuRing, chunks, videoBoundaries, availableVram);
    }

    internal readonly record struct MultiSessionPlan(int SessionCount, List<(int Start, int End)> Chunks, string? SkipReason);

    public static MultiSessionPlan CreateMultiSessionD3D12Plan(Scene scene, Plan plan, bool allowSingleSessionChunking = false)
    {
        var frameCount = plan.End - plan.Start;
        if (frameCount <= 0)
            return new(1, [], "empty_range");

        var maxGop = Math.Clamp(scene.FPS * 2, 30, 120);
        if (plan.Workers < 2 || frameCount < 120)
        {
            var reason = plan.Workers < 2 ? plan.SequentialReason ?? "single_worker" : "short_range";
            return SingleSession(allowSingleSessionChunking && frameCount >= MinParallelFrames
                ? CreateFixedChunks(plan.Start, plan.End, maxGop, plan.VideoBoundaries)
                : null, reason);
        }

        const ulong bytesPerSession = 160UL * 1024 * 1024;
        var maxSessions = frameCount >= 1200 ? 4UL : 2UL;
        var vramSessions = plan.AvailableVramBytes > bytesPerSession * 2
            ? (int)Math.Clamp(plan.AvailableVramBytes / 3UL / bytesPerSession, 1UL, maxSessions)
            : 1;
        var sessionCount = Math.Min(plan.Workers, vramSessions);
        if (sessionCount < 2)
        {
            return SingleSession(allowSingleSessionChunking
                ? CreateFixedChunks(plan.Start, plan.End, maxGop, plan.VideoBoundaries)
                : null, "vram");
        }

        var chunkFrames = frameCount >= sessionCount * maxGop
            ? maxGop
            : Math.Clamp(frameCount / (sessionCount * 2), 30, maxGop);
        var chunks = CreateFixedChunks(plan.Start, plan.End, chunkFrames, plan.VideoBoundaries);
        sessionCount = Math.Min(sessionCount, chunks.Count);
        if (sessionCount >= 2)
            return new(sessionCount, chunks, null);

        return SingleSession(allowSingleSessionChunking ? chunks : null, "few_chunks");

        MultiSessionPlan SingleSession(List<(int Start, int End)>? chunked, string reason)
            => new(1, chunked ?? [(plan.Start, plan.End)], reason);
    }

    private const int MinFixedChunkFrames = 2;

    public static List<(int Start, int End)> CreateFixedChunks(int start, int end, int chunkFrames, IReadOnlyList<int> boundaries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkFrames);

        var segments = new List<(int Start, int End)>();
        var cursor = start;
        foreach (var boundary in boundaries)
        {
            if (boundary - cursor < MinFixedChunkFrames || end - boundary < MinFixedChunkFrames)
                continue;

            segments.Add((cursor, boundary));
            cursor = boundary;
        }

        if (cursor < end)
            segments.Add((cursor, end));

        var chunks = new List<(int Start, int End)>();
        foreach (var (segStart, segEnd) in segments)
        {
            var firstChunk = chunks.Count;
            for (var from = segStart; from < segEnd; from += chunkFrames)
            {
                var to = Math.Min(segEnd, from + chunkFrames);
                chunks.Add((from, to));
            }

            var last = chunks.Count - 1;
            if (last > firstChunk && chunks[last].End - chunks[last].Start < MinFixedChunkFrames && chunkFrames > MinFixedChunkFrames)
            {
                var shift = MinFixedChunkFrames - (chunks[last].End - chunks[last].Start);
                chunks[last - 1] = (chunks[last - 1].Start, chunks[last - 1].End - shift);
                chunks[last] = (chunks[last].Start - shift, chunks[last].End);
            }
        }

        return chunks;
    }

    public static List<(int StartChunk, int EndChunk)> CreateChunkBatches(
        IReadOnlyList<(int Start, int End)> chunks,
        IReadOnlyList<int> videoBoundaries,
        int workerCount)
    {
        if (chunks.Count == 0)
            return [];

        if (workerCount <= 1 || chunks.Count <= workerCount)
        {
            var single = new List<(int StartChunk, int EndChunk)>(chunks.Count);
            for (var i = 0; i < chunks.Count; i++)
                single.Add((i, i + 1));
            return single;
        }

        var boundarySet = videoBoundaries.Count > 0 ? new HashSet<int>(videoBoundaries) : null;
        var maxBatchChunks = Math.Clamp(chunks.Count / Math.Max(2, workerCount * 2), 4, 12);
        var batches = new List<(int StartChunk, int EndChunk)>();
        var segStart = 0;
        for (var i = 1; i <= chunks.Count; i++)
        {
            var isSegmentEnd = i == chunks.Count
                || chunks[i].Start != chunks[i - 1].End
                || (boundarySet is not null && boundarySet.Contains(chunks[i].Start));
            if (!isSegmentEnd)
                continue;

            var segLen = i - segStart;
            if (segLen <= maxBatchChunks)
            {
                batches.Add((segStart, i));
            }
            else
            {
                var subCount = (segLen + maxBatchChunks - 1) / maxBatchChunks;
                var baseSize = segLen / subCount;
                var rem = segLen % subCount;
                var cursor = segStart;
                for (var s = 0; s < subCount; s++)
                {
                    var len = baseSize + (s < rem ? 1 : 0);
                    batches.Add((cursor, cursor + len));
                    cursor += len;
                }
            }

            segStart = i;
        }

        return batches;
    }

    public static List<(int Start, int End)> CreateChunks(int start, int end, int chunkFrames, IReadOnlyList<int> boundaries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkFrames);

        var segments = new List<(int Start, int End)>();
        var cursor = start;
        foreach (var boundary in boundaries)
        {
            if (boundary <= cursor || boundary >= end)
                continue;

            segments.Add((cursor, boundary));
            cursor = boundary;
        }

        if (cursor < end)
            segments.Add((cursor, end));

        var chunks = new List<(int Start, int End)>();
        foreach (var (segStart, segEnd) in segments)
        {
            var length = segEnd - segStart;
            var count = Math.Max(1, (length + chunkFrames - 1) / chunkFrames);
            var baseSize = length / count;
            var remainder = length % count;
            var from = segStart;
            for (var i = 0; i < count; i++)
            {
                var size = baseSize + (i < remainder ? 1 : 0);
                chunks.Add((from, from + size));
                from += size;
            }
        }

        return chunks;
    }

    public static void Draw(ID2D1DeviceContext device, ID2D1Bitmap1 target, ITimelineSource source, Vector2 origin)
    {
        device.Target = target;
        try
        {
            device.BeginDraw();
            try
            {
                device.Clear(new Color4(0, 0, 0, 0));
                device.DrawImage(source.Output, origin);
            }
            finally
            {
                device.EndDraw().CheckError();
            }
        }
        finally
        {
            device.Target = null;
        }
    }

    private static ulong QueryAvailableVramBytes()
    {
        using var devices = new GraphicsDevices();
        using var adapter = devices.DXGI.Adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
        if (adapter is null)
            return 0;

        var memory = adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
        return memory.Budget > memory.CurrentUsage ? memory.Budget - memory.CurrentUsage : 0;
    }

    private static (bool HasVideoItems, int[] VideoBoundaries, int MaxConcurrentEffects) AnalyzeTimeline(Timeline timeline, int start, int end)
    {
        var hasVideo = false;
        var boundaries = new SortedSet<int>();
        var effectDeltas = new SortedDictionary<int, int>();

        foreach (var item in timeline.Items)
        {
            if (item.IsHidden || (item.Layer >= 0 && !timeline.LayerSettings.IsVisibles[item.Layer]))
                continue;

            var itemStart = Math.Max(start, item.Frame);
            var itemEnd = Math.Min(end, item.Frame + Math.Max(1, item.Length));
            if (itemEnd <= itemStart)
                continue;

            if (item is not IVideoItem videoItem)
                continue;

            var effectCount = videoItem.VideoEffects.Count(x => x.IsEnabled);
            if (effectCount > 0)
            {
                effectDeltas[itemStart] = effectDeltas.GetValueOrDefault(itemStart) + effectCount;
                effectDeltas[itemEnd] = effectDeltas.GetValueOrDefault(itemEnd) - effectCount;
            }

            if (videoItem is not VideoItem)
                continue;

            hasVideo = true;
            if (itemStart > start && itemStart < end)
                boundaries.Add(itemStart);
            if (itemEnd > start && itemEnd < end)
                boundaries.Add(itemEnd);
        }

        var current = 0;
        var maxConcurrent = 0;
        foreach (var delta in effectDeltas.Values)
        {
            current += delta;
            if (current > maxConcurrent)
                maxConcurrent = current;
        }

        return (hasVideo, [.. boundaries], maxConcurrent);
    }

    public static (bool[] LaneFlags, string[] LanePlugins) FindPluginLaneRanges(Scene scene, IReadOnlyList<(int Start, int End)> ranges)
    {
        var flags = new bool[ranges.Count];
        var lanePlugins = new SortedSet<string>(StringComparer.Ordinal);
        var timeline = scene.Timeline;
        foreach (var item in timeline.Items)
        {
            if (item.IsHidden || (item.Layer >= 0 && !timeline.LayerSettings.IsVisibles[item.Layer]))
                continue;

            var external = new HashSet<string>(StringComparer.Ordinal);
            CollectExternalAssemblies(item, scene.Scenes, external, visitedScenes: null);
            external.RemoveWhere(ParallelSafePluginAssemblies.Contains);
            if (external.Count == 0)
                continue;

            var itemStart = item.Frame;
            var itemEnd = item.Frame + Math.Max(1, item.Length);
            var overlaps = false;
            for (var i = 0; i < ranges.Count; i++)
            {
                if (itemEnd <= ranges[i].Start || itemStart >= ranges[i].End)
                    continue;

                flags[i] = true;
                overlaps = true;
            }

            if (overlaps)
                lanePlugins.UnionWith(external);
        }

        return (flags, [.. lanePlugins]);
    }

    internal static bool CollectExternalPlugins(IItem item, ISet<string> names, Scenes? scenes = null)
    {
        var external = new HashSet<string>(StringComparer.Ordinal);
        CollectExternalAssemblies(item, scenes, external, visitedScenes: null);
        if (external.Count == 0)
            return false;

        names.UnionWith(external);
        return true;
    }

    private static readonly HashSet<string> ParallelSafePluginAssemblies = new(StringComparer.Ordinal)
    {
        "AlphaFillEffect",
        "ArcText",
        "AutomaticAspectRatio",
        "CircleWave",
        "ClipMotionPlugin",
        "ColorRamp",
        "ColorTemperatureCorrection",
        "ColoredCollar_S",
        "CropZoomEffect",
        "CrossingScreen",
        "CuboidTransform",
        "CustomCloneEffectPlugin",
        "DrawConversionEffect",
        "DrawingSettingsEffect",
        "FanClipping",
        "FitRotateEffect",
        "I_DistortChroma",
        "ImageLoop3D",
        "Indicator",
        "InstantRandomWarp",
        "LayerCanvasYMMEffectsPlugin",
        "Lightweightoutline",
        "LineMarchEffect",
        "LongShadowInner",
        "LyricMotion",
        "Modulator",
        "MosaicOutlineEffect",
        "NineSlicePlugin",
        "OutlineExtension",
        "OutlineT",
        "PartsSplitter",
        "PixelSorterEffect",
        "ProjectionSettings",
        "ProportionalDrawingPlugin",
        "Pseudo3DExtrusion",
        "Pseudo3DLine",
        "Pseudo3DSphere",
        "PseudoOpacityEffect",
        "RatioCropEffect",
        "Reflection",
        "Rotationpersecondeffect",
        "SaChromaticAberration",
        "ScrollEffect",
        "ShiftCloneEffectPlugin",
        "ShrinkCompositeEffect",
        "ShuffleTextColor",
        "SlopeBlur",
        "SpecifiedShowEffect",
        "SpotlightEffect",
        "TextBezier",
        "TritoneVideoEffect",
        "TurbulentDisplace",
        "WaveText",
        "Waveplus",
        "YMM4AntiAliasPlugin",
        "YMM4AreaCut",
        "YMM4ChannelRemap",
        "YMM4LayerGroupSlidePlugin",
        "YMM4LayerGroupWindSwayPlugin",
        "YMM4LiquidGlass",
        "YMM4LoopWaveClipPlugin",
        "YMM4PuppetKai",
        "YMM4RansomNote",
        "YMM4WeatherFallEffectPlugin",
        "YMM4_ntsc-rs",
        "YMM_BrokenJpeg",
        "YMM_PolarDistortion",
        "YMM_Unmult",
        "YMM_VolumetricFractalNoise",
        "Z_DepthofField",
        "ZoomDrawPositionEffect"
    };

    private static void CollectExternalAssemblies(IItem item, Scenes? scenes, HashSet<string> names, HashSet<Guid>? visitedScenes)
    {
        AddIfExternal(item, names);
        switch (item)
        {
            case ShapeItem shape:
                AddIfExternal(shape.ShapeParameter, names);
                if (shape.ShapeParameter is Animatable shapeAnim)
                    CollectExternalBrushes(shapeAnim, names);
                break;

            case EffectItem effectItem:
                AddIfExternal(effectItem.ShapeParameter, names);
                if (effectItem.ShapeParameter is Animatable effectShapeAnim)
                    CollectExternalBrushes(effectShapeAnim, names);
                break;

            case TachieItem tachie:
                AddIfExternal(tachie.TachieItemParameter, names);
                AddIfExternal(GetTachieCharacterParameter(tachie.Character), names);
                break;

            case TachieFaceItem face:
                AddIfExternal(face.TachieFaceParameter, names);
                CollectExternalEffects(face.TachieFaceEffects, names);
                break;

            case VoiceItem voice:
                AddIfExternal(voice.TachieFaceParameter, names);
                CollectExternalEffects(voice.JimakuVideoEffects, names);
                CollectExternalEffects(voice.TachieFaceEffects, names);
                break;

            case SceneItem sceneItem:
                CollectSceneItemExternalAssemblies(sceneItem, scenes, names, visitedScenes);
                break;
        }

        if (item is IVideoItem videoItem)
            CollectExternalEffects(videoItem.VideoEffects, names);
    }

    private static void CollectSceneItemExternalAssemblies(
        SceneItem sceneItem,
        Scenes? scenes,
        HashSet<string> names,
        HashSet<Guid>? visitedScenes)
    {
        var targetId = sceneItem.SceneId;
        if (targetId == Guid.Empty)
            return;

        var childTimeline = scenes?.Timelines.FirstOrDefault(t => t.ID == targetId);
        if (childTimeline is null)
        {
            names.Add("SceneItem");
            return;
        }

        visitedScenes ??= [];
        if (!visitedScenes.Add(targetId))
            return;

        foreach (var childItem in childTimeline.Items)
        {
            if (childItem.IsHidden || (childItem.Layer >= 0 && !childTimeline.LayerSettings.IsVisibles[childItem.Layer]))
                continue;
            CollectExternalAssemblies(childItem, scenes, names, visitedScenes);
        }
    }

    private static void CollectExternalEffects(IEnumerable<IVideoEffect> effects, HashSet<string> names)
    {
        foreach (var effect in effects)
        {
            if (!effect.IsEnabled)
                continue;
            AddIfExternal(effect, names);
            if (effect is Animatable animatable)
                CollectExternalBrushes(animatable, names);
        }
    }

    private static void CollectExternalBrushes(Animatable animatable, HashSet<string> names)
    {
        foreach (var child in YmmAccessors.GetAnimatables(animatable))
        {
            switch (child)
            {
                case Brush brush:
                    AddIfExternal(brush.Parameter, names);
                    break;
                case IBrushParameter brushParam:
                    AddIfExternal(brushParam, names);
                    break;
                case Animatable nested:
                    CollectExternalBrushes(nested, names);
                    break;
            }
        }
    }

    private static void AddIfExternal(object? value, HashSet<string> names)
    {
        if (value is null)
            return;

        var assembly = value.GetType().Assembly;
        if (!IsBuiltInAssembly(assembly))
            names.Add(assembly.GetName().Name ?? "unknown");
    }

    private static object? GetTachieCharacterParameter(Character? character) => character?.TachieCharacterParameter;

    private static bool IsBuiltInAssembly(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        return name is not null
            && (name.Equals("YukkuriMovieMaker", StringComparison.Ordinal)
                || name.StartsWith("YukkuriMovieMaker.", StringComparison.Ordinal));
    }
}
