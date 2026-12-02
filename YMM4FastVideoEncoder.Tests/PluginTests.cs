using YMM4FastVideoEncoder.Core;

namespace YMM4FastVideoEncoder.Tests;

public class PluginTests
{
    [Fact]
    public void Name_IsProductName()
    {
        Assert.Equal("YMM4 Fast Video Encoder", new FastVideoEncoderPlugin().Name);
    }
}
