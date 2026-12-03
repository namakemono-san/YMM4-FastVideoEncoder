using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal sealed unsafe class D3D12VideoEncoderSession : IVideoEncoderSession
{
    internal readonly record struct ProbeSummary(bool Supported, string AdapterName, string Reason);

    private nint handle;
    private bool finalized;
    private bool disposed;

    public EncoderBackend Backend { get; }

    private D3D12VideoEncoderSession(nint handle, EncoderBackend.D3D12H264 backend)
    {
        this.handle = handle;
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

    public static ProbeSummary Probe(VideoInfo videoInfo, nint d3d11Device = 0)
    {
        try
        {
            var fps = Math.Max(1, videoInfo.FPS);
            var hr = NativeEncoderInterop.FveProbeD3D12H264(
                d3d11Device,
                (uint)Math.Max(0, videoInfo.Width),
                (uint)Math.Max(0, videoInfo.Height),
                (uint)fps,
                1u,
                out var result);
            var adapterName = result.GetAdapterName();
            if (hr >= 0 && result.Supported != 0)
                return new(true, adapterName, string.Empty);

            var detail = NativeEncoderInterop.GetLastErrorMessage();
            var reason = string.IsNullOrEmpty(detail) ? $"HRESULT=0x{hr:X8}" : detail;
            return new(false, adapterName, reason);
        }
        catch (Exception ex)
        {
            return new(false, string.Empty, ex.Message);
        }
    }

    public static D3D12VideoEncoderSession Create(string outputPath, VideoInfo videoInfo, string adapterName, nint d3d11Device = 0)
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
                Width = (uint)videoInfo.Width,
                Height = (uint)videoInfo.Height,
                FpsNum = (uint)fps,
                FpsDen = 1u,
                AudioSampleRate = videoInfo.Hz > 0 ? (uint)videoInfo.Hz : 0u,
                AudioChannels = videoInfo.Hz > 0 ? 2u : 0u,
                AudioBitrate = 192_000u,
                TargetBitrate = targetBitrate,
                PeakBitrate = peakBitrate,
                GopLength = gopLength,
                Qp = 20u,
                D3D11Device = d3d11Device,
                OutputPath = pathPtr,
            };

            var hr = NativeEncoderInterop.FveCreateD3D12H264Encoder(in config, out var created);
            if (hr < 0 || created == 0)
            {
                var detail = NativeEncoderInterop.GetLastErrorMessage();
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(detail)
                        ? $"D3D12エンコーダの初期化に失敗しました (0x{hr:X8})"
                        : $"D3D12エンコーダの初期化に失敗しました: {detail}");
            }

            return new D3D12VideoEncoderSession(created, new EncoderBackend.D3D12H264(adapterName));
        }
        finally
        {
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    public void EncodeGpuTexture(ID3D11Texture2D texture, bool reusePreviousInput)
    {
        ThrowIfDisposed();
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(handle, texture.NativePointer, reusePreviousInput ? 1 : 0);
        ThrowIfFailed(hr, "D3D12フレームエンコード");
    }

    public void EncodeDuplicateFrame()
    {
        ThrowIfDisposed();
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(handle, 0, 1);
        ThrowIfFailed(hr, "D3D12重複フレームエンコード");
    }

    public void EncodeBgraBuffer(byte[] bgraPixels, int stride, bool reusePreviousInput)
    {
        ThrowIfDisposed();
        fixed (byte* ptr = bgraPixels)
        {
            var hr = NativeEncoderInterop.FveEncodeBgraBuffer(handle, ptr, (uint)stride, reusePreviousInput ? 1 : 0);
            ThrowIfFailed(hr, "D3D12バッファエンコード");
        }
    }

    public void WriteAudio(float[] samples)
    {
        ThrowIfDisposed();
        if (samples.Length == 0)
            return;

        fixed (float* ptr = samples)
        {
            var hr = NativeEncoderInterop.FveWriteAudioFloat(handle, ptr, (uint)samples.Length);
            ThrowIfFailed(hr, "音声データの書き込み");
        }
    }

    public void FinalizeOutput()
    {
        if (disposed || finalized || handle == 0)
            return;

        finalized = true;
        var hr = NativeEncoderInterop.FveFinalizeEncoder(handle);
        ThrowIfFailed(hr, "MP4のファイナライズ");
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        var local = handle;
        handle = 0;
        if (local == 0)
            return;

        try
        {
            if (!finalized)
            {
                finalized = true;
                NativeEncoderInterop.FveFinalizeEncoder(local);
            }
        }
        finally
        {
            NativeEncoderInterop.FveDestroyEncoder(local);
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(disposed, this);

    private static void ThrowIfFailed(int hr, string operation)
    {
        if (hr >= 0)
            return;

        var detail = NativeEncoderInterop.GetLastErrorMessage();
        throw new InvalidOperationException(
            string.IsNullOrEmpty(detail)
                ? $"{operation}に失敗しました (0x{hr:X8})"
                : $"{operation}に失敗しました: {detail}");
    }
}
