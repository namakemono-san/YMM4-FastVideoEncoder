using System.Reflection;
using System.Runtime.CompilerServices;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Settings;

namespace YMM4FastVideoEncoder.Core.Internals;

internal static class YmmAccessors
{
    private const string MainViewModelTypeName = "YukkuriMovieMaker.ViewModels.MainViewModel";
    private const string MainModelType = "YukkuriMovieMaker.Project.MainModel, YukkuriMovieMaker";
    private const string CommandLineEncoderType = "YukkuriMovieMaker.CommandLine.CommandLineEncoder, YukkuriMovieMaker";
    private const string CharacterSettingsTypeName = "YukkuriMovieMaker.Settings.CharacterSettings";
    private const string CharacterSettingsType = "YukkuriMovieMaker.Settings.CharacterSettings, YukkuriMovieMaker";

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

    public static Task<Scenes> PrepareScenesAsync(YukkuriMovieMaker.Project.Project project)
        => CommandLinePrepareScenesAsync(null, project);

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
        YukkuriMovieMaker.Project.Project project);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_CharacterLoadMode")]
    private static extern CharacterLoadMode CharacterSettingsLoadMode([UnsafeAccessorType(CharacterSettingsType)] object settings);
}
