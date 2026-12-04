using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Tachie;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Settings;

namespace YMM4FastVideoEncoder.Core.Internals;

internal static class YmmAccessors
{
    internal readonly record struct TimelineResourceEntry(
        IVideoItem Item,
        ISource Source,
        IGraphicsDevicesAndContext Devices,
        object EffectedItemSource,
        int ParentEffectCount);

    private const string MainViewModelTypeName = "YukkuriMovieMaker.ViewModels.MainViewModel";
    private const string MainModelTypeName = "YukkuriMovieMaker.Project.MainModel";
    private const string MainModelType = "YukkuriMovieMaker.Project.MainModel, YukkuriMovieMaker";
    private const string CommandLineEncoderTypeName = "YukkuriMovieMaker.CommandLine.CommandLineEncoder";
    private const string CommandLineEncoderType = "YukkuriMovieMaker.CommandLine.CommandLineEncoder, YukkuriMovieMaker";
    private const string CharacterSettingsTypeName = "YukkuriMovieMaker.Settings.CharacterSettings";
    private const string CharacterSettingsType = "YukkuriMovieMaker.Settings.CharacterSettings, YukkuriMovieMaker";
    private const string TimelineSourceTypeName = "YukkuriMovieMaker.Player.Video.TimelineSource";
    private const string EffectedItemSourceTypeName = "YukkuriMovieMaker.Player.Video.EffectedItemSource";
    private const string EffectedItemSourceType = "YukkuriMovieMaker.Player.Video.EffectedItemSource, YukkuriMovieMaker";
    private const string SourceOutputTypeName = "YukkuriMovieMaker.Player.Video.SourceOutput";
    private const string SourceOutputType = "YukkuriMovieMaker.Player.Video.SourceOutput, YukkuriMovieMaker";
    private const string TachieSourceTypeName = "YukkuriMovieMaker.Player.Video.Items.TachieSource";
    private const string TachieSourceType = "YukkuriMovieMaker.Player.Video.Items.TachieSource, YukkuriMovieMaker";
    private const string SimpleTachieSourceTypeName = "YukkuriMovieMaker.Plugin.Tachie.SimpleTachie.SimpleTachieSource";
    private const string PsdTachieSourceTypeName = "YukkuriMovieMaker.Plugin.Tachie.Psd.PsdTachieSource";
    private const string AnimationTachieSourceTypeName = "YukkuriMovieMaker.Plugin.Tachie.AnimationTachie.AnimationTachieSource";
    private const string AnimationTachieCharacterParameterTypeName = "YukkuriMovieMaker.Plugin.Tachie.AnimationTachie.AnimationTachieCharacterParameter";

    private static readonly Lazy<(bool Ok, string Reason)> AccessorVerification = new(VerifyAccessorsCore);
    private static readonly ConcurrentDictionary<(Type, string), FieldInfo?> PrivateFieldCache = new();
    private static readonly ConcurrentDictionary<(Type, string), PropertyInfo?> PublicPropertyCache = new();

