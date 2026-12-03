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

    [Fact]
    public void CreateChunkBatches_KeepsVideoSegmentsContiguousAndSplitsLongSegments()
    {
        var chunks = RenderScheduler.CreateFixedChunks(0, 12000, 120, [720, 1800]);
        var batches = RenderScheduler.CreateChunkBatches(chunks, [720, 1800], 4);

        Assert.Equal(0, batches[0].StartChunk);
        Assert.Equal(chunks.Count, batches[^1].EndChunk);
        for (var i = 1; i < batches.Count; i++)
            Assert.Equal(batches[i - 1].EndChunk, batches[i].StartChunk);

        Assert.Equal((0, 6), batches[0]);
        Assert.Equal((6, 15), batches[1]);
        Assert.True(batches.Count > 8);
    }
}
