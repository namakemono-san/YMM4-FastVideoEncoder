using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YukkuriMovieMaker.Project;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal readonly record struct EncodedVideoPacket(ulong FrameIndex, bool IsIdr, byte[] Data);

internal sealed unsafe class D3D12PacketEncoderSession : IDisposable
{
    private readonly Action<EncodedVideoPacket> _onPacket;
    private readonly string _backendLabel;
    private GCHandle _selfHandle;
    private nint _handle;
    private Exception? _callbackError;
    private bool _disposed;

    public byte[] SpsPps { get; }

    public uint ProfileIdc { get; }

    public uint LevelIdc { get; }

    private D3D12PacketEncoderSession(Action<EncodedVideoPacket> onPacket, VideoInfo videoInfo, nint device, EncoderBackend backend)
    {
        _onPacket = onPacket;
        _backendLabel = backend.ShortName;
        _selfHandle = GCHandle.Alloc(this);
        try
        {
            var fps = Math.Max(1, videoInfo.FPS);
            var videoParams = D3D12VideoEncoderSession.ResolveVideoEncodingParameters(videoInfo);
            var gopLength = (uint)Math.Clamp(fps * 2, 30, 120);

            var config = new NativeEncoderInterop.FveEncoderConfig
            {
                TargetBitrate = videoParams.TargetBitrate,
                PeakBitrate = videoParams.PeakBitrate,
                D3D11Device = device,
                OutputPath = 0,
                Width = (uint)videoInfo.Width,
                Height = (uint)videoInfo.Height,
                FpsNum = (uint)fps,
                FpsDen = 1u,
                AudioSampleRate = 0u,
                AudioChannels = 0u,
                AudioBitrate = 0u,
                GopLength = gopLength,
                Qp = videoParams.Qp,
                Flags = videoParams.RateControlFlag | backend.CodecFlag
            };

            Span<byte> headerBuf = stackalloc byte[512];
            fixed (byte* headerPtr = headerBuf)
            {
                uint headerSize;
                uint profileIdc;
                uint levelIdc;
                var hr = backend switch
                {
                    EncoderBackend.D3D12H264 or EncoderBackend.D3D12Hevc => NativeEncoderInterop.FveCreateD3D12H264PacketEncoder(
                        in config,
                        &OnNativePacket,
                        GCHandle.ToIntPtr(_selfHandle),
                        headerPtr,
                        (uint)headerBuf.Length,
                        out headerSize,
                        out profileIdc,
                        out levelIdc,
                        out _handle),
                    EncoderBackend.MediaFoundationH264 or EncoderBackend.MediaFoundationHevc => NativeEncoderInterop.FveCreateMfH264PacketEncoder(
                        in config,
                        &OnNativePacket,
                        GCHandle.ToIntPtr(_selfHandle),
                        headerPtr,
                        (uint)headerBuf.Length,
                        out headerSize,
                        out profileIdc,
                        out levelIdc,
                        out _handle),
                    EncoderBackend.FallbackPlugin => throw new ArgumentException("A fallback plugin is not a native encoder backend.", nameof(backend))
                };
                if (hr < 0 || _handle == 0)
                {
                    var detail = NativeEncoderInterop.GetLastErrorMessage();
                    throw new InvalidOperationException(
                        string.IsNullOrEmpty(detail)
                            ? $"Failed to initialize {backend.DisplayName} packet encoder (0x{hr:X8})"
                            : $"Failed to initialize {backend.DisplayName} packet encoder: {detail}");
                }

                ProfileIdc = profileIdc;
                LevelIdc = levelIdc;
                SpsPps = [.. headerBuf[..(int)Math.Min(headerSize, (uint)headerBuf.Length)]];
            }
        }
        catch
        {
            if (_selfHandle.IsAllocated)
                _selfHandle.Free();
            throw;
        }
    }

    public static D3D12PacketEncoderSession Create(VideoInfo videoInfo, Action<EncodedVideoPacket> onPacket, nint device = 0, EncoderBackend? backend = null)
        => new(onPacket, videoInfo, device, backend ?? new EncoderBackend.D3D12H264(string.Empty));

