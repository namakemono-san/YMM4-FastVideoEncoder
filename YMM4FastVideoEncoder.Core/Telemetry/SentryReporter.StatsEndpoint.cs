using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace YMM4FastVideoEncoder.Core.Telemetry;

// Export stats also go to the developer's own server as plain JSON, because Sentry deletes them
// after its retention period and long-term comparisons need them kept.
internal static partial class SentryReporter
{
    internal const int StatsSchemaVersion = 1;

    private static readonly Lazy<Uri?> ConfiguredStatsUrl = new(ResolveStatsUrl);

    internal static byte[] BuildStatsBody(
        IReadOnlyDictionary<string, string> tags,
        IReadOnlyDictionary<string, object?> numbers,
        IReadOnlyList<string>? lanePlugins)
    {
        var body = new Dictionary<string, object?>
        {
            ["schema"] = StatsSchemaVersion,
            ["environment"] = GetEnvironmentName(),
            ["plugin_version"] = PluginVersion,
            ["ymm4_version"] = Ymm4Version,
            ["tags"] = tags,
            ["numbers"] = numbers,
            ["lane_plugins"] = lanePlugins ?? []
        };
        return JsonSerializer.SerializeToUtf8Bytes(body);
    }

    private static void EnqueueStats(Uri url, Func<byte[]> buildBody)
    {
        byte[] body;
        try
        {
            body = buildBody();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex.Message);
            return;
        }

        TrackSend(Task.Run(async () =>
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.TryAddWithoutValidation("User-Agent", $"ymm4-fve/{PluginVersion}");
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var response = await Client.SendAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message);
            }
        }));
    }

    internal static bool TryParseStatsUrl(string? value, out Uri url)
    {
        url = null!;
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed))
            return false;

        // Plain http only for a local test server; anything sent over the internet must be https.
        if (parsed.Scheme != Uri.UriSchemeHttps && !(parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback))
            return false;

        url = parsed;
        return true;
    }

    private static Uri? ResolveStatsUrl()
    {
        var attrUrl = typeof(FastVideoEncoderPlugin).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(static a => a.Key == "StatsUrl")?.Value;
        if (TryParseStatsUrl(attrUrl, out var url))
            return url;

        return TryParseStatsUrl(Environment.GetEnvironmentVariable("FVE_STATS_URL"), out url) ? url : null;
    }
}
