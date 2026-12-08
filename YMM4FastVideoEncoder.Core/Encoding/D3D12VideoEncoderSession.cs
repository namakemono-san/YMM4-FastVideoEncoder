using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YMM4FastVideoEncoder.Core.Settings;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal sealed class D3D12VideoEncoderSession : IVideoEncoderSession
{
    internal readonly record struct ProbeSummary(
        bool Supported,
        string AdapterName,
        string Reason,
        int HResult = 0,
        uint ValidationFlags = 0,
        uint SupportFlags = 0,
        uint MaxDpbCapacity = 0,
        string Adapters = "");

    internal readonly record struct VideoEncodingParameters(
        ulong TargetBitrate,
        ulong PeakBitrate,
        uint Qp,
        uint RateControlFlag);

    private readonly Lock _nativeAudioLock = new();
    private nint _handle;
    private FfmpegAacAudioBridge? _audioBridge;
    private bool _finalized;
    private bool _disposed;

    public EncoderBackend Backend { get; }

    private D3D12VideoEncoderSession(nint handle, EncoderBackend backend)
    {
        _handle = handle;
        Backend = backend;
    }

    public static ulong ComputeTargetBitrate(int width, int height, int fps)
    {
        var safeW = Math.Max(2, width);
        var safeH = Math.Max(2, height);
        var safeFps = Math.Max(1, fps);
        var pixelsPerSecond = (double)safeW * safeH * safeFps;
        var estimated = (ulong)(pixelsPerSecond * 0.10);
        return Math.Clamp(estimated, 2_000_000UL, 50_000_000UL);
    }

    public static VideoEncodingParameters ResolveVideoEncodingParameters(VideoInfo videoInfo)
    {
        var settings = FastVideoEncoderSettings.Default;
        var autoTarget = ComputeTargetBitrate(videoInfo.Width, videoInfo.Height, Math.Max(1, videoInfo.FPS));
        if (settings.VideoBitRateMode == FveVideoBitRateMode.Auto)
            return new VideoEncodingParameters(autoTarget, autoTarget + autoTarget / 2UL, 20u, NativeEncoderInterop.FveRcModeVbr);

        var customTarget = (ulong)Math.Clamp(settings.VideoBitrateKbps, 500, 100_000) * 1000UL;
        return settings.VideoBitRateControlMode switch
        {
            FveVideoBitRateControlMode.Cbr => new VideoEncodingParameters(customTarget, customTarget, 20u, NativeEncoderInterop.FveRcModeCbr),
            FveVideoBitRateControlMode.Quality => new VideoEncodingParameters(autoTarget, autoTarget + autoTarget / 2UL, MapQualityToQp(settings.VideoQuality), NativeEncoderInterop.FveRcModeCqp),
            _ => new VideoEncodingParameters(customTarget, customTarget + customTarget / 2UL, 20u, NativeEncoderInterop.FveRcModeVbr)
        };
    }

    public static uint MapQualityToQp(int quality)
    {
        var clamped = Math.Clamp(quality, 1, 100);
        return (uint)Math.Clamp((int)Math.Round(45.0 - (clamped - 1) * 35.0 / 99.0), 10, 45);
    }

    public static int ResolveAudioBitrateKbps() => FastVideoEncoderSettings.Default.AudioBitRate switch
    {
        FveAudioBitRate.Kb32 => 32,
        FveAudioBitRate.Kb96 => 96,
        FveAudioBitRate.Kb128 => 128,
        FveAudioBitRate.Kb160 => 160,
        FveAudioBitRate.Kb192 => 192,
        FveAudioBitRate.Kb256 => 256,
        FveAudioBitRate.Kb320 => 320,
        FveAudioBitRate.Kb384 => 384,
        FveAudioBitRate.Kb512 => 512,
        FveAudioBitRate.Kb576 => 576,
        _ => 192
    };

    public static bool IsSupportedAacSampleRate(int sampleRate) => sampleRate is
        0 or 8000 or 11025 or 12000 or 16000 or 22050 or 24000 or 32000 or 44100 or 48000 or 64000 or 88200 or 96000;

    public static bool NeedsFfmpegAac(int sampleRate, int audioBitrateKbps)
        => sampleRate > 0
            && (sampleRate is not (44100 or 48000)
                || audioBitrateKbps is not (96 or 128 or 160 or 192));

    internal const int MinimumD3D12VideoEncodeBuild = 22000;

    public static ProbeSummary Probe(VideoInfo videoInfo, nint device = 0, string? skipReason = null, FveVideoCodec codec = FveVideoCodec.H264)
    {
        var adapters = TryGetAdapterNames();
        var osVersion = Environment.OSVersion.Version;
        if (skipReason is null && osVersion.Build < MinimumD3D12VideoEncodeBuild)
            skipReason = $"D3D12 Video Encode requires Windows 11 (OS build {osVersion.Build})";
        if (skipReason is not null)
            return new ProbeSummary(false, adapters, skipReason, Adapters: adapters);

        try
        {
            var fps = Math.Max(1, videoInfo.FPS);
            var w = (uint)Math.Max(0, videoInfo.Width);
            var h = (uint)Math.Max(0, videoInfo.Height);
            var hr = codec == FveVideoCodec.Hevc
                ? NativeEncoderInterop.FveProbeD3D12Hevc(device, w, h, (uint)fps, 1u, out var result)
                : NativeEncoderInterop.FveProbeD3D12H264(device, w, h, (uint)fps, 1u, out result);
            var adapterName = result.GetAdapterName();
            if (hr >= 0 && result.Supported != 0)
                return new ProbeSummary(true, adapterName, string.Empty, hr, result.ValidationFlags, result.SupportFlags, result.MaxDpbCapacity, adapters);

            var detail = NativeEncoderInterop.GetLastErrorMessage();
            var reason = string.IsNullOrEmpty(detail) ? $"HRESULT=0x{hr:X8}" : detail;
            return new ProbeSummary(false, string.IsNullOrEmpty(adapterName) ? adapters : adapterName, reason, hr, result.ValidationFlags, result.SupportFlags, result.MaxDpbCapacity, adapters);
        }
        catch (Exception ex)
        {
            return new ProbeSummary(false, adapters, ex.Message, Adapters: adapters);
        }
    }

    private static string TryGetAdapterNames()
    {
        try
        {
            return NativeEncoderInterop.GetAdapterNames();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public static D3D12VideoEncoderSession Create(string outputPath, VideoInfo videoInfo, EncoderBackend backend, nint device = 0)
    {
        var fps = Math.Max(1, videoInfo.FPS);
        var videoParams = ResolveVideoEncodingParameters(videoInfo);
        var audioBitrateKbps = ResolveAudioBitrateKbps();
        var useFfmpegAac = NeedsFfmpegAac(videoInfo.Hz, audioBitrateKbps);
        var gopLength = (uint)Math.Clamp(fps * 2, 30, 120);
        var pathPtr = Marshal.StringToHGlobalUni(outputPath);
        nint created = 0;
        D3D12VideoEncoderSession? session = null;
        try
        {
            var config = new NativeEncoderInterop.FveEncoderConfig
            {
                TargetBitrate = videoParams.TargetBitrate,
                PeakBitrate = videoParams.PeakBitrate,
                D3D11Device = device,
                OutputPath = pathPtr,
                Width = (uint)videoInfo.Width,
                Height = (uint)videoInfo.Height,
                FpsNum = (uint)fps,
                FpsDen = 1u,
                AudioSampleRate = videoInfo.Hz > 0 ? (uint)videoInfo.Hz : 0u,
                AudioChannels = videoInfo.Hz > 0 ? 2u : 0u,
                AudioBitrate = (uint)audioBitrateKbps * 1000u,
                GopLength = gopLength,
                Qp = videoParams.Qp,
                Flags = videoParams.RateControlFlag
                    | (useFfmpegAac ? NativeEncoderInterop.FveFlagAudioAacPassthrough : 0u)
                    | backend.CodecFlag
            };

            var hr = backend switch
            {
                EncoderBackend.D3D12H264 or EncoderBackend.D3D12Hevc => NativeEncoderInterop.FveCreateD3D12H264Encoder(in config, out created),
                EncoderBackend.MediaFoundationH264 or EncoderBackend.MediaFoundationHevc => NativeEncoderInterop.FveCreateMfH264Encoder(in config, out created),
                EncoderBackend.FallbackPlugin => throw new ArgumentException("A fallback plugin is not a native encoder backend.", nameof(backend))
            };
            if (hr < 0 || created == 0)
            {
                var detail = NativeEncoderInterop.GetLastErrorMessage();
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(detail)
                        ? $"Failed to initialize {backend.DisplayName} encoder (0x{hr:X8})"
                        : $"Failed to initialize {backend.DisplayName} encoder: {detail}");
            }

            session = new D3D12VideoEncoderSession(created, backend);
            created = 0;

            if (useFfmpegAac)
                session._audioBridge = FfmpegAacAudioBridge.Start(videoInfo.Hz, 2, audioBitrateKbps, session.WriteAacFrame);

            var result = session;
            session = null;
            return result;
        }
        finally
        {
            session?.Dispose();
            if (created != 0)
                NativeEncoderInterop.FveDestroyEncoder(created);
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    public void EncodeGpuTexture(ID3D11Texture2D texture, bool reusePreviousInput)
    {
        ThrowIfDisposed();
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(_handle, texture.NativePointer, reusePreviousInput ? 1 : 0);
        ThrowIfVideoFailed(hr, "frame encode");
    }

    public void EncodeDuplicateFrame()
    {
        ThrowIfDisposed();
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(_handle, 0, 1);
        ThrowIfVideoFailed(hr, "duplicate frame encode");
    }

    public void EncodeBgraBuffer(byte[] bgraPixels, int stride, bool reusePreviousInput)
    {
        ThrowIfDisposed();
        var hr = NativeEncoderInterop.FveEncodeBgraBuffer(_handle, bgraPixels, (uint)stride, reusePreviousInput ? 1 : 0);
        ThrowIfVideoFailed(hr, "buffer encode");
    }

    public void WriteAudio(float[] samples)
    {
        ThrowIfDisposed();
        if (samples.Length == 0)
            return;

        if (_audioBridge is not null)
        {
            _audioBridge.WriteFloatSamples(samples);
            return;
        }

        var hr = NativeEncoderInterop.FveWriteAudioFloat(_handle, samples, (uint)samples.Length);
        ThrowIfFailed(hr, "Write audio");
    }

    private void WriteAacFrame(byte[] data, uint size, uint sampleFrames)
    {
        using (_nativeAudioLock.EnterScope())
        {
            if (_disposed || _finalized || _handle == 0)
                return;

            var writeHr = NativeEncoderInterop.FveWriteAudioAac(_handle, data, size, sampleFrames);
            ThrowIfFailed(writeHr, "Write AAC audio");
        }
    }

    public void FinalizeOutput()
    {
        if (_disposed || _finalized || _handle == 0)
            return;

        _audioBridge?.Complete();
        using (_nativeAudioLock.EnterScope())
        {
            if (_disposed || _finalized || _handle == 0)
                return;

            _finalized = true;
            var hr = NativeEncoderInterop.FveFinalizeEncoder(_handle);
            ThrowIfFailed(hr, "MP4 finalize");
        }
    }

    public void Dispose()
    {
        nint local;
        bool shouldFinalize;
        FfmpegAacAudioBridge? bridge;
        using (_nativeAudioLock.EnterScope())
        {
            if (_disposed)
                return;

            _disposed = true;
            bridge = _audioBridge;
            _audioBridge = null;
            local = _handle;
            _handle = 0;
            shouldFinalize = !_finalized;
            _finalized = true;
        }

        bridge?.Dispose();
        if (local == 0)
            return;

        try
        {
            if (shouldFinalize)
                _ = NativeEncoderInterop.FveFinalizeEncoder(local);
        }
        finally
        {
            NativeEncoderInterop.FveDestroyEncoder(local);
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    private void ThrowIfVideoFailed(int hr, string operation)
    {
        if (hr >= 0)
            return;

        ThrowIfFailed(hr, $"{Backend.ShortName} {operation}");
    }

    private static void ThrowIfFailed(int hr, string operation)
    {
        if (hr >= 0)
            return;

        var detail = NativeEncoderInterop.GetLastErrorMessage();
        throw new InvalidOperationException(
            string.IsNullOrEmpty(detail)
                ? $"{operation} failed (0x{hr:X8})"
                : $"{operation} failed: {detail}");
    }
}