    private static readonly FieldInfo? TimelineResourcesField =
        typeof(Scene).Assembly.GetType(TimelineSourceTypeName)
            ?.GetField("timelineResources", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly PropertyInfo? EffectedItemSourceParentEffectsProperty =
        typeof(Scene).Assembly.GetType(EffectedItemSourceTypeName)
            ?.GetProperty("ParentEffects", BindingFlags.Public | BindingFlags.Instance);

    private static readonly string[] AnimationTachieLayerFields =
    [
        "back3Layer", "back2Layer", "back1Layer", "bodyLayer", "complexionLayer", "hairLayer",
        "mouthLayer", "eyeLayer", "eyebrowLayer", "opacityHair", "etc3Layer", "etc2Layer", "etc1Layer"
    ];

    public static bool TryVerifyAccessors(out string reason)
    {
        var result = AccessorVerification.Value;
        reason = result.Reason;
        return result.Ok;
    }

    public static bool IsMainViewModel(object? value) => value?.GetType().FullName == MainViewModelTypeName;

    public static Scene CreateScene(object mainViewModel)
    {
        var model = MainViewModelModel(mainViewModel);
        return new Scene(MainModelTimeline(model), MainModelScenes(model), []);
    }

    public static bool TryParseCommandLineArguments(string[] args, out string inputPath, out string? outputPath)
        => CommandLineTryParseArguments(null, args, out inputPath, out outputPath);

    public static CharacterLoadMode GetCharacterLoadMode()
        => CharacterSettingsLoadMode(GetCharacterSettingsDefault());

    public static Task<Scenes> PrepareScenesAsync(Project project)
        => CommandLinePrepareScenesAsync(null, project);

    public static IEnumerable<IAnimatable> GetAnimatables(Animatable animatable)
        => AnimatableGetAnimatables(animatable);

    public static IEnumerable<TimelineResourceEntry> EnumerateTimelineResources(ITimelineSource timelineSource)
    {
        if (TimelineResourcesField is null || EffectedItemSourceParentEffectsProperty is null)
            yield break;
        if (timelineSource.GetType().FullName != TimelineSourceTypeName)
            yield break;

        if (TimelineResourcesField.GetValue(timelineSource) is not IDictionary resources)
            yield break;

        foreach (DictionaryEntry entry in resources)
        {
            if (entry.Key is not IVideoItem item || entry.Value is null)
                continue;

            var source = EffectedItemSourceGetSource(entry.Value);
            var devices = EffectedItemSourceDevices(entry.Value);
            var parentEffects = EffectedItemSourceParentEffectsProperty.GetValue(entry.Value) as ICollection;
            yield return new TimelineResourceEntry(item, source, devices, entry.Value, parentEffects?.Count ?? 0);
        }
    }

    public static int GetParentEffectCount(object effectedItemSource)
        => EffectedItemSourceParentEffectsProperty?.GetValue(effectedItemSource) is ICollection parentEffects
            ? parentEffects.Count
            : 0;

    public static bool TryReplaceSourceOutputDrawingEffect(ISourceOutput output, IVideoEffectProcessor replacement)
    {
        if (output.GetType().FullName != SourceOutputTypeName)
            return false;

        SourceOutputSetDrawingEffect(output, replacement);
        return true;
    }

    public static bool TryGetTachieStateHash(ISource source, out long stateHash)
    {
        stateHash = 0;
        if (source.GetType().FullName != TachieSourceTypeName)
            return false;

        var inner = TachieSourceInner(source);
        if (inner is null)
        {
            stateHash = 1;
            return true;
        }

        var type = inner.GetType();
        switch (type.FullName)
        {
            case SimpleTachieSourceTypeName:
            {
                if (!TryGetPrivateField(type, inner, "videoSource", out var videoSource) || videoSource is not null)
                    return false;
                if (!TryGetPrivateField(type, inner, "isEmptyOutput", out var isEmptyObj)
                    || !TryGetPrivateField(type, inner, "filePath", out var filePathObj))
                    return false;

                var hash = new HashCode();
                hash.Add(1);
                hash.Add(isEmptyObj as bool? ?? false);
                hash.Add(filePathObj as string);
                stateHash = hash.ToHashCode();
                return true;
            }
            case PsdTachieSourceTypeName:
            {
                if (!TryGetPrivateField(type, inner, "isCleared", out var isClearedObj)
                    || !TryGetPrivateField(type, inner, "filePath", out var filePathObj))
                    return false;

                var hash = new HashCode();
                hash.Add(2);
                hash.Add(isClearedObj as bool? ?? false);
                hash.Add(filePathObj as string);
                if (TryGetPrivateField(type, inner, "activeLayers", out var activeLayersObj) && activeLayersObj is IEnumerable<string> activeLayers)
                {
                    foreach (var layerName in activeLayers)
                        hash.Add(layerName);
                }
                else if (TryGetPrivateField(type, inner, "bitmap", out var bitmapObj))
                {
                    var bitmap = bitmapObj as ID2D1Bitmap;
                    hash.Add(bitmap?.NativePointer ?? nint.Zero);
                }
                else
                {
                    return false;
                }

                stateHash = hash.ToHashCode();
                return true;
            }
            case AnimationTachieSourceTypeName:
            {
                if (!TryGetPrivateField(type, inner, "isEmpty", out var isEmptyObj))
                    return false;

                var hash = new HashCode();
                hash.Add(3);
                var isEmpty = isEmptyObj as bool? ?? false;
                hash.Add(isEmpty);
                if (!isEmpty)
                {
                    foreach (var fieldName in AnimationTachieLayerFields)
                    {
                        if (!TryGetPrivateField(type, inner, fieldName, out var layer) || layer is null)
                            return false;

                        var layerType = layer.GetType();
                        if (!TryGetPrivateField(layerType, layer, "videoSource", out var layerVideo) || layerVideo is not null)
                            return false;
                        if (!TryGetPrivateField(layerType, layer, "loadedFilePath", out var loadedPath)
                            || !TryGetPrivateField(layerType, layer, "opacity", out var opacityObj))
                            return false;

                        hash.Add(loadedPath as string);
                        hash.Add(opacityObj as double? ?? 1.0);
                    }
                }

                stateHash = hash.ToHashCode();
                return true;
            }
            default:
                return false;
        }
    }

    public static bool IsTachieStatic(ISource source, ConcurrentDictionary<string, bool>? vowelMouthCache = null)
    {
        if (source.GetType().FullName != TachieSourceTypeName)
            return false;

        var inner = TachieSourceInner(source);
        if (inner is null)
            return true;

        var type = inner.GetType();
        switch (type.FullName)
        {
            case SimpleTachieSourceTypeName:
                return TryGetPrivateField(type, inner, "videoSource", out var simpleVideo) && simpleVideo is null;
            case PsdTachieSourceTypeName:
            {
                var foundNorm = TryGetPrivateField(type, inner, "normalizedPsdFileSettings", out var normSettings);
                var foundRaw = TryGetPrivateField(type, inner, "psdFileSettings", out var rawSettings);
                if (!foundNorm && !foundRaw)
                    return false;

                var settings = normSettings ?? rawSettings;
                if (settings is null)
                    return true;

                var settingsType = settings.GetType();
                return IsEmptyCollectionProperty(settingsType, settings, "EyeAnimations")
                    && IsEmptyCollectionProperty(settingsType, settings, "MouthAnimations")
                    && IsEmptyCollectionProperty(settingsType, settings, "MouthVowelAnimations");
            }
            case AnimationTachieSourceTypeName:
            {
                if (!TryGetPrivateField(type, inner, "isEmpty", out var isEmptyObj))
                    return false;
                if (isEmptyObj as bool? == true)
                    return true;

                if (!TryGetPrivateField(type, inner, "eyePartsCount", out var eyePartsObj)
                    || !TryGetPrivateField(type, inner, "mouthPartsCount", out var mouthPartsObj))
                    return false;

                var eyeParts = eyePartsObj as int? ?? 0;
                var mouthParts = mouthPartsObj as int? ?? 0;
                if (eyeParts > 1 || mouthParts > 1)
                    return false;

                if (!TryGetPrivateField(type, inner, "mouthFile", out var mouthFileObj))
                    return false;
                if (mouthFileObj is string mouthFile && HasVowelMouthParts(mouthFile, vowelMouthCache))
                    return false;

                foreach (var fieldName in AnimationTachieLayerFields)
                {
                    if (!TryGetPrivateField(type, inner, fieldName, out var layer) || layer is null)
                        return false;
                    if (!TryGetPrivateField(layer.GetType(), layer, "videoSource", out var layerVideo) || layerVideo is not null)
                        return false;
                }

                return true;
            }
            default:
                return false;
        }
    }

    public static bool HasAnimationTachieRandomBlink(object? characterParameter)
    {
        if (characterParameter is null)
            return false;

        var type = characterParameter.GetType();
        if (type.FullName != AnimationTachieCharacterParameterTypeName)
            return false;

        if (!TryGetPublicProperty(type, characterParameter, "EyeBlinkStart", out var startObj)
            || !TryGetPublicProperty(type, characterParameter, "EyeBlinkInterval", out var intervalObj))
            return true;

        var start = startObj as double?;
        var interval = intervalObj as double?;
        return start is null or 0.0 || interval is null or 0.0;
    }

    private static bool HasVowelMouthParts(string mouthFile, ConcurrentDictionary<string, bool>? cache)
    {
        if (string.IsNullOrEmpty(mouthFile))
            return false;
        if (cache is not null && cache.TryGetValue(mouthFile, out var cached))
            return cached;

        var dir = Path.GetDirectoryName(mouthFile);
        var stem = Path.GetFileNameWithoutExtension(mouthFile);
        var ext = Path.GetExtension(mouthFile);
        var hasVowel = !string.IsNullOrEmpty(dir)
            && !string.IsNullOrEmpty(stem)
            && !string.IsNullOrEmpty(ext)
            && File.Exists(Path.Combine(dir, $"{stem}.a{ext}"));

        cache?[mouthFile] = hasVowel;
        return hasVowel;
    }

    private static (bool Ok, string Reason) VerifyAccessorsCore()
    {
        var ymmAsm = typeof(Scene).Assembly;
        var mainVm = ymmAsm.GetType(MainViewModelTypeName);
        if (mainVm?.GetField("model", BindingFlags.NonPublic | BindingFlags.Instance) is null)
            return (false, $"Missing {MainViewModelTypeName}.model");

        var mainModel = ymmAsm.GetType(MainModelTypeName);
        if (mainModel?.GetProperty("Timeline", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) is null
            || mainModel.GetProperty("Scenes", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) is null)
            return (false, $"Missing {MainModelTypeName}.Timeline or Scenes");

        var cli = ymmAsm.GetType(CommandLineEncoderTypeName);
        if (cli?.GetMethod("TryParseArguments", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) is null
            || cli.GetMethod("PrepareScenesAsync", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) is null)
            return (false, $"Missing {CommandLineEncoderTypeName} methods");

        var charSettings = ymmAsm.GetType(CharacterSettingsTypeName);
        if (charSettings?.GetProperty("CharacterLoadMode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) is null)
            return (false, $"Missing {CharacterSettingsTypeName}.CharacterLoadMode");

        if (typeof(Animatable).GetMethod("GetAnimatables", BindingFlags.NonPublic | BindingFlags.Instance) is null)
            return (false, "Missing Animatable.GetAnimatables");

        if (TimelineResourcesField is null)
            return (false, $"Missing {TimelineSourceTypeName}.timelineResources");

        var effected = ymmAsm.GetType(EffectedItemSourceTypeName);
        if (EffectedItemSourceParentEffectsProperty is null
            || effected?.GetProperty("Source", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) is null
            || effected.GetField("devices", BindingFlags.NonPublic | BindingFlags.Instance) is null)
            return (false, $"Missing {EffectedItemSourceTypeName} members");

        var sourceOutput = ymmAsm.GetType(SourceOutputTypeName);
        if (sourceOutput?.GetProperty("DrawingEffect", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.SetMethod is null)
            return (false, $"Missing {SourceOutputTypeName}.DrawingEffect setter");

        var tachieSource = ymmAsm.GetType(TachieSourceTypeName);
        return tachieSource?.GetField("source", BindingFlags.NonPublic | BindingFlags.Instance) is null
            ? (false, $"Missing {TachieSourceTypeName}.source")
            : (true, string.Empty);
    }

    private static bool IsEmptyCollectionProperty(Type type, object instance, string propertyName)
        => TryGetPublicProperty(type, instance, propertyName, out var value)
            && (value is not ICollection collection || collection.Count == 0);

    private static bool TryGetPublicProperty(Type type, object instance, string name, out object? value)
    {
        var prop = PublicPropertyCache.GetOrAdd(
            (type, name),
            static key => key.Item1.GetProperty(key.Item2, BindingFlags.Public | BindingFlags.Instance));
        if (prop is null)
        {
            value = null;
            return false;
        }

        value = prop.GetValue(instance);
        return true;
    }

    private static bool TryGetPrivateField(Type type, object instance, string name, out object? value)
    {
        var field = PrivateFieldCache.GetOrAdd(
            (type, name),
            static key => key.Item1.GetField(key.Item2, BindingFlags.NonPublic | BindingFlags.Instance));
        if (field is null)
        {
            value = null;
            return false;
        }

        value = field.GetValue(instance);
        return true;
    }

    private static object MainViewModelModel(object mainViewModel)
    {
        var field = mainViewModel.GetType().GetField("model", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(MainViewModelTypeName, "model");
        return field.GetValue(mainViewModel) ?? throw new InvalidOperationException($"{MainViewModelTypeName}.model is null.");
    }

    private static object GetCharacterSettingsDefault()
    {
        var settingsType = typeof(Scene).Assembly.GetType(CharacterSettingsTypeName, throwOnError: true)!;
        var baseType = typeof(SettingsBase<>).MakeGenericType(settingsType);
        var property = baseType.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMemberException(baseType.FullName, "Default");
        return property.GetValue(null) ?? throw new InvalidOperationException($"{CharacterSettingsTypeName}.Default is null.");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Timeline")]
    private static extern Timeline MainModelTimeline([UnsafeAccessorType(MainModelType)] object mainModel);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Scenes")]
    private static extern Scenes MainModelScenes([UnsafeAccessorType(MainModelType)] object mainModel);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TryParseArguments")]
    private static extern bool CommandLineTryParseArguments(
        [UnsafeAccessorType(CommandLineEncoderType)] object? _,
        string[] args,
        out string inputPath,
        out string? outputPath);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "PrepareScenesAsync")]
    private static extern Task<Scenes> CommandLinePrepareScenesAsync(
        [UnsafeAccessorType(CommandLineEncoderType)] object? _,
        Project project);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_CharacterLoadMode")]
    private static extern CharacterLoadMode CharacterSettingsLoadMode([UnsafeAccessorType(CharacterSettingsType)] object settings);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetAnimatables")]
    private static extern IEnumerable<IAnimatable> AnimatableGetAnimatables(Animatable animatable);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Source")]
    private static extern ISource EffectedItemSourceGetSource([UnsafeAccessorType(EffectedItemSourceType)] object effectedItemSource);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "devices")]
    private static extern ref IGraphicsDevicesAndContext EffectedItemSourceDevices([UnsafeAccessorType(EffectedItemSourceType)] object effectedItemSource);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_DrawingEffect")]
    private static extern void SourceOutputSetDrawingEffect([UnsafeAccessorType(SourceOutputType)] object sourceOutput, IVideoEffectProcessor value);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "source")]
    private static extern ref ITachieSource? TachieSourceInner([UnsafeAccessorType(TachieSourceType)] object tachieSource);
}
