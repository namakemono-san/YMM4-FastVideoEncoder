using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal readonly record struct EncodedVideoPacket(ulong FrameIndex, bool IsIdr, byte[] Data);

internal sealed unsafe class D3D12PacketEncoderSession : IDisposable
{
    private readonly Action<EncodedVideoPacket> onPacket;
    private GCHandle selfHandle;
    private nint handle;
    private bool disposed;

    public byte[] SpsPps { get; }

    public uint ProfileIdc { get; }

    public uint LevelIdc { get; }

    private D3D12PacketEncoderSession(Action<EncodedVideoPacket> onPacket, VideoInfo videoInfo, nint d3d11Device)
    {
        this.onPacket = onPacket;
        selfHandle = GCHandle.Alloc(this);
        try
        {
            var fps = Math.Max(1, videoInfo.FPS);
            var targetBitrate = D3D12VideoEncoderSession.ComputeTargetBitrate(videoInfo.Width, videoInfo.Height, fps);
            var peakBitrate = targetBitrate + targetBitrate / 2UL;
            var gopLength = (uint)Math.Clamp(fps * 2, 30, 120);

            var config = new NativeEncoderInterop.FveEncoderConfig
            {
                Width = (uint)videoInfo.Width,
                Height = (uint)videoInfo.Height,
                FpsNum = (uint)fps,
                FpsDen = 1u,
                AudioSampleRate = 0u,
                AudioChannels = 0u,
                AudioBitrate = 0u,
                TargetBitrate = targetBitrate,
                PeakBitrate = peakBitrate,
                GopLength = gopLength,
                Qp = 20u,
                D3D11Device = d3d11Device,
                OutputPath = 0,
            };

            Span<byte> headerBuf = stackalloc byte[512];
            fixed (byte* headerPtr = headerBuf)
            {
                var hr = NativeEncoderInterop.FveCreateD3D12H264PacketEncoder(
                    in config,
                    &OnNativePacket,
                    GCHandle.ToIntPtr(selfHandle),
                    headerPtr,
                    (uint)headerBuf.Length,
                    out var headerSize,
                    out var profileIdc,
                    out var levelIdc,
                    out handle);
                if (hr < 0 || handle == 0)
                {
                    var detail = NativeEncoderInterop.GetLastErrorMessage();
                    throw new InvalidOperationException(
                        string.IsNullOrEmpty(detail)
                            ? $"D3D12パケットエンコーダの初期化に失敗しました (0x{hr:X8})"
                            : $"D3D12パケットエンコーダの初期化に失敗しました: {detail}");
                }

                ProfileIdc = profileIdc;
                LevelIdc = levelIdc;
                SpsPps = headerBuf[..(int)Math.Min(headerSize, (uint)headerBuf.Length)].ToArray();
            }
        }
        catch
        {
            if (selfHandle.IsAllocated)
                selfHandle.Free();
            throw;
        }
    }

    public static D3D12PacketEncoderSession Create(VideoInfo videoInfo, Action<EncodedVideoPacket> onPacket, nint d3d11Device = 0)
        => new(onPacket, videoInfo, d3d11Device);

