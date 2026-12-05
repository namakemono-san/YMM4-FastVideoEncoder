using System.Diagnostics;
using System.Globalization;
using YMM4FastVideoEncoder.Core.Telemetry;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core;

internal sealed class ExportTiming(string writer, VideoInfo videoInfo, string gpuName = "", string outputPath = "")
{
    public enum Stage
    {
        Render,
        Transfer,
        EncodeWait,
        Mux,
        MuxAudio,
        MuxVideo,
        MuxFinalize
    }

    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly TimeSpan?[] _stages = new TimeSpan?[Enum.GetValues<Stage>().Length];
    private readonly Lock _gate = new();

    public string GpuName { get; } = gpuName;

    public string OutputDrive { get; } = OutputDriveProbe.Describe(outputPath);

    public string? ParallelSkipReason { get; set; }

    public int EncoderSessions { get; init; }

    public string? SessionSkipReason { get; init; }

    public int PluginLaneChunks { get; private set; }

    public int TotalChunks { get; private set; }

    public IReadOnlyList<string> LanePlugins { get; private set; } = [];

    public void SetPluginLane(int laneChunks, int totalChunks, IReadOnlyList<string> lanePlugins)
    {
        PluginLaneChunks = laneChunks;
        TotalChunks = totalChunks;
        LanePlugins = lanePlugins;
    }

    public void Add(Stage stage, TimeSpan elapsed)
    {
        lock (_gate)
        {
            var index = (int)stage;
            _stages[index] = _stages[index].GetValueOrDefault() + elapsed;
        }
    }

    public void AddMux(Stage part, TimeSpan elapsed)
    {
        lock (_gate)
        {
            _stages[(int)Stage.Mux] = _stages[(int)Stage.Mux].GetValueOrDefault() + elapsed;
            _stages[(int)part] = _stages[(int)part].GetValueOrDefault() + elapsed;
        }
    }

    public void WriteLog(
        string status,
        int totalFrames = 0,
        bool useItemRenderCache = false,
        bool useChunkDiffCache = false,
        long cacheHits = 0,
        long cacheBakes = 0,
        long skippedFrames = 0,
        long chunkHits = 0,
        long chunkMisses = 0)
    {
        var total = Stopwatch.GetElapsedTime(_startedAt);
        TimeSpan? renderSpan;
        TimeSpan? transferSpan;
        TimeSpan? encodeWaitSpan;
        TimeSpan? muxSpan;
        TimeSpan? muxAudioSpan;
        TimeSpan? muxVideoSpan;
        TimeSpan? muxFinalizeSpan;
        lock (_gate)
        {
            renderSpan = _stages[(int)Stage.Render];
            transferSpan = _stages[(int)Stage.Transfer];
            encodeWaitSpan = _stages[(int)Stage.EncodeWait];
            muxSpan = _stages[(int)Stage.Mux];
            muxAudioSpan = _stages[(int)Stage.MuxAudio];
            muxVideoSpan = _stages[(int)Stage.MuxVideo];
            muxFinalizeSpan = _stages[(int)Stage.MuxFinalize];
        }

        var message = FormattableString.Invariant(
            $"[YMM4 Fast Video Encoder][Timing] writer={writer} status={status} width={videoInfo.Width} height={videoInfo.Height} fps={videoInfo.FPS} render_ms={Format(renderSpan)} transfer_ms={Format(transferSpan)} encode_wait_ms={Format(encodeWaitSpan)} mux_ms={Format(muxSpan)} mux_audio_ms={Format(muxAudioSpan)} mux_video_ms={Format(muxVideoSpan)} mux_finalize_ms={Format(muxFinalizeSpan)} drive={OutputDrive} total_ms={Format(total)} parallel_skip={ParallelSkipReason ?? "none"} sessions={EncoderSessions} session_skip={SessionSkipReason ?? "none"} lane_chunks={PluginLaneChunks}/{TotalChunks}");
        Log.Default.Write(message);

        SentryReporter.ReportExportSummary(new SentryReporter.ExportReport(
            writer,
            status,
            GpuName,
            videoInfo.Width,
            videoInfo.Height,
            videoInfo.FPS,
            videoInfo.Hz,
            totalFrames,
            useItemRenderCache,
            useChunkDiffCache,
            ToRoundedMs(renderSpan),
            ToRoundedMs(transferSpan),
            ToRoundedMs(encodeWaitSpan),
            ToRoundedMs(muxSpan),
            total.TotalMilliseconds,
            cacheHits,
            cacheBakes,
            skippedFrames,
            chunkHits,
            chunkMisses,
            ParallelSkipReason,
            PluginLaneChunks,
            TotalChunks,
            LanePlugins,
            ToRoundedMs(muxAudioSpan),
            ToRoundedMs(muxVideoSpan),
            ToRoundedMs(muxFinalizeSpan),
            OutputDrive,
            EncoderSessions,
            SessionSkipReason));
    }

    private static string Format(TimeSpan? elapsed)
        => elapsed?.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture) ?? "na";

    private static double? ToRoundedMs(TimeSpan? elapsed)
        => elapsed is { } value ? Math.Round(value.TotalMilliseconds, 3) : null;
}
