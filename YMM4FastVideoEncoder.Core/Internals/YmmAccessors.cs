using System.Runtime.CompilerServices;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Internals;

internal static class YmmAccessors
{
    private const string MainViewModelTypeName = "YukkuriMovieMaker.ViewModels.MainViewModel";
    private const string MainViewModelType = MainViewModelTypeName + ", YukkuriMovieMaker";
    private const string MainModelType = "YukkuriMovieMaker.Project.MainModel, YukkuriMovieMaker";

    public static bool IsMainViewModel(object? value) => value?.GetType().FullName == MainViewModelTypeName;

    public static Scene CreateScene(object mainViewModel)
    {
        var model = MainViewModelModel(mainViewModel);
        return new Scene(MainModelTimeline(model), MainModelScenes(model), []);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "model")]
    [return: UnsafeAccessorType(MainModelType)]
    private static extern ref object MainViewModelModel([UnsafeAccessorType(MainViewModelType)] object mainViewModel);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Timeline")]
    private static extern Timeline MainModelTimeline([UnsafeAccessorType(MainModelType)] object mainModel);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Scenes")]
    private static extern Scenes MainModelScenes([UnsafeAccessorType(MainModelType)] object mainModel);
}