    public void BeginChunk(ulong startFrameIndex, uint idrPicId)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var hr = NativeEncoderInterop.FveBeginChunk(handle, startFrameIndex, idrPicId);
        ThrowIfFailed(hr, "D3D12チャンク開始");
    }

    public void EncodeGpuTexture(ID3D11Texture2D texture, bool reusePreviousInput)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(handle, texture.NativePointer, reusePreviousInput ? 1 : 0);
        ThrowIfFailed(hr, "D3D12フレームエンコード");
    }

    public void EncodeDuplicateFrame()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(handle, 0, 1);
        ThrowIfFailed(hr, "D3D12重複フレームエンコード");
    }

    public void EncodeBgraBuffer(byte[] bgraPixels, int stride, bool reusePreviousInput)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        fixed (byte* ptr = bgraPixels)
        {
            var hr = NativeEncoderInterop.FveEncodeBgraBuffer(handle, ptr, (uint)stride, reusePreviousInput ? 1 : 0);
            ThrowIfFailed(hr, "D3D12バッファエンコード");
        }
    }

    public void FlushChunk()
    {
        if (disposed || handle == 0)
            return;

        var hr = NativeEncoderInterop.FveFlushChunk(handle);
        ThrowIfFailed(hr, "D3D12チャンクフラッシュ");
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        var local = handle;
        handle = 0;
        try
        {
            if (local != 0)
                NativeEncoderInterop.FveDestroyEncoder(local);
        }
        finally
        {
            if (selfHandle.IsAllocated)
                selfHandle.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativePacket(nint userData, ulong frameIndex, int isIdr, byte* data, uint size)
    {
        if (userData == 0)
            return;

        var instance = (D3D12PacketEncoderSession?)GCHandle.FromIntPtr(userData).Target;
        if (instance is null)
            return;

        var bytes = size > 0 && data is not null
            ? new ReadOnlySpan<byte>(data, (int)size).ToArray()
            : [];
        instance.onPacket(new EncodedVideoPacket(frameIndex, isIdr != 0, bytes));
    }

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

internal sealed unsafe class D3D12Mp4Muxer : IDisposable
{
    private nint handle;
    private bool finalized;
    private bool disposed;

    private D3D12Mp4Muxer(nint handle) => this.handle = handle;

    public static D3D12Mp4Muxer Create(string outputPath, VideoInfo videoInfo, byte[] spsPps, uint profileIdc, uint levelIdc)
    {
        var fps = Math.Max(1, videoInfo.FPS);
        var targetBitrate = D3D12VideoEncoderSession.ComputeTargetBitrate(videoInfo.Width, videoInfo.Height, fps);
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
                PeakBitrate = targetBitrate + targetBitrate / 2UL,
                GopLength = (uint)Math.Clamp(fps * 2, 30, 120),
                Qp = 20u,
                D3D11Device = 0,
                OutputPath = pathPtr,
            };

            fixed (byte* spsPtr = spsPps)
            {
                var hr = NativeEncoderInterop.FveCreateMp4Muxer(
                    in config,
                    spsPtr,
                    (uint)spsPps.Length,
                    profileIdc,
                    levelIdc,
                    out var created);
                if (hr < 0 || created == 0)
                {
                    var detail = NativeEncoderInterop.GetLastErrorMessage();
                    throw new InvalidOperationException(
                        string.IsNullOrEmpty(detail)
                            ? $"MP4マルチプレクサの初期化に失敗しました (0x{hr:X8})"
                            : $"MP4マルチプレクサの初期化に失敗しました: {detail}");
                }

                return new D3D12Mp4Muxer(created);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    public void WriteVideoPacket(EncodedVideoPacket packet)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        fixed (byte* ptr = packet.Data)
        {
            var hr = NativeEncoderInterop.FveMuxerWriteVideoPacket(
                handle,
                ptr,
                (uint)packet.Data.Length,
                packet.FrameIndex,
                packet.IsIdr ? 1 : 0);
            ThrowIfFailed(hr, "MP4映像パケット書き込み");
        }
    }

    public void WriteAudio(float[] samples)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (samples.Length == 0)
            return;

        fixed (float* ptr = samples)
        {
            var hr = NativeEncoderInterop.FveMuxerWriteAudioFloat(handle, ptr, (uint)samples.Length);
            ThrowIfFailed(hr, "MP4音声書き込み");
        }
    }

    public void FinalizeOutput()
    {
        if (disposed || finalized || handle == 0)
            return;

        finalized = true;
        var hr = NativeEncoderInterop.FveMuxerFinalize(handle);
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
                NativeEncoderInterop.FveMuxerFinalize(local);
            }
        }
        finally
        {
            NativeEncoderInterop.FveDestroyMp4Muxer(local);
        }
    }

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
