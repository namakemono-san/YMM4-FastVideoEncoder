using System.Reflection;
using System.Runtime.CompilerServices;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Internals;

internal static class YmmAccessors
{
    private const string MainViewModelTypeName = "YukkuriMovieMaker.ViewModels.MainViewModel";
    private const string MainModelType = "YukkuriMovieMaker.Project.MainModel, YukkuriMovieMaker";

    public static bool IsMainViewModel(object? value) => value?.GetType().FullName == MainViewModelTypeName;

    public static Scene CreateScene(object mainViewModel)
    {
        var model = MainViewModelModel(mainViewModel);
        return new Scene(MainModelTimeline(model), MainModelScenes(model), []);
    }

    private static object MainViewModelModel(object mainViewModel)
    {
        var field = mainViewModel.GetType().GetField("model", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(MainViewModelTypeName, "model");
        return field.GetValue(mainViewModel) ?? throw new InvalidOperationException($"{MainViewModelTypeName}.model が null です。");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Timeline")]
    private static extern Timeline MainModelTimeline([UnsafeAccessorType(MainModelType)] object mainModel);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Scenes")]
    private static extern Scenes MainModelScenes([UnsafeAccessorType(MainModelType)] object mainModel);
}
