using System.Reflection;
using System.Runtime.CompilerServices;
using YMM4FastVideoEncoder.Core.Internals;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Tests;

public class YmmAccessorsTests
{
    [Fact]
    public void Accessors_BindToInternalYmm4Members()
    {
        var ymm4 = typeof(Scene).Assembly;
        var mainViewModel = RuntimeHelpers.GetUninitializedObject(ymm4.GetType("YukkuriMovieMaker.ViewModels.MainViewModel", throwOnError: true)!);
        var mainModel = RuntimeHelpers.GetUninitializedObject(ymm4.GetType("YukkuriMovieMaker.Project.MainModel", throwOnError: true)!);
        mainViewModel.GetType().GetField("model", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(mainViewModel, mainModel);

        Assert.True(YmmAccessors.IsMainViewModel(mainViewModel));
        var exception = Record.Exception(() => YmmAccessors.CreateScene(mainViewModel));
        Assert.Null(exception);
    }
}
