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
        Mux
    }

    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly TimeSpan?[] _stages = new TimeSpan?[Enum.GetValues<Stage>().Length];
    private readonly Lock _gate = new();

    public void Add(Stage stage, TimeSpan elapsed)
    {
        lock (_gate)
        {
            var index = (int)stage;
            _stages[index] = _stages[index].GetValueOrDefault() + elapsed;
        }
    }

    public void WriteLog(string status)
    {
        var total = Stopwatch.GetElapsedTime(_startedAt);
        string message;
        lock (_gate)
        {
            var render = Format(_stages[(int)Stage.Render]);
            var transfer = Format(_stages[(int)Stage.Transfer]);
            var encodeWait = Format(_stages[(int)Stage.EncodeWait]);
            var mux = Format(_stages[(int)Stage.Mux]);
            message = FormattableString.Invariant($"[YMM4 Fast Video Encoder][Timing] writer={writer} status={status} width={videoInfo.Width} height={videoInfo.Height} fps={videoInfo.FPS} render_ms={render} transfer_ms={transfer} encode_wait_ms={encodeWait} mux_ms={mux} total_ms={Format(total)}");
        }

        Log.Default.Write(message);
    }

    private static string Format(TimeSpan? elapsed)
        => elapsed?.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture) ?? "na";
}
