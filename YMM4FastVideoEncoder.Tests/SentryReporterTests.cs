using System.Text;
using System.Text.Json;
using YMM4FastVideoEncoder.Core.Telemetry;

namespace YMM4FastVideoEncoder.Tests;

public class SentryReporterTests
{
    [Fact]
    public void BuildEnvelope_ParsesDsnRedactsPathsAndOmitsServerName()
    {
        Assert.True(SentryReporter.TryParseDsn("https://abc123def@o12345.ingest.us.sentry.io/67890", out var parsed));
        Assert.Equal("https://o12345.ingest.us.sentry.io/api/67890/envelope/", parsed.EnvelopeUrl);
        Assert.Equal("abc123def", parsed.PublicKey);
        Assert.False(SentryReporter.TryParseDsn("https://example.com/not-a-dsn", out _));
        Assert.False(SentryReporter.TryParseDsn(string.Empty, out _));

        var redacted = SentryReporter.RedactSensitiveText(@"Failed opening C:\Users\alice\Desktop\secret.ymmp and \\nas\share\clip.mp4");
        Assert.DoesNotContain("alice", redacted);
        Assert.DoesNotContain("secret.ymmp", redacted);
        Assert.DoesNotContain("nas", redacted);

        var envelope = SentryReporter.BuildEnvelope(
            parsed,
            "error",
            @"Failed on D:\Secret\video.mp4",
            new InvalidOperationException(@"Bad file C:\Users\bob\test.psd"),
            new Dictionary<string, string> { ["gpu_vendor"] = "NVIDIA" },
            new Dictionary<string, object?> { ["export"] = new Dictionary<string, object?> { ["total_ms"] = 1234.5 } });

        var lines = Encoding.UTF8.GetString(envelope).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);

        using var payload = JsonDocument.Parse(lines[2]);
        var root = payload.RootElement;
        Assert.False(root.TryGetProperty("server_name", out _));
        Assert.False(root.TryGetProperty("user", out _));
        Assert.DoesNotContain("Secret", lines[2]);
        Assert.DoesNotContain("bob", lines[2]);

        var txEnvelope = SentryReporter.BuildTransactionEnvelope(
            parsed,
            "export.YMM4FastVideoEncoder.D3D12H264.x4",
            19412.5,
            "ok",
            new Dictionary<string, string> { ["gpu_vendor"] = "NVIDIA" },
            new Dictionary<string, Dictionary<string, object>>
            {
                ["total_ms"] = new() { ["value"] = 19412.5, ["unit"] = "millisecond" }
            },
            new Dictionary<string, object?> { ["readback_wait_ms"] = 510.5 },
            new Dictionary<string, object?> { ["total_frames"] = 13188 });

        var txLines = Encoding.UTF8.GetString(txEnvelope).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, txLines.Length);
        Assert.Contains("\"type\":\"transaction\"", txLines[1]);

        using var txPayload = JsonDocument.Parse(txLines[2]);
        var txRoot = txPayload.RootElement;
        Assert.False(txRoot.TryGetProperty("server_name", out _));
        Assert.False(txRoot.TryGetProperty("user", out _));

        Assert.True(SentryReporter.TryParseStatsUrl("https://stats.example.com/v1/exports", out _));
        Assert.True(SentryReporter.TryParseStatsUrl("http://127.0.0.1:8080/v1/exports", out _));
        Assert.False(SentryReporter.TryParseStatsUrl("http://stats.example.com/v1/exports", out _));
    }
}
