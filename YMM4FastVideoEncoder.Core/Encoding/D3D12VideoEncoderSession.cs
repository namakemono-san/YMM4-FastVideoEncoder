using System.Runtime.InteropServices;
using Vortice.Direct3D11;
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
        uint MaxDpbCapacity = 0);

    private nint _handle;
    private bool _finalized;
    private bool _disposed;

    public EncoderBackend Backend { get; }

    private D3D12VideoEncoderSession(nint handle, EncoderBackend.D3D12H264 backend)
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

    public static ProbeSummary Probe(VideoInfo videoInfo, nint device = 0)
    {
        try
        {
            var fps = Math.Max(1, videoInfo.FPS);
            var hr = NativeEncoderInterop.FveProbeD3D12H264(
                device,
                (uint)Math.Max(0, videoInfo.Width),
                (uint)Math.Max(0, videoInfo.Height),
                (uint)fps,
                1u,
                out var result);
            var adapterName = result.GetAdapterName();
            if (hr >= 0 && result.Supported != 0)
                return new ProbeSummary(true, adapterName, string.Empty, hr, result.ValidationFlags, result.SupportFlags, result.MaxDpbCapacity);

            var detail = NativeEncoderInterop.GetLastErrorMessage();
            var reason = string.IsNullOrEmpty(detail) ? $"HRESULT=0x{hr:X8}" : detail;
            return new ProbeSummary(false, adapterName, reason, hr, result.ValidationFlags, result.SupportFlags, result.MaxDpbCapacity);
        }
        catch (Exception ex)
        {
            return new ProbeSummary(false, string.Empty, ex.Message);
        }
    }

    public static D3D12VideoEncoderSession Create(string outputPath, VideoInfo videoInfo, string adapterName, nint device = 0)
    {
        var fps = Math.Max(1, videoInfo.FPS);
        var targetBitrate = ComputeTargetBitrate(videoInfo.Width, videoInfo.Height, fps);
        var peakBitrate = targetBitrate + targetBitrate / 2UL;
        var gopLength = (uint)Math.Clamp(fps * 2, 30, 120);
        var pathPtr = Marshal.StringToHGlobalUni(outputPath);
        try
        {
            var config = new NativeEncoderInterop.FveEncoderConfig
            {
                TargetBitrate = targetBitrate,
                PeakBitrate = peakBitrate,
                D3D11Device = device,
                OutputPath = pathPtr,
                Width = (uint)videoInfo.Width,
                Height = (uint)videoInfo.Height,
                FpsNum = (uint)fps,
                FpsDen = 1u,
                AudioSampleRate = videoInfo.Hz > 0 ? (uint)videoInfo.Hz : 0u,
                AudioChannels = videoInfo.Hz > 0 ? 2u : 0u,
                AudioBitrate = 192_000u,
                GopLength = gopLength,
                Qp = 20u
            };

            var hr = NativeEncoderInterop.FveCreateD3D12H264Encoder(in config, out var created);
            if (hr >= 0 && created != 0)
                return new D3D12VideoEncoderSession(created, new EncoderBackend.D3D12H264(adapterName));

            var detail = NativeEncoderInterop.GetLastErrorMessage();
            throw new InvalidOperationException(
                string.IsNullOrEmpty(detail)
                    ? $"Failed to initialize D3D12 encoder (0x{hr:X8})"
                    : $"Failed to initialize D3D12 encoder: {detail}");
        }
        finally
        {
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    public void EncodeGpuTexture(ID3D11Texture2D texture, bool reusePreviousInput)
    {
        ThrowIfDisposed();
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(_handle, texture.NativePointer, reusePreviousInput ? 1 : 0);
        ThrowIfFailed(hr, "D3D12 frame encode");
    }

    public void EncodeDuplicateFrame()
    {
        ThrowIfDisposed();
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(_handle, 0, 1);
        ThrowIfFailed(hr, "D3D12 duplicate frame encode");
    }

    public void EncodeBgraBuffer(byte[] bgraPixels, int stride, bool reusePreviousInput)
    {
        ThrowIfDisposed();
        var hr = NativeEncoderInterop.FveEncodeBgraBuffer(_handle, bgraPixels, (uint)stride, reusePreviousInput ? 1 : 0);
        ThrowIfFailed(hr, "D3D12 buffer encode");
    }

    public void WriteAudio(float[] samples)
    {
        ThrowIfDisposed();
        if (samples.Length == 0)
            return;

        var hr = NativeEncoderInterop.FveWriteAudioFloat(_handle, samples, (uint)samples.Length);
        ThrowIfFailed(hr, "Write audio");
    }

    public void FinalizeOutput()
    {
        if (_disposed || _finalized || _handle == 0)
            return;

        _finalized = true;
        var hr = NativeEncoderInterop.FveFinalizeEncoder(_handle);
        ThrowIfFailed(hr, "MP4 finalize");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        var local = _handle;
        _handle = 0;
        if (local == 0)
            return;

        try
        {
            if (_finalized)
                return;

            _finalized = true;
            _ = NativeEncoderInterop.FveFinalizeEncoder(local);
        }
        finally
        {
            NativeEncoderInterop.FveDestroyEncoder(local);
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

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
