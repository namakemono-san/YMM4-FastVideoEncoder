using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using YMM4FastVideoEncoder.Core.Encoding;
using YMM4FastVideoEncoder.Core.Settings;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Telemetry;

internal static partial class SentryReporter
{
    internal readonly record struct ParsedDsn(string EnvelopeUrl, string PublicKey, string RawDsn);

    internal readonly record struct ExportReport(
        string Writer,
        string Status,
        string GpuName,
        int Width,
        int Height,
        int Fps,
        int Hz,
        int TotalFrames,
        bool UseItemRenderCache,
        bool UseChunkDiffCache,
        double? RenderMs,
        double? TransferMs,
        double? EncodeWaitMs,
        double? MuxMs,
        double TotalMs,
        long CacheHits,
        long CacheBakes,
        long SkippedFrames,
        long ChunkHits,
        long ChunkMisses,
        string? ParallelSkipReason = null,
        int PluginLaneChunks = 0,
        int TotalChunks = 0,
        IReadOnlyList<string>? LanePlugins = null,
        double? MuxAudioMs = null,
        double? MuxVideoMs = null,
        double? MuxFinalizeMs = null,
        string OutputDrive = "unknown",
        int EncoderSessions = 0,
        string? SessionSkipReason = null,
        double? GpuRenderWaitMs = null,
        double? GpuConvertWaitMs = null,
        double? GpuEncodeWaitMs = null,
        double? ReadbackWaitMs = null,
        double? PacketCallbackMs = null,
        ProjectProfile? Project = null,
        HardwareProfile? Hardware = null);

