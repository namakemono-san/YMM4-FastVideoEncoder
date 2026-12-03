using System.Collections;
using System.Collections.Concurrent;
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
        int ParentEffectCount);

    private const string MainViewModelTypeName = "YukkuriMovieMaker.ViewModels.MainViewModel";
    private const string MainModelType = "YukkuriMovieMaker.Project.MainModel, YukkuriMovieMaker";
    private const string CommandLineEncoderType = "YukkuriMovieMaker.CommandLine.CommandLineEncoder, YukkuriMovieMaker";
    private const string CharacterSettingsTypeName = "YukkuriMovieMaker.Settings.CharacterSettings";
    private const string CharacterSettingsType = "YukkuriMovieMaker.Settings.CharacterSettings, YukkuriMovieMaker";
    private const string EffectedItemSourceType = "YukkuriMovieMaker.Player.Video.EffectedItemSource, YukkuriMovieMaker";
    private const string SourceOutputType = "YukkuriMovieMaker.Player.Video.SourceOutput, YukkuriMovieMaker";
    private const string TachieSourceType = "YukkuriMovieMaker.Player.Video.Items.TachieSource, YukkuriMovieMaker";
    private const string SimpleTachieSourceTypeName = "YukkuriMovieMaker.Plugin.Tachie.SimpleTachie.SimpleTachieSource";
    private const string PsdTachieSourceTypeName = "YukkuriMovieMaker.Plugin.Tachie.Psd.PsdTachieSource";
    private const string AnimationTachieSourceTypeName = "YukkuriMovieMaker.Plugin.Tachie.AnimationTachie.AnimationTachieSource";

    private static readonly ConcurrentDictionary<(Type, string), FieldInfo?> PrivateFieldCache = new();

    private static readonly FieldInfo? TimelineResourcesField =
        typeof(Scene).Assembly.GetType("YukkuriMovieMaker.Player.Video.TimelineSource")
            ?.GetField("timelineResources", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly PropertyInfo? EffectedItemSourceParentEffectsProperty =
        typeof(Scene).Assembly.GetType("YukkuriMovieMaker.Player.Video.EffectedItemSource")
            ?.GetProperty("ParentEffects", BindingFlags.Public | BindingFlags.Instance);

    private static readonly string[] AnimationTachieLayerFields =
    [
        "back3Layer", "back2Layer", "back1Layer", "bodyLayer", "complexionLayer", "hairLayer",
        "mouthLayer", "eyeLayer", "eyebrowLayer", "opacityHair", "etc3Layer", "etc2Layer", "etc1Layer"
    ];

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
        if (timelineSource.GetType().FullName != "YukkuriMovieMaker.Player.Video.TimelineSource")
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
            yield return new TimelineResourceEntry(item, source, devices, parentEffects?.Count ?? 0);
        }
    }

    public static bool TryReplaceSourceOutputDrawingEffect(ISourceOutput output, IVideoEffectProcessor replacement)
    {
        if (output.GetType().FullName != "YukkuriMovieMaker.Player.Video.SourceOutput")
            return false;

        SourceOutputSetDrawingEffect(output, replacement);
        return true;
    }

    public static bool TryGetTachieStateHash(ISource source, out long stateHash)
    {
        stateHash = 0;
        if (source.GetType().FullName != "YukkuriMovieMaker.Player.Video.Items.TachieSource")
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
                if (GetPrivateField(type, inner, "videoSource") is not null)
                    return false;

                var hash = new HashCode();
                hash.Add(1);
                hash.Add(GetPrivateField(type, inner, "isEmptyOutput") as bool? ?? false);
                hash.Add(GetPrivateField(type, inner, "filePath") as string);
                stateHash = hash.ToHashCode();
                return true;
            }
            case PsdTachieSourceTypeName:
            {
                var hash = new HashCode();
                hash.Add(2);
                hash.Add(GetPrivateField(type, inner, "isCleared") as bool? ?? false);
                var bitmap = GetPrivateField(type, inner, "bitmap") as ID2D1Bitmap;
                hash.Add(bitmap?.NativePointer ?? nint.Zero);
                stateHash = hash.ToHashCode();
                return true;
            }
            case AnimationTachieSourceTypeName:
            {
                var hash = new HashCode();
                hash.Add(3);
                var isEmpty = GetPrivateField(type, inner, "isEmpty") as bool? ?? false;
                hash.Add(isEmpty);
                if (!isEmpty)
                {
                    foreach (var fieldName in AnimationTachieLayerFields)
                    {
                        var layer = GetPrivateField(type, inner, fieldName);
                        if (layer is null)
                            return false;

                        var layerType = layer.GetType();
                        if (GetPrivateField(layerType, layer, "videoSource") is not null)
                            return false;

                        hash.Add(GetPrivateField(layerType, layer, "loadedFilePath") as string);
                        hash.Add(GetPrivateField(layerType, layer, "opacity") as double? ?? 1.0);
                    }
                }

                stateHash = hash.ToHashCode();
                return true;
            }
            default:
                return false;
        }
    }

    public static bool IsTachieStatic(ISource source)
    {
        if (source.GetType().FullName != "YukkuriMovieMaker.Player.Video.Items.TachieSource")
            return false;

        var inner = TachieSourceInner(source);
        if (inner is null)
            return true;

        var type = inner.GetType();
        switch (type.FullName)
        {
            case SimpleTachieSourceTypeName:
                return GetPrivateField(type, inner, "videoSource") is null;
            case PsdTachieSourceTypeName:
            {
                var settings = GetPrivateField(type, inner, "normalizedPsdFileSettings")
                    ?? GetPrivateField(type, inner, "psdFileSettings");
                if (settings is null)
                    return true;

                var settingsType = settings.GetType();
                return IsEmptyCollectionProperty(settingsType, settings, "EyeAnimations")
                    && IsEmptyCollectionProperty(settingsType, settings, "MouthAnimations")
                    && IsEmptyCollectionProperty(settingsType, settings, "MouthVowelAnimations");
            }
            case AnimationTachieSourceTypeName:
            {
                if (GetPrivateField(type, inner, "isEmpty") as bool? == true)
                    return true;

                var eyeParts = GetPrivateField(type, inner, "eyePartsCount") as int? ?? 0;
                var mouthParts = GetPrivateField(type, inner, "mouthPartsCount") as int? ?? 0;
                if (eyeParts > 1 || mouthParts > 1)
                    return false;

                foreach (var fieldName in AnimationTachieLayerFields)
                {
                    var layer = GetPrivateField(type, inner, fieldName);
                    if (layer is null)
                        return false;
                    if (GetPrivateField(layer.GetType(), layer, "videoSource") is not null)
                        return false;
                }

                return true;
            }
            default:
                return false;
        }
    }

    private static bool IsEmptyCollectionProperty(Type type, object instance, string propertyName)
        => type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(instance) is not ICollection collection
            || collection.Count == 0;

    private static object? GetPrivateField(Type type, object instance, string name)
        => PrivateFieldCache.GetOrAdd(
            (type, name),
            static key => key.Item1.GetField(key.Item2, BindingFlags.NonPublic | BindingFlags.Instance))
            ?.GetValue(instance);

    private static object MainViewModelModel(object mainViewModel)
    {
        var field = mainViewModel.GetType().GetField("model", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(MainViewModelTypeName, "model");
        return field.GetValue(mainViewModel) ?? throw new InvalidOperationException($"{MainViewModelTypeName}.model が null です。");
    }

    private static object GetCharacterSettingsDefault()
    {
        var settingsType = typeof(Scene).Assembly.GetType(CharacterSettingsTypeName, throwOnError: true)!;
        var baseType = typeof(SettingsBase<>).MakeGenericType(settingsType);
        var property = baseType.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMemberException(baseType.FullName, "Default");
        return property.GetValue(null) ?? throw new InvalidOperationException($"{CharacterSettingsTypeName}.Default が null です。");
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
