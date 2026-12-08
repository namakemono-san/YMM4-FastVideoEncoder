using System.IO;
using YMM4FastVideoEncoder.Core.Encoding;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4FastVideoEncoder.Tests;

public class ChunkCacheStoreTests
{
    private sealed class ExternalEffect : VideoEffectBase
    {
        public override string Label => string.Empty;
        public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];
        public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices) => throw new NotImplementedException();
        protected override IEnumerable<IAnimatable> GetAnimatables() => [];
    }

    [Fact]
    public void SaveAndLoad_RoundTripsPacketsAndRejectsSpsMismatchOrCorruption()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fve-chunk-cache-test-{Guid.NewGuid():N}");
        try
        {
            var store = new ChunkCacheStore(tempDir);
            byte[] sps = [0x00, 0x00, 0x00, 0x01, 0x67, 0x64, 0x00, 0x2A];
            byte[] otherSps = [0x00, 0x00, 0x00, 0x01, 0x67, 0x4D, 0x00, 0x2A];
            EncodedVideoPacket[] packets =
            [
                new(120, true, [1, 2, 3, 4]),
                new(121, false, [5, 6]),
                new(122, false, [7, 8, 9])
            ];

            store.SaveChunk("chunk-a", sps, packets);

            Assert.True(store.TryLoadChunk("chunk-a", 3, sps, 240, out var loaded));
            Assert.Equal(3, loaded.Length);
            Assert.Equal(240UL, loaded[0].FrameIndex);
            Assert.True(loaded[0].IsIdr);
            Assert.Equal(packets[0].Data, loaded[0].Data);
            Assert.Equal(242UL, loaded[2].FrameIndex);
            Assert.False(loaded[2].IsIdr);
            Assert.Equal(packets[2].Data, loaded[2].Data);

            Assert.False(store.TryLoadChunk("chunk-a", 3, otherSps, 240, out _));

            store.SaveChunk("chunk-corrupt", sps, packets);
            var filePath = Path.Combine(tempDir, "chunk-corrupt.fvec");
            var bytes = File.ReadAllBytes(filePath);
            File.WriteAllBytes(filePath, bytes[..^2]);

            Assert.False(store.TryLoadChunk("chunk-corrupt", 3, sps, 0, out _));
            Assert.False(File.Exists(filePath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ComputeChunkKey_DetectsContentAndFileChangesAndRejectsExternalEffects()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fve-chunk-key-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, "img.png");
        var tempPsd = Path.Combine(tempDir, "char.psd");
        var tempPsdSidecar = Path.Combine(tempDir, "char-ymm.json");
        var tempVoice = Path.Combine(tempDir, "voice.wav");
        File.WriteAllBytes(tempFile, [1, 2, 3, 4]);
        File.WriteAllBytes(tempPsd, [1, 2, 3, 4]);
        File.WriteAllBytes(tempVoice, [1, 2, 3, 4]);
        try
        {
            var videoInfo = new VideoInfo { Width = 1920, Height = 1080, FPS = 60, Hz = 48000 };
            var textItem = new TextItem { Frame = 0, Length = 240, Text = "hello" };
            var imageItem = new ImageItem { Frame = 0, Length = 240, FilePath = tempFile };
            var psdImageItem = new ImageItem { Frame = 0, Length = 240, FilePath = tempPsd };
            var voiceItem = new VoiceItem { Frame = 0, Length = 240, Hatsuon = tempVoice };
            var tachieItem = new TachieItem { Frame = 0, Length = 240 };
            var missingFile = Path.Combine(tempDir, "later.png");
            var missingImage = new ImageItem { Frame = 0, Length = 240, FilePath = missingFile };
            var scene = CreateScene(videoInfo, textItem, imageItem, psdImageItem, voiceItem, tachieItem, missingImage);
            byte[] sps = [0x00, 0x00, 0x00, 0x01, 0x67];

            var ctx1 = CreateContext(scene, videoInfo, sps);
            Assert.True(ctx1.TryComputeChunkKey(0, 120, 0, out var key1));
            Assert.True(ctx1.TryComputeChunkKey(0, 120, 0, out var key1Repeat));
            Assert.Equal(key1, key1Repeat);

            File.WriteAllBytes(missingFile, [9, 8, 7]);
            var ctxMissingCreated = CreateContext(scene, videoInfo, sps);
            Assert.True(ctxMissingCreated.TryComputeChunkKey(0, 120, 0, out var keyAfterMissingCreated));
            Assert.NotEqual(key1, keyAfterMissingCreated);

            textItem.Text = "world";
            var ctx2 = CreateContext(scene, videoInfo, sps);
            Assert.True(ctx2.TryComputeChunkKey(0, 120, 0, out var keyAfterTextEdit));
            Assert.NotEqual(keyAfterMissingCreated, keyAfterTextEdit);

            File.WriteAllBytes(tempFile, [1, 2, 3, 4, 5, 6]);
            File.SetLastWriteTimeUtc(tempFile, DateTime.UtcNow.AddSeconds(10));
            var ctx3 = CreateContext(scene, videoInfo, sps);
            Assert.True(ctx3.TryComputeChunkKey(0, 120, 0, out var keyAfterFileChange));
            Assert.NotEqual(keyAfterTextEdit, keyAfterFileChange);

            File.WriteAllText(tempPsdSidecar, "{}");
            var ctxPsd = CreateContext(scene, videoInfo, sps);
            Assert.True(ctxPsd.TryComputeChunkKey(0, 120, 0, out var keyAfterSidecarCreate));
            Assert.NotEqual(keyAfterFileChange, keyAfterSidecarCreate);

            File.WriteAllBytes(tempVoice, [1, 2, 3, 4, 5, 6, 7, 8]);
            File.SetLastWriteTimeUtc(tempVoice, DateTime.UtcNow.AddSeconds(20));
            var ctxVoice = CreateContext(scene, videoInfo, sps);
            Assert.True(ctxVoice.TryComputeChunkKey(0, 120, 0, out var keyAfterVoiceChange));
            Assert.NotEqual(keyAfterSidecarCreate, keyAfterVoiceChange);

            var ctxHevc = CreateContext(scene, videoInfo, sps, NativeEncoderInterop.FveFlagCodecHevc);
            Assert.True(ctxHevc.TryComputeChunkKey(0, 120, 0, out var keyHevc));
            Assert.NotEqual(keyAfterVoiceChange, keyHevc);

            textItem.VideoEffects = textItem.VideoEffects.Add(new ExternalEffect { IsEnabled = true });
            var ctx4 = CreateContext(scene, videoInfo, sps);
            Assert.False(ctx4.TryComputeChunkKey(0, 120, 0, out _));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    private static Scene CreateScene(VideoInfo videoInfo, params IItem[] items)
    {
        var timeline = new Timeline("main", videoInfo.Width, videoInfo.Height, videoInfo.FPS, videoInfo.Hz, new TimelineVerticalLine());
        timeline.TryAddItems(items, 0, 0);
        var scenes = new Scenes(false);
        scenes.AddScene(timeline);
        return new Scene(timeline, scenes, []);
    }

    private static ChunkCacheStore.Context CreateContext(Scene scene, VideoInfo videoInfo, byte[] sps, uint codecFlag = 0u)
        => new(scene, videoInfo, 12_000_000UL, 18_000_000UL, 120u, 20u, sps, 100u, 42u, true, 0u, codecFlag);
}
