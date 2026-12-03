using System.Diagnostics;
using System.Globalization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core;

internal sealed class ExportTiming(string writer, VideoInfo videoInfo)
{
    public enum Stage
    {
        Render,
        Transfer,
        EncodeWait,
        Mux,
    }

    private readonly long startedAt = Stopwatch.GetTimestamp();
    private readonly TimeSpan?[] stages = new TimeSpan?[Enum.GetValues<Stage>().Length];
    private readonly Lock gate = new();

    public void Add(Stage stage, TimeSpan elapsed)
    {
        lock (gate)
        {
            var index = (int)stage;
            stages[index] = stages[index].GetValueOrDefault() + elapsed;
        }
    }

    public void WriteLog(string status)
    {
        var total = Stopwatch.GetElapsedTime(startedAt);
        string message;
        lock (gate)
        {
            var render = Format(stages[(int)Stage.Render]);
            var transfer = Format(stages[(int)Stage.Transfer]);
            var encodeWait = Format(stages[(int)Stage.EncodeWait]);
            var mux = Format(stages[(int)Stage.Mux]);
            message = FormattableString.Invariant($"[YMM4 Fast Video Encoder][Timing] writer={writer} status={status} width={videoInfo.Width} height={videoInfo.Height} fps={videoInfo.FPS} render_ms={render} transfer_ms={transfer} encode_wait_ms={encodeWait} mux_ms={mux} total_ms={Format(total)}");
        }

        Log.Default.Write(message);
    }

    private static string Format(TimeSpan? elapsed)
        => elapsed?.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture) ?? "na";
}
