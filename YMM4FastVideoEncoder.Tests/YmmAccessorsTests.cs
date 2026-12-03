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
        Assert.Null(Record.Exception(() => YmmAccessors.CreateScene(mainViewModel)));
        Assert.True(YmmAccessors.TryParseCommandLineArguments(["--encode", "sample.ymmp"], out var inputPath, out _));
        Assert.Equal("sample.ymmp", inputPath);
        Assert.Null(Record.Exception(() => YmmAccessors.GetCharacterLoadMode()));
    }
}
