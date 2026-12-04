using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using YukkuriMovieMaker.Commons;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal sealed class FfmpegAacAudioBridge : IDisposable
{
    private readonly Process _process;
    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private readonly Task _readerTask;
    private readonly Task _stderrTask;
    private readonly Queue<string> _stderrLines = new();
    private readonly Lock _stderrLock = new();
    private byte[] _pcmBytes = [];
    private volatile Exception? _readerException;
    private bool _completed;
    private bool _disposed;

    private FfmpegAacAudioBridge(Process process, Action<byte[], uint, uint> onAacFrame)
    {
        _process = process;
        _stdin = process.StandardInput.BaseStream;
        _stdout = process.StandardOutput.BaseStream;
        _stderrTask = Task.Run(ReadStderrAsync);
        _readerTask = Task.Run(() => RunReaderAsync(onAacFrame));
    }

    public static bool TryFindFfmpegExe(out string exePath)
    {
        var userPath = Path.Combine(AppDirectories.UserResourceDirectory, "ffmpeg", "ffmpeg.exe");
        if (File.Exists(userPath))
        {
            exePath = userPath;
            return true;
        }

        var bundledPath = Path.Combine(AppDirectories.ResourceDirectory, "bin", "x64", "ffmpeg", "ffmpeg.exe");
        if (File.Exists(bundledPath))
        {
            exePath = bundledPath;
            return true;
        }

        exePath = string.Empty;
        return false;
    }

    public static FfmpegAacAudioBridge Start(int sampleRate, int channels, int bitrateKbps, Action<byte[], uint, uint> onAacFrame)
    {
        if (!TryFindFfmpegExe(out var exePath))
            throw new FileNotFoundException("Bundled ffmpeg.exe was not found for AAC audio encoding.");

        var args = $"-probesize 32 -analyzeduration 0 -f s16le -ar {sampleRate} -ac {channels} -i pipe:0 -c:a aac -b:a {bitrateKbps}k -f adts -flush_packets 1 pipe:1";
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(exePath, args)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Failed to start bundled ffmpeg.exe for AAC audio encoding.");
        }
        catch
        {
            process.Dispose();
            throw;
        }

        return new FfmpegAacAudioBridge(process, onAacFrame);
    }

    public void WriteFloatSamples(float[] samples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.Length == 0)
            return;

        ThrowIfReaderFaulted();

        var requiredBytes = samples.Length * sizeof(short);
        if (_pcmBytes.Length < requiredBytes)
            _pcmBytes = new byte[requiredBytes];

        ConvertFloatToPcm16(samples, _pcmBytes.AsSpan(0, requiredBytes));

        try
        {
            _stdin.Write(_pcmBytes, 0, requiredBytes);
        }
        catch (IOException ex)
        {
            ThrowIfReaderFaulted();
            throw new InvalidOperationException($"FFmpeg AAC audio pipe write failed: {GetStderrSummary()}", ex);
        }
    }

    public void Complete()
    {
        if (_disposed || _completed)
            return;

        _completed = true;
        try
        {
            _stdin.Flush();
            _stdin.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }

        if (!_readerTask.Wait(TimeSpan.FromSeconds(15)))
        {
            TryKillProcess();
            TryDisposeStream(_stdout);
            WaitBounded(_readerTask, TimeSpan.FromSeconds(2));
            throw new TimeoutException($"FFmpeg AAC audio reader timed out: {GetStderrSummary()}");
        }

        if (!_process.WaitForExit(10_000))
        {
            TryKillProcess();
            throw new TimeoutException($"FFmpeg AAC audio encoder did not exit in time: {GetStderrSummary()}");
        }

        WaitBounded(_stderrTask, TimeSpan.FromSeconds(3));
        ThrowIfReaderFaulted();

        if (_process.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg AAC audio encoder exited with code {_process.ExitCode}: {GetStderrSummary()}");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try
        {
            if (!_completed)
            {
                _completed = true;
                TryDisposeStream(_stdin);
                TryKillProcess();
            }

            TryDisposeStream(_stdout);
            WaitBounded(_readerTask, TimeSpan.FromSeconds(3));
            WaitBounded(_stderrTask, TimeSpan.FromSeconds(1));
        }
        finally
        {
            _process.Dispose();
        }
    }

    internal static void ConvertFloatToPcm16(ReadOnlySpan<float> samples, Span<byte> dest)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            short pcm;
            if (!float.IsFinite(s))
                pcm = 0;
            else if (s >= 1.0f)
                pcm = short.MaxValue;
            else if (s <= -1.0f)
                pcm = short.MinValue;
            else
                pcm = (short)Math.Clamp((int)MathF.Round(s * 32767.0f), short.MinValue, short.MaxValue);

            BinaryPrimitives.WriteInt16LittleEndian(dest.Slice(i * 2, 2), pcm);
        }
    }

    internal static async Task ReadAdtsStreamAsync(Stream stream, Action<byte[], uint, uint> onAacFrame)
    {
        var header = new byte[7];
        var crc = new byte[2];
        var payload = new byte[8192];
        while (true)
        {
            var headerRead = await ReadExactAsync(stream, header, 7).ConfigureAwait(false);
            if (headerRead == 0)
                break;
            if (headerRead < 7)
                throw new InvalidDataException("Truncated ADTS header from FFmpeg AAC encoder.");

            if (header[0] != 0xFF || (header[1] & 0xF0) != 0xF0)
                throw new InvalidDataException("Invalid ADTS syncword from FFmpeg AAC encoder.");

            var hasCrc = (header[1] & 0x01) == 0;
            var headerLength = hasCrc ? 9 : 7;
            var frameLength = ((header[3] & 0x03) << 11) | (header[4] << 3) | ((header[5] & 0xE0) >> 5);
            var payloadLength = frameLength - headerLength;
            if (payloadLength <= 0)
                throw new InvalidDataException($"Invalid ADTS frame length ({frameLength}).");

            if (hasCrc && await ReadExactAsync(stream, crc, 2).ConfigureAwait(false) < 2)
                throw new InvalidDataException("Truncated ADTS CRC from FFmpeg AAC encoder.");

            if (payload.Length < payloadLength)
                payload = new byte[payloadLength];

            if (await ReadExactAsync(stream, payload, payloadLength).ConfigureAwait(false) < payloadLength)
                throw new InvalidDataException("Truncated ADTS payload from FFmpeg AAC encoder.");

            var rawBlocks = (header[6] & 0x03) + 1;
            var sampleFrames = (uint)(1024 * rawBlocks);
            onAacFrame(payload, (uint)payloadLength, sampleFrames);
        }
    }

    private async Task RunReaderAsync(Action<byte[], uint, uint> onAacFrame)
    {
        try
        {
            await ReadAdtsStreamAsync(_stdout, onAacFrame).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _readerException = ex;
                TryKillProcess();
            }
        }
    }

    private async Task ReadStderrAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                using (_stderrLock.EnterScope())
                {
                    _stderrLines.Enqueue(line);
                    while (_stderrLines.Count > 20)
                        _stderrLines.Dequeue();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, count - total)).ConfigureAwait(false);
            if (read == 0)
                return total;
            total += read;
        }
        return total;
    }

    private void ThrowIfReaderFaulted()
    {
        if (_readerException is { } ex)
            throw new InvalidOperationException($"FFmpeg AAC audio encoder failed: {ex.Message}", ex);
    }

    private string GetStderrSummary()
    {
        using (_stderrLock.EnterScope())
        {
            return _stderrLines.Count == 0 ? "no stderr output" : string.Join(" | ", _stderrLines);
        }
    }

    private static void TryDisposeStream(Stream stream)
    {
        try
        {
            stream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    private static void WaitBounded(Task task, TimeSpan timeout)
    {
        try
        {
            task.Wait(timeout);
        }
        catch (Exception ex) when (ex is AggregateException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private void TryKillProcess()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }
}
