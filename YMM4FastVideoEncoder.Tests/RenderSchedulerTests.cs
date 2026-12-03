using YMM4FastVideoEncoder.Core.Rendering;

namespace YMM4FastVideoEncoder.Tests;

public class RenderSchedulerTests
{
    [Fact]
    public void CreateChunks_CoversRangeContinuouslyAndRespectsVideoBoundaries()
    {
        var chunks = RenderScheduler.CreateChunks(10, 310, 60, [0, 10, 100, 225, 310, 500]);

        Assert.Equal(10, chunks[0].Start);
        Assert.Equal(310, chunks[^1].End);

        for (var i = 0; i < chunks.Count; i++)
        {
            Assert.True(chunks[i].End > chunks[i].Start);
            if (i > 0)
                Assert.Equal(chunks[i - 1].End, chunks[i].Start);

            Assert.False(chunks[i].Start < 100 && chunks[i].End > 100);
            Assert.False(chunks[i].Start < 225 && chunks[i].End > 225);
        }

        Assert.Contains(chunks, c => c.End == 100);
        Assert.Contains(chunks, c => c.End == 225);
    }

    [Fact]
    public void CreateFixedChunks_KeepsLeadingBoundariesStableWhenTailExtends()
    {
        var shorter = RenderScheduler.CreateFixedChunks(0, 300, 120, []);
        var longer = RenderScheduler.CreateFixedChunks(0, 350, 120, []);

        Assert.Equal([(0, 120), (120, 240), (240, 300)], shorter);
        Assert.Equal([(0, 120), (120, 240), (240, 350)], longer);
    }
}