    public void BeginChunk(ulong startFrameIndex, uint idrPicId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var hr = NativeEncoderInterop.FveBeginChunk(_handle, startFrameIndex, idrPicId);
        ThrowIfFailed(hr, "begin chunk");
    }

    public void EncodeGpuTexture(ID3D11Texture2D texture, bool reusePreviousInput)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(_handle, texture.NativePointer, reusePreviousInput ? 1 : 0);
        ThrowIfFailed(hr, "frame encode");
        ThrowIfCallbackFailed();
    }

    public void EncodeDuplicateFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var hr = NativeEncoderInterop.FveEncodeD3D11Texture(_handle, 0, 1);
        ThrowIfFailed(hr, "duplicate frame encode");
        ThrowIfCallbackFailed();
    }

    public void EncodeBgraBuffer(byte[] bgraPixels, int stride, bool reusePreviousInput)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var hr = NativeEncoderInterop.FveEncodeBgraBuffer(_handle, bgraPixels, (uint)stride, reusePreviousInput ? 1 : 0);
        ThrowIfFailed(hr, "buffer encode");
        ThrowIfCallbackFailed();
    }

    public void FlushChunk()
    {
        if (_disposed || _handle == 0)
            return;

        var hr = NativeEncoderInterop.FveFlushChunk(_handle);
        ThrowIfFailed(hr, "flush chunk");
        ThrowIfCallbackFailed();
    }

    public NativeEncoderInterop.FveEncoderWaitStats? TryGetWaitStats()
    {
        if (_disposed || _handle == 0)
            return null;

        return NativeEncoderInterop.FveGetEncoderWaitStats(_handle, out var stats) >= 0 ? stats : null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        var local = _handle;
        _handle = 0;
        try
        {
            if (local != 0)
                NativeEncoderInterop.FveDestroyEncoder(local);
        }
        finally
        {
            if (_selfHandle.IsAllocated)
                _selfHandle.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativePacket(nint userData, ulong frameIndex, int isIdr, byte* data, uint size)
    {
        if (userData == 0)
            return;

        D3D12PacketEncoderSession? instance = null;
        try
        {
            instance = (D3D12PacketEncoderSession?)GCHandle.FromIntPtr(userData).Target;
            if (instance is null)
                return;

            var bytes = size > 0 && data is not null
                ? new ReadOnlySpan<byte>(data, (int)size).ToArray()
                : [];
            instance._onPacket(new EncodedVideoPacket(frameIndex, isIdr != 0, bytes));
        }
        catch (Exception ex)
        {
            if (instance is not null)
                Interlocked.CompareExchange(ref instance._callbackError, ex, null);
        }
    }

    private void ThrowIfCallbackFailed()
    {
        var error = Interlocked.Exchange(ref _callbackError, null);
        if (error is not null)
            throw new InvalidOperationException($"{_backendLabel} packet callback failed.", error);
    }

    private void ThrowIfFailed(int hr, string operation)
    {
        if (hr >= 0)
            return;

        var detail = NativeEncoderInterop.GetLastErrorMessage();
        throw new InvalidOperationException(
            string.IsNullOrEmpty(detail)
                ? $"{_backendLabel} {operation} failed (0x{hr:X8})"
                : $"{_backendLabel} {operation} failed: {detail}");
    }
}

internal sealed class D3D12Mp4Muxer : IDisposable
{
    private readonly Lock _nativeAudioLock = new();
    private nint _handle;
    private FfmpegAacAudioBridge? _audioBridge;
    private bool _finalized;
    private bool _disposed;

    private D3D12Mp4Muxer(nint handle) => _handle = handle;

    public static D3D12Mp4Muxer Create(string outputPath, VideoInfo videoInfo, byte[] spsPps, uint profileIdc, uint levelIdc, bool isHevc = false)
    {
        var fps = Math.Max(1, videoInfo.FPS);
        var videoParams = D3D12VideoEncoderSession.ResolveVideoEncodingParameters(videoInfo);
        var audioBitrateKbps = D3D12VideoEncoderSession.ResolveAudioBitrateKbps();
        var useFfmpegAac = D3D12VideoEncoderSession.NeedsFfmpegAac(videoInfo.Hz, audioBitrateKbps);
        var pathPtr = Marshal.StringToHGlobalUni(outputPath);
        nint created = 0;
        D3D12Mp4Muxer? muxer = null;
        try
        {
            var config = new NativeEncoderInterop.FveEncoderConfig
            {
                TargetBitrate = videoParams.TargetBitrate,
                PeakBitrate = videoParams.PeakBitrate,
                D3D11Device = 0,
                OutputPath = pathPtr,
                Width = (uint)videoInfo.Width,
                Height = (uint)videoInfo.Height,
                FpsNum = (uint)fps,
                FpsDen = 1u,
                AudioSampleRate = videoInfo.Hz > 0 ? (uint)videoInfo.Hz : 0u,
                AudioChannels = videoInfo.Hz > 0 ? 2u : 0u,
                AudioBitrate = (uint)audioBitrateKbps * 1000u,
                GopLength = (uint)Math.Clamp(fps * 2, 30, 120),
                Qp = videoParams.Qp,
                Flags = videoParams.RateControlFlag
                    | (useFfmpegAac ? NativeEncoderInterop.FveFlagAudioAacPassthrough : 0u)
                    | (isHevc ? NativeEncoderInterop.FveFlagCodecHevc : 0u)
            };

            var hr = NativeEncoderInterop.FveCreateMp4Muxer(
                in config,
                spsPps,
                (uint)spsPps.Length,
                profileIdc,
                levelIdc,
                out created);
            if (hr < 0 || created == 0)
            {
                var detail = NativeEncoderInterop.GetLastErrorMessage();
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(detail)
                        ? $"Failed to initialize MP4 muxer (0x{hr:X8})"
                        : $"Failed to initialize MP4 muxer: {detail}");
            }

            muxer = new D3D12Mp4Muxer(created);
            created = 0;

            if (useFfmpegAac)
                muxer._audioBridge = FfmpegAacAudioBridge.Start(videoInfo.Hz, 2, audioBitrateKbps, muxer.WriteAacFrame);

            var result = muxer;
            muxer = null;
            return result;
        }
        finally
        {
            muxer?.Dispose();
            if (created != 0)
                NativeEncoderInterop.FveDestroyMp4Muxer(created);
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    public void WriteVideoPacket(EncodedVideoPacket packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var hr = NativeEncoderInterop.FveMuxerWriteVideoPacket(
            _handle,
            packet.Data,
            (uint)packet.Data.Length,
            packet.FrameIndex,
            packet.IsIdr ? 1 : 0);
        ThrowIfFailed(hr, "MP4 write video packet");
    }

    public void WriteAudio(float[] samples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.Length == 0)
            return;

        if (_audioBridge is not null)
        {
            _audioBridge.WriteFloatSamples(samples);
            return;
        }

        var hr = NativeEncoderInterop.FveMuxerWriteAudioFloat(_handle, samples, (uint)samples.Length);
        ThrowIfFailed(hr, "MP4 write audio");
    }

    private void WriteAacFrame(byte[] data, uint size, uint sampleFrames)
    {
        using (_nativeAudioLock.EnterScope())
        {
            if (_disposed || _finalized || _handle == 0)
                return;

            var writeHr = NativeEncoderInterop.FveMuxerWriteAudioAac(_handle, data, size, sampleFrames);
            ThrowIfFailed(writeHr, "MP4 write AAC audio");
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
            var hr = NativeEncoderInterop.FveMuxerFinalize(_handle);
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
                _ = NativeEncoderInterop.FveMuxerFinalize(local);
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
                ? $"{operation} failed (0x{hr:X8})"
                : $"{operation} failed: {detail}");
    }
}
