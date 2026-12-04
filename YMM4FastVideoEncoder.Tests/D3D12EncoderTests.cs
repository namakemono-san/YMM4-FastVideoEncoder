using System.Collections.Concurrent;
using System.IO;
using YMM4FastVideoEncoder.Core.Encoding;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Tests;

public class D3D12EncoderTests
{
    [Fact]
    public void BuildH264Headers_EmitsAnnexBSpsAndPps()
    {
        var headers = NativeEncoderInterop.BuildH264Headers(1920, 1080, 60, 1, 100, 42, true, true, 4, 4);

        Assert.True(headers.Length > 16);
        Assert.Equal([0x00, 0x00, 0x00, 0x01, 0x67, 0x64, 0x00, 0x2A], headers[..8]);

        var ppsIndex = -1;
        for (var i = 5; i <= headers.Length - 5; i++)
        {
            if (headers[i] != 0x00 || headers[i + 1] != 0x00 || headers[i + 2] != 0x00 || headers[i + 3] != 0x01 || headers[i + 4] != 0x68)
                continue;

            ppsIndex = i;
            break;
        }

        Assert.True(ppsIndex > 8);
    }

    private static EncoderBackend? ResolveBackend(string kind, VideoInfo videoInfo)
    {
        if (kind == "mf")
        {
            var mf = MediaFoundationH264Probe.Probe(videoInfo);
            if (!mf.Supported)
                return null;

            Assert.InRange(mf.MaxSessions, 1, MediaFoundationH264Probe.MaxProbedSessions);
            return new EncoderBackend.MediaFoundationH264(mf.AdapterName, mf.EncoderName, mf.MaxSessions);
        }

        var probe = D3D12VideoEncoderSession.Probe(videoInfo);
        return probe.Supported ? new EncoderBackend.D3D12H264(probe.AdapterName) : null;
    }

    [Theory]
    [InlineData("d3d12")]
    [InlineData("mf")]
    public void Session_EncodesShortMp4WithDuplicateFramesWhenSupported(string kind)
    {
        var videoInfo = new VideoInfo { Width = 640, Height = 360, FPS = 30, Hz = 48000 };
        if (ResolveBackend(kind, videoInfo) is not { } backend)
            return;

        Assert.True(backend.GpuName.Length > 2);

        var tempPath = Path.Combine(Path.GetTempPath(), $"fve-{kind}-test-{Guid.NewGuid():N}.mp4");
        try
        {
            var frame = new byte[videoInfo.Width * videoInfo.Height * 4];
            for (var i = 0; i < frame.Length; i += 4)
            {
                frame[i] = 200;
                frame[i + 1] = 120;
                frame[i + 2] = 40;
                frame[i + 3] = 255;
            }

            var audio = new float[videoInfo.Hz / videoInfo.FPS * 2];

            using (var session = D3D12VideoEncoderSession.Create(tempPath, videoInfo, backend))
            {
                session.EncodeBgraBuffer(frame, videoInfo.Width * 4, false);
                session.WriteAudio(audio);
                for (var f = 1; f < 8; f++)
                {
                    if (f % 3 == 0)
                    {
                        frame[0] = (byte)(f * 20);
                        session.EncodeBgraBuffer(frame, videoInfo.Width * 4, false);
                    }
                    else
                    {
                        session.EncodeDuplicateFrame();
                    }

                    session.WriteAudio(audio);
                }

                session.FinalizeOutput();
            }

            var bytes = File.ReadAllBytes(tempPath);
            Assert.True(bytes.Length > 1024);
            Assert.Equal((byte)'f', bytes[4]);
            Assert.Equal((byte)'t', bytes[5]);
            Assert.Equal((byte)'y', bytes[6]);
            Assert.Equal((byte)'p', bytes[7]);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Theory]
    [InlineData("d3d12")]
    [InlineData("mf")]
    public void MultiSessionChunkEncode_ConcatenatesIndependentIdrChunksIntoValidMp4(string kind)
    {
        var videoInfo = new VideoInfo { Width = 640, Height = 360, FPS = 30, Hz = 48000 };
        if (ResolveBackend(kind, videoInfo) is not { } backend)
            return;

        var tempPath = Path.Combine(Path.GetTempPath(), $"fve-{kind}-multi-{Guid.NewGuid():N}.mp4");
        try
        {
            var packets = new ConcurrentDictionary<ulong, EncodedVideoPacket>();
            using var s0 = D3D12PacketEncoderSession.Create(videoInfo, p => packets[p.FrameIndex] = p, backend: backend);
            using var s1 = D3D12PacketEncoderSession.Create(videoInfo, p => packets[p.FrameIndex] = p, backend: backend);
            Assert.Equal(s0.SpsPps, s1.SpsPps);

            var stride = videoInfo.Width * 4;
            (D3D12PacketEncoderSession Session, byte Fill, ulong StartFrame, uint IdrPicId)[] jobs =
            [
                (s0, 80, 0, 0),
                (s1, 180, 6, 1)
            ];
            Parallel.ForEach(jobs, job =>
            {
                var buf = new byte[stride * videoInfo.Height];
                Array.Fill(buf, job.Fill);
                job.Session.BeginChunk(job.StartFrame, job.IdrPicId);
                job.Session.EncodeBgraBuffer(buf, stride, false);
                for (var i = 1; i < 6; i++)
                    job.Session.EncodeDuplicateFrame();
                job.Session.FlushChunk();
            });

            Assert.Equal(12, packets.Count);
            Assert.True(packets[0].IsIdr);
            Assert.False(packets[1].IsIdr);
            Assert.True(packets[6].IsIdr);
            Assert.False(packets[7].IsIdr);

            var audio = new float[videoInfo.Hz / videoInfo.FPS * 2];
            using (var muxer = D3D12Mp4Muxer.Create(tempPath, videoInfo, s0.SpsPps, s0.ProfileIdc, s0.LevelIdc))
            {
                for (ulong f = 0; f < 12; f++)
                {
                    muxer.WriteVideoPacket(packets[f]);
                    muxer.WriteAudio(audio);
                }

                muxer.FinalizeOutput();
            }

            var bytes = File.ReadAllBytes(tempPath);
            Assert.True(bytes.Length > 1024);
            Assert.Equal((byte)'f', bytes[4]);
            Assert.Equal((byte)'t', bytes[5]);
            Assert.Equal((byte)'y', bytes[6]);
            Assert.Equal((byte)'p', bytes[7]);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }
}
