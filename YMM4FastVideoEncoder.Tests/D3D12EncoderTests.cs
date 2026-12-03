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
            if (headers[i] == 0x00 && headers[i + 1] == 0x00 && headers[i + 2] == 0x00 && headers[i + 3] == 0x01 && headers[i + 4] == 0x68)
            {
                ppsIndex = i;
                break;
            }
        }

        Assert.True(ppsIndex > 8);
    }

    [Fact]
    public void D3D12Session_EncodesShortMp4WithDuplicateFramesWhenSupported()
    {
        var videoInfo = new VideoInfo { Width = 640, Height = 360, FPS = 30, Hz = 48000 };
        var probe = D3D12VideoEncoderSession.Probe(videoInfo);
        if (!probe.Supported)
            return;

        Assert.True(probe.AdapterName.Length > 2);

        var tempPath = Path.Combine(Path.GetTempPath(), $"fve-d3d12-test-{Guid.NewGuid():N}.mp4");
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

            var audio = new float[(videoInfo.Hz / videoInfo.FPS) * 2];

            using (var session = D3D12VideoEncoderSession.Create(tempPath, videoInfo, probe.AdapterName))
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
}