    private const int MaxErrorEventsPerProcess = 5;
    private const int MaxSummaryEventsPerProcess = 1;
    private const int MinSummaryFrames = 300;
    private const int MaxMeasurements = 10;

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly Lazy<ParsedDsn?> ConfiguredDsn = new(ResolveDsn);
    private static readonly string PluginVersion = ResolveVersion(typeof(FastVideoEncoderPlugin).Assembly);
    private static readonly string Ymm4Version = ResolveVersion(typeof(Scene).Assembly);
    private static readonly string OsBuild = Environment.OSVersion.Version.ToString();
    private static readonly string CpuCores = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture);

    private static int _errorEventsSent;
    private static int _summaryEventsSent;
    private static readonly Lock SendLock = new();
    private static Task? _lastSendTask;

    static SentryReporter()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush(TimeSpan.FromMilliseconds(1500));
    }

    public static void Flush(TimeSpan timeout)
    {
        var pending = Volatile.Read(ref _lastSendTask);
        if (pending is null || pending.IsCompleted)
            return;

        try
        {
            pending.Wait(timeout);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex.Message);
        }
    }

    public static void ReportExportSummary(ExportReport report)
    {
        Log.Default.Write(FormatReportLine(report));

        var sentryDsn = ConfiguredDsn.Value;
        var statsUrl = ConfiguredStatsUrl.Value;
        if (!FastVideoEncoderSettings.Default.SendAnonymousTelemetry
            || (sentryDsn is null && statsUrl is null)
            || report.Status == "writer_cancelled"
            || report.TotalFrames < MinSummaryFrames)
            return;

        if (Interlocked.Increment(ref _summaryEventsSent) > MaxSummaryEventsPerProcess)
            return;

        var effectiveFps = report.TotalMs > 0 ? report.TotalFrames / (report.TotalMs / 1000.0) : 0.0;
        var tags = CreateBaseTags(report.GpuName, report.Width, report.Height, report.Fps);
        tags["writer_mode"] = report.Writer;
        tags["status"] = report.Status;
        tags["cache_on"] = report.UseItemRenderCache ? "true" : "false";
        tags["diff_cache_on"] = report.UseChunkDiffCache ? "true" : "false";
        tags["parallel_skip"] = report.ParallelSkipReason ?? "none";
        tags["output_drive"] = report.OutputDrive;
        tags["session_skip"] = report.SessionSkipReason ?? "none";
        if (report.Hardware is { } hardware)
        {
            tags["cpu_name"] = hardware.CpuName;
            tags["gpu_driver"] = hardware.GpuDriver;
        }

        // Sentry keeps at most MaxMeasurements custom measurements per transaction and drops the rest
        // (it kept the first ten in name order). The most useful numbers go there; every number is
        // also sent as trace data so nothing is lost.
        var numbers = new List<(string Name, double? Value, string Unit)>
        {
            ("total_ms", Math.Round(report.TotalMs, 3), "millisecond"),
            ("effective_fps", Math.Round(effectiveFps, 2), "none"),
            ("total_frames", report.TotalFrames, "none"),
            ("skipped_frames", report.SkippedFrames, "none"),
            ("render_ms", report.RenderMs, "millisecond"),
            ("transfer_ms", report.TransferMs, "millisecond"),
            ("encode_wait_ms", report.EncodeWaitMs, "millisecond"),
            ("gpu_encode_wait_ms", report.GpuEncodeWaitMs, "millisecond"),
            ("mux_ms", report.MuxMs, "millisecond"),
            ("chunk_hits", report.ChunkHits, "none"),
            ("cache_hits", report.CacheHits, "none"),
            ("chunk_misses", report.ChunkMisses, "none"),
            ("plugin_lane_chunks", report.PluginLaneChunks, "none"),
            ("total_chunks", report.TotalChunks, "none"),
            ("encoder_sessions", report.EncoderSessions, "none"),
            ("mux_audio_ms", report.MuxAudioMs, "millisecond"),
            ("mux_video_ms", report.MuxVideoMs, "millisecond"),
            ("mux_finalize_ms", report.MuxFinalizeMs, "millisecond"),
            ("gpu_render_wait_ms", report.GpuRenderWaitMs, "millisecond"),
            ("gpu_convert_wait_ms", report.GpuConvertWaitMs, "millisecond"),
            ("readback_wait_ms", report.ReadbackWaitMs, "millisecond"),
            ("packet_callback_ms", report.PacketCallbackMs, "millisecond")
        };
        var measurements = new Dictionary<string, Dictionary<string, object>>();
        var traceData = new Dictionary<string, object?>();
        foreach (var (name, value, unit) in numbers)
        {
            if (value is not { } number)
                continue;

            traceData[name] = number;
            if (measurements.Count < MaxMeasurements)
                measurements[name] = CreateMeasurement(number, unit);
        }

        if (report.Hardware is { } hw)
        {
            traceData["ram_gb"] = hw.RamGb;
            traceData["vram_gb"] = hw.GpuVramGb;
        }

        if (report.Project is { } project)
        {
            foreach (var (name, value) in project.ToNumbers())
                traceData[name] = value;
        }

        var exportContext = new Dictionary<string, object?>
        {
            ["width"] = report.Width,
            ["height"] = report.Height,
            ["fps"] = report.Fps,
            ["hz"] = report.Hz,
            ["total_frames"] = report.TotalFrames,
            ["cache_on"] = report.UseItemRenderCache,
            ["diff_cache_on"] = report.UseChunkDiffCache,
            ["render_ms"] = report.RenderMs,
            ["transfer_ms"] = report.TransferMs,
            ["encode_wait_ms"] = report.EncodeWaitMs,
            ["mux_ms"] = report.MuxMs,
            ["mux_audio_ms"] = report.MuxAudioMs,
            ["mux_video_ms"] = report.MuxVideoMs,
            ["mux_finalize_ms"] = report.MuxFinalizeMs,
            ["gpu_render_wait_ms"] = report.GpuRenderWaitMs,
            ["gpu_convert_wait_ms"] = report.GpuConvertWaitMs,
            ["gpu_encode_wait_ms"] = report.GpuEncodeWaitMs,
            ["readback_wait_ms"] = report.ReadbackWaitMs,
            ["packet_callback_ms"] = report.PacketCallbackMs,
            ["output_drive"] = report.OutputDrive,
            ["total_ms"] = Math.Round(report.TotalMs, 3),
            ["effective_fps"] = Math.Round(effectiveFps, 2),
            ["cache_hits"] = report.CacheHits,
            ["cache_bakes"] = report.CacheBakes,
            ["skipped_frames"] = report.SkippedFrames,
            ["chunk_hits"] = report.ChunkHits,
            ["chunk_misses"] = report.ChunkMisses,
            ["plugin_lane_chunks"] = report.PluginLaneChunks,
            ["total_chunks"] = report.TotalChunks,
            ["lane_plugins"] = report.LanePlugins ?? [],
            ["encoder_sessions"] = report.EncoderSessions,
            ["session_skip"] = report.SessionSkipReason
        };

        if (statsUrl is not null)
            EnqueueStats(statsUrl, () => BuildStatsBody(tags, traceData, report.LanePlugins));

        if (sentryDsn is not { } dsn)
            return;

        var traceStatus = report.Status.Contains("error", StringComparison.OrdinalIgnoreCase) ? "internal_error" : "ok";
        EnqueueRawEnvelope(dsn, () => BuildTransactionEnvelope(dsn, $"export.{report.Writer}", report.TotalMs, traceStatus, tags, measurements, traceData, exportContext));
    }

    public static void ReportProbeFailure(D3D12VideoEncoderSession.ProbeSummary probe, VideoInfo videoInfo, MediaFoundationH264Probe.Summary? mfProbe = null)
    {
        var extra = new Dictionary<string, object?>
        {
            ["d3d12_probe"] = new Dictionary<string, object?>
            {
                ["hresult"] = $"0x{probe.HResult:X8}",
                ["validation_flags"] = $"0x{probe.ValidationFlags:X8}",
                ["support_flags"] = $"0x{probe.SupportFlags:X8}",
                ["max_dpb_capacity"] = probe.MaxDpbCapacity,
                ["adapters"] = RedactSensitiveText(probe.Adapters)
            }
        };
        if (mfProbe is { } mf)
        {
            extra["mf_probe"] = new Dictionary<string, object?>
            {
                ["supported"] = mf.Supported,
                ["hresult"] = $"0x{mf.HResult:X8}",
                ["encoder"] = mf.EncoderName,
                ["max_sessions"] = mf.MaxSessions,
                ["reason"] = RedactSensitiveText(mf.Reason)
            };
        }
        var gpuName = string.IsNullOrEmpty(mfProbe?.AdapterName) ? probe.AdapterName : mfProbe.Value.AdapterName;
        ReportWarning("probe", probe.Reason, videoInfo, gpuName, extra);
    }

    public static void ReportWarning(
        string stage,
        string reason,
        VideoInfo? videoInfo = null,
        string? gpuName = null,
        Dictionary<string, object?>? contexts = null)
    {
        if (!CanSendTelemetry())
            return;

        if (Interlocked.Increment(ref _errorEventsSent) > MaxErrorEventsPerProcess)
            return;

        var dsn = ConfiguredDsn.Value!.Value;
        var tags = CreateBaseTags(gpuName, videoInfo?.Width ?? 0, videoInfo?.Height ?? 0, videoInfo?.FPS ?? 0);
        tags["stage"] = stage;
        var message = $"{stage}: {RedactSensitiveText(reason)}";
        EnqueueEnvelope(dsn, "warning", message, null, tags, contexts ?? []);
    }

    public static void ReportException(string stage, Exception exception, VideoInfo? videoInfo = null, string? gpuName = null)
    {
        if (!CanSendTelemetry())
            return;

        if (Interlocked.Increment(ref _errorEventsSent) > MaxErrorEventsPerProcess)
            return;

        var dsn = ConfiguredDsn.Value!.Value;
        var tags = CreateBaseTags(gpuName, videoInfo?.Width ?? 0, videoInfo?.Height ?? 0, videoInfo?.FPS ?? 0);
        tags["stage"] = stage;
        var message = $"{stage}: {exception.GetType().Name}: {RedactSensitiveText(exception.Message)}";
        EnqueueEnvelope(dsn, "error", message, exception, tags, []);
    }

    internal static string FormatReportLine(ExportReport report)
    {
        var effectiveFps = report.TotalMs > 0 ? report.TotalFrames / (report.TotalMs / 1000.0) : 0.0;
        var gpu = string.IsNullOrWhiteSpace(report.GpuName) ? "unknown" : RedactSensitiveText(report.GpuName).Replace('"', '\'');
        return FormattableString.Invariant(
            $"[YMM4 Fast Video Encoder][Report] plugin={PluginVersion} ymm4={Ymm4Version} os={OsBuild} cpu={CpuCores} gpu=\"{gpu}\" writer={report.Writer} status={report.Status} res={report.Width}x{report.Height}@{report.Fps} frames={report.TotalFrames} cache={(report.UseItemRenderCache ? "on" : "off")} diff={(report.UseChunkDiffCache ? "on" : "off")} hits={report.CacheHits} skipped={report.SkippedFrames} chunk_hits={report.ChunkHits} chunk_misses={report.ChunkMisses} total_ms={report.TotalMs:F1} eff_fps={effectiveFps:F1} parallel_skip={report.ParallelSkipReason ?? "none"} lane_chunks={report.PluginLaneChunks}/{report.TotalChunks} sessions={report.EncoderSessions} session_skip={report.SessionSkipReason ?? "none"} drive={report.OutputDrive}");
    }

    internal static bool TryParseDsn(string? rawDsn, out ParsedDsn parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(rawDsn))
            return false;

        if (!Uri.TryCreate(rawDsn.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;

        var userInfo = uri.UserInfo;
        var colonIndex = userInfo.IndexOf(':');
        var publicKey = colonIndex >= 0 ? userInfo[..colonIndex] : userInfo;
        if (string.IsNullOrWhiteSpace(publicKey))
            return false;

        var trimmedPath = uri.AbsolutePath.Trim('/');
        if (string.IsNullOrEmpty(trimmedPath))
            return false;

        var lastSlash = trimmedPath.LastIndexOf('/');
        var prefix = lastSlash >= 0 ? $"/{trimmedPath[..lastSlash]}" : string.Empty;
        var projectId = lastSlash >= 0 ? trimmedPath[(lastSlash + 1)..] : trimmedPath;
        if (string.IsNullOrEmpty(projectId) || !projectId.All(char.IsAsciiDigit))
            return false;

        var authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        var envelopeUrl = $"{uri.Scheme}://{authority}{prefix}/api/{projectId}/envelope/";
        parsed = new ParsedDsn(envelopeUrl, publicKey, rawDsn.Trim());
        return true;
    }

    internal static string RedactSensitiveText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sanitized = text;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            sanitized = sanitized.Replace(userProfile, "[USER_DIR]", StringComparison.OrdinalIgnoreCase);
            var slashProfile = userProfile.Replace('\\', '/');
            if (!string.Equals(slashProfile, userProfile, StringComparison.OrdinalIgnoreCase))
                sanitized = sanitized.Replace(slashProfile, "[USER_DIR]", StringComparison.OrdinalIgnoreCase);
        }

        sanitized = QuotedPathRegex().Replace(sanitized, static m => $"{m.Groups[1].Value}[PATH]{m.Groups[1].Value}");
        sanitized = WindowsPathWithSpacesRegex().Replace(sanitized, "[PATH]");
        sanitized = WindowsPathRegex().Replace(sanitized, "[PATH]");
        sanitized = UncPathRegex().Replace(sanitized, "[PATH]");
        sanitized = UnixHomePathRegex().Replace(sanitized, "[PATH]");

        var userName = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 3)
            sanitized = sanitized.Replace(userName, "[USER]", StringComparison.OrdinalIgnoreCase);

        return sanitized;
    }

    internal static string ClassifyGpuVendor(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName))
            return "unknown";
        if (gpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || gpuName.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || gpuName.Contains("Quadro", StringComparison.OrdinalIgnoreCase)
            || gpuName.Contains("RTX", StringComparison.OrdinalIgnoreCase))
            return "NVIDIA";
        if (gpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || gpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
            return "AMD";
        if (gpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase)
            || gpuName.Contains("Arc", StringComparison.OrdinalIgnoreCase)
            || gpuName.Contains("UHD", StringComparison.OrdinalIgnoreCase)
            || gpuName.Contains("Iris", StringComparison.OrdinalIgnoreCase))
            return "Intel";
        return "other";
    }

    internal static byte[] BuildEnvelope(
        ParsedDsn dsn,
        string level,
        string message,
        Exception? exception,
        Dictionary<string, string> tags,
        Dictionary<string, object?> contexts)
    {
        var eventId = Guid.NewGuid().ToString("N");
        var sentAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        var payloadObject = new Dictionary<string, object?>
        {
            ["event_id"] = eventId,
            ["timestamp"] = sentAt,
            ["platform"] = "csharp",
            ["level"] = level,
            ["release"] = $"ymm4-fast-video-encoder@{PluginVersion}",
            ["environment"] = GetEnvironmentName(),
            ["message"] = new Dictionary<string, object?> { ["formatted"] = RedactSensitiveText(message) },
            ["tags"] = tags
        };

        if (contexts.Count > 0)
            payloadObject["contexts"] = contexts;

        if (exception is not null)
            payloadObject["exception"] = BuildExceptionPayload(exception);

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payloadObject);
        var envelopeHeader = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["event_id"] = eventId,
            ["sent_at"] = sentAt,
            ["dsn"] = dsn.RawDsn
        });
        var itemHeader = FormattableString.Invariant($"{{\"type\":\"event\",\"length\":{payloadBytes.Length}}}");

        using var ms = new MemoryStream(envelopeHeader.Length + itemHeader.Length + payloadBytes.Length + 4);
        var headerBytes = System.Text.Encoding.UTF8.GetBytes($"{envelopeHeader}\n{itemHeader}\n");
        ms.Write(headerBytes);
        ms.Write(payloadBytes);
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    internal static byte[] BuildTransactionEnvelope(
        ParsedDsn dsn,
        string transactionName,
        double durationMs,
        string traceStatus,
        Dictionary<string, string> tags,
        Dictionary<string, Dictionary<string, object>> measurements,
        Dictionary<string, object?> traceData,
        Dictionary<string, object?> exportContext)
    {
        var eventId = Guid.NewGuid().ToString("N");
        var traceId = Guid.NewGuid().ToString("N");
        var spanId = Guid.NewGuid().ToString("N")[..16];
        var now = DateTimeOffset.UtcNow;
        var sentAt = now.ToString("O", CultureInfo.InvariantCulture);
        var endTimestamp = now.ToUnixTimeMilliseconds() / 1000.0;
        var startTimestamp = endTimestamp - Math.Max(0.0, durationMs) / 1000.0;
        var release = $"ymm4-fast-video-encoder@{PluginVersion}";
        var environment = GetEnvironmentName();

        var payloadObject = new Dictionary<string, object?>
        {
            ["event_id"] = eventId,
            ["type"] = "transaction",
            ["transaction"] = transactionName,
            ["platform"] = "csharp",
            ["release"] = release,
            ["environment"] = environment,
            ["start_timestamp"] = startTimestamp,
            ["timestamp"] = endTimestamp,
            ["tags"] = tags,
            ["measurements"] = measurements,
            ["spans"] = Array.Empty<object>(),
            ["contexts"] = new Dictionary<string, object?>
            {
                ["trace"] = new Dictionary<string, object?>
                {
                    ["trace_id"] = traceId,
                    ["span_id"] = spanId,
                    ["op"] = "video.export",
                    ["status"] = traceStatus,
                    ["data"] = traceData
                },
                ["export"] = exportContext
            }
        };

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payloadObject);
        var envelopeHeader = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["event_id"] = eventId,
            ["sent_at"] = sentAt,
            ["dsn"] = dsn.RawDsn,
            ["trace"] = new Dictionary<string, string>
            {
                ["trace_id"] = traceId,
                ["public_key"] = dsn.PublicKey,
                ["release"] = release,
                ["environment"] = environment,
                ["transaction"] = transactionName
            }
        });
        var itemHeader = FormattableString.Invariant($"{{\"type\":\"transaction\",\"length\":{payloadBytes.Length}}}");

        using var ms = new MemoryStream(envelopeHeader.Length + itemHeader.Length + payloadBytes.Length + 4);
        var headerBytes = System.Text.Encoding.UTF8.GetBytes($"{envelopeHeader}\n{itemHeader}\n");
        ms.Write(headerBytes);
        ms.Write(payloadBytes);
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    private static Dictionary<string, object> CreateMeasurement(object value, string unit)
        => new() { ["value"] = value, ["unit"] = unit };

    private static Dictionary<string, object?> BuildExceptionPayload(Exception exception)
    {
        var values = new List<Dictionary<string, object?>>();
        var current = exception;
        var depth = 0;
        while (current is not null && depth < 4)
        {
            var frames = ExtractStackFrames(current);
            var item = new Dictionary<string, object?>
            {
                ["type"] = current.GetType().FullName ?? current.GetType().Name,
                ["value"] = RedactSensitiveText(current.Message)
            };
            if (frames.Count > 0)
                item["stacktrace"] = new Dictionary<string, object?> { ["frames"] = frames };
            values.Add(item);
            current = current.InnerException;
            depth++;
        }

        values.Reverse();
        return new Dictionary<string, object?> { ["values"] = values };
    }

    private static List<Dictionary<string, object?>> ExtractStackFrames(Exception exception)
    {
        var frames = new List<Dictionary<string, object?>>();
        var trace = new StackTrace(exception, fNeedFileInfo: true);
        var stackFrames = trace.GetFrames();
        for (var i = stackFrames.Length - 1; i >= 0; i--)
        {
            var sf = stackFrames[i];
            var method = sf.GetMethod();
            if (method is null)
                continue;

            var declaringType = method.DeclaringType?.FullName;
            var function = declaringType is not null ? $"{declaringType}.{method.Name}" : method.Name;
            var entry = new Dictionary<string, object?>
            {
                ["function"] = function,
                ["in_app"] = declaringType?.StartsWith("YMM4FastVideoEncoder.", StringComparison.Ordinal) == true
            };
            var fileName = sf.GetFileName();
            if (!string.IsNullOrEmpty(fileName))
                entry["filename"] = Path.GetFileName(fileName);
            var lineNumber = sf.GetFileLineNumber();
            if (lineNumber > 0)
                entry["lineno"] = lineNumber;
            frames.Add(entry);
        }

        return frames;
    }

    private static Dictionary<string, string> CreateBaseTags(string? gpuName, int width, int height, int fps)
    {
        var tags = new Dictionary<string, string>
        {
            ["gpu_vendor"] = ClassifyGpuVendor(gpuName),
            ["os_build"] = OsBuild,
            ["cpu_cores"] = CpuCores,
            ["plugin_version"] = PluginVersion,
            ["ymm4_version"] = Ymm4Version
        };
        if (!string.IsNullOrWhiteSpace(gpuName))
            tags["gpu_name"] = RedactSensitiveText(gpuName);
        if (width > 0 && height > 0)
            tags["resolution"] = FormattableString.Invariant($"{width}x{height}");
        if (fps > 0)
            tags["fps"] = fps.ToString(CultureInfo.InvariantCulture);
        return tags;
    }

    private static void EnqueueEnvelope(
        ParsedDsn dsn,
        string level,
        string message,
        Exception? exception,
        Dictionary<string, string> tags,
        Dictionary<string, object?> contexts)
        => EnqueueRawEnvelope(dsn, () => BuildEnvelope(dsn, level, message, exception, tags, contexts));

    private static void EnqueueRawEnvelope(ParsedDsn dsn, Func<byte[]> buildPayload)
    {
        byte[] body;
        try
        {
            body = buildPayload();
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
                using var request = new HttpRequestMessage(HttpMethod.Post, dsn.EnvelopeUrl);
                request.Headers.TryAddWithoutValidation(
                    "X-Sentry-Auth",
                    $"Sentry sentry_version=7, sentry_client=ymm4-fve/{PluginVersion}, sentry_key={dsn.PublicKey}");
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-sentry-envelope");
                using var response = await Client.SendAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message);
            }
        }));
    }

    // Keeps every unfinished send, not just the newest, so Flush at exit waits for both the Sentry
    // event and the stats post of the same export.
    private static void TrackSend(Task task)
    {
        lock (SendLock)
        {
            var previous = _lastSendTask;
            Volatile.Write(ref _lastSendTask, previous is { IsCompleted: false } ? Task.WhenAll(previous, task) : task);
        }
    }

    private static bool CanSendTelemetry()
        => FastVideoEncoderSettings.Default.SendAnonymousTelemetry && ConfiguredDsn.Value is not null;

    private static ParsedDsn? ResolveDsn()
    {
        var attrDsn = typeof(FastVideoEncoderPlugin).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(static a => a.Key == "SentryDsn")?.Value;
        if (TryParseDsn(attrDsn, out var parsed))
            return parsed;

        var envDsn = Environment.GetEnvironmentVariable("FVE_SENTRY_DSN");
        return TryParseDsn(envDsn, out parsed) ? parsed : null;
    }

    private static string ResolveVersion(Assembly assembly)
    {
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
            return info;

        return assembly.GetName().Version?.ToString() ?? "0.0.0";
    }

    private static string GetEnvironmentName()
    {
#if DEBUG
        return "debug";
#else
        return "release";
#endif
    }

    [GeneratedRegex(@"([""'])(?:[A-Za-z]:[\\/]|\\\\|/(?:Users|home)/)[^""'\r\n]+?\1", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedPathRegex();

    [GeneratedRegex(@"(?:[A-Za-z]:[\\/]|\\\\)(?:[^<>|""'\r\n:;?*\\/]+[\\/])+[^<>|""'\r\n:;?*\s\\/]+\.[A-Za-z0-9]{1,8}", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPathWithSpacesRegex();

    [GeneratedRegex(@"[A-Za-z]:[\\/][^\s""'<>|,;\)\]]+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"\\\\[^\s""'<>|,;\)\]]+", RegexOptions.CultureInvariant)]
    private static partial Regex UncPathRegex();

    [GeneratedRegex(@"/(?:Users|home)/[^\s""'<>|,;\)\]]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnixHomePathRegex();
}
