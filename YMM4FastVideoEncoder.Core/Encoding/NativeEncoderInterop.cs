using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal static partial class NativeEncoderInterop
{
    private const string DllName = "YMM4FastVideoEncoder.Native.dll";

    internal const uint FveRcModeVbr = 0u;
    internal const uint FveRcModeCbr = 1u;
    internal const uint FveRcModeCqp = 2u;
    internal const uint FveFlagAudioAacPassthrough = 1u << 8;
    internal const uint FveFlagCodecHevc = 1u << 9;

    static NativeEncoderInterop()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeEncoderInterop).Assembly, ResolveLibrary);
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
            return 0;

        var assemblyDir = Path.GetDirectoryName(assembly.Location);
        if (string.IsNullOrEmpty(assemblyDir))
            return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var fallbackHandle) ? fallbackHandle : 0;

        var localPath = Path.Combine(assemblyDir, DllName);
        if (File.Exists(localPath) && NativeLibrary.TryLoad(localPath, out var handle))
            return handle;

        var nativeSubPath = Path.Combine(assemblyDir, "Native", DllName);
        if (File.Exists(nativeSubPath) && NativeLibrary.TryLoad(nativeSubPath, out var subHandle))
            return subHandle;

        return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var defaultHandle) ? defaultHandle : 0;
    }

    [InlineArray(128)]
    internal struct AdapterNameBuffer
    {
        private ushort _element0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FveEncoderConfig
    {
        public ulong TargetBitrate;
        public ulong PeakBitrate;
        public nint D3D11Device;
        public nint OutputPath;
        public uint Width;
        public uint Height;
        public uint FpsNum;
        public uint FpsDen;
        public uint AudioSampleRate;
        public uint AudioChannels;
        public uint AudioBitrate;
        public uint GopLength;
        public uint Qp;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FveProbeResult
    {
        public int Supported;
        public int HResult;
        public uint ValidationFlags;
        public uint SupportFlags;
        public uint MaxDpbCapacity;
        public AdapterNameBuffer AdapterName;

        public readonly string GetAdapterName() => ReadName(AdapterName);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FveMfProbeResult
    {
        public int Supported;
        public int HResult;
        public uint MaxSessions;
        public uint Reserved;
        public AdapterNameBuffer AdapterName;
        public AdapterNameBuffer EncoderName;

        public readonly string GetAdapterName() => ReadName(AdapterName);

        public readonly string GetEncoderName() => ReadName(EncoderName);
    }

    private static string ReadName(ReadOnlySpan<ushort> span)
    {
        var nullIndex = span.IndexOf((ushort)0);
        var length = nullIndex >= 0 ? nullIndex : span.Length;
        return new string(MemoryMarshal.Cast<ushort, char>(span[..length]));
    }

    [LibraryImport(DllName, EntryPoint = "fve_probe_dx12_h264")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveProbeD3D12H264(
        nint device,
        uint width,
        uint height,
        uint fpsNum,
        uint fpsDen,
        out FveProbeResult outResult);

    [LibraryImport(DllName, EntryPoint = "fve_probe_dx12_hevc")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveProbeD3D12Hevc(
        nint device,
        uint width,
        uint height,
        uint fpsNum,
        uint fpsDen,
        out FveProbeResult outResult);

    [LibraryImport(DllName, EntryPoint = "fve_create_dx12_h264_encoder")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveCreateD3D12H264Encoder(
        in FveEncoderConfig config,
        out nint outHandle);

    [LibraryImport(DllName, EntryPoint = "fve_probe_mf_h264")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveProbeMfH264(
        nint device,
        uint width,
        uint height,
        uint fpsNum,
        uint fpsDen,
        uint maxSessions,
        out FveMfProbeResult outResult);

    [LibraryImport(DllName, EntryPoint = "fve_probe_mf_hevc")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveProbeMfHevc(
        nint device,
        uint width,
        uint height,
        uint fpsNum,
        uint fpsDen,
        uint maxSessions,
        out FveMfProbeResult outResult);

    [LibraryImport(DllName, EntryPoint = "fve_create_mf_h264_encoder")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveCreateMfH264Encoder(
        in FveEncoderConfig config,
        out nint outHandle);

    [LibraryImport(DllName, EntryPoint = "fve_create_mf_h264_packet_encoder")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int FveCreateMfH264PacketEncoder(
        in FveEncoderConfig config,
        delegate* unmanaged[Cdecl]<nint, ulong, int, byte*, uint, void> callback,
        nint userData,
        byte* outSpsPps,
        uint spsPpsCapacity,
        out uint outSpsPpsSize,
        out uint outProfileIdc,
        out uint outLevelIdc,
        out nint outHandle);

    [LibraryImport(DllName, EntryPoint = "fve_enum_adapter_names")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial uint FveEnumAdapterNames(ref ushort buffer, uint bufferChars);

    [LibraryImport(DllName, EntryPoint = "fve_encode_dx11_texture")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveEncodeD3D11Texture(
        nint handle,
        nint texture,
        int reusePreviousInput);

    [LibraryImport(DllName, EntryPoint = "fve_encode_bgra_buffer")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveEncodeBgraBuffer(
        nint handle,
        [In] byte[] bgraData,
        uint stride,
        int reusePreviousInput);

    [LibraryImport(DllName, EntryPoint = "fve_write_audio_float")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveWriteAudioFloat(
        nint handle,
        [In] float[] samples,
        uint sampleCount);

    [LibraryImport(DllName, EntryPoint = "fve_write_audio_aac")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveWriteAudioAac(
        nint handle,
        [In] byte[] data,
        uint size,
        uint sampleFrames);

    [LibraryImport(DllName, EntryPoint = "fve_finalize_encoder")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveFinalizeEncoder(nint handle);

    [LibraryImport(DllName, EntryPoint = "fve_destroy_encoder")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void FveDestroyEncoder(nint handle);

    [LibraryImport(DllName, EntryPoint = "fve_create_dx12_h264_packet_encoder")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int FveCreateD3D12H264PacketEncoder(
        in FveEncoderConfig config,
        delegate* unmanaged[Cdecl]<nint, ulong, int, byte*, uint, void> callback,
        nint userData,
        byte* outSpsPps,
        uint spsPpsCapacity,
        out uint outSpsPpsSize,
        out uint outProfileIdc,
        out uint outLevelIdc,
        out nint outHandle);

    [LibraryImport(DllName, EntryPoint = "fve_begin_chunk")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveBeginChunk(
        nint handle,
        ulong startFrameIndex,
        uint idrPicId);

    [LibraryImport(DllName, EntryPoint = "fve_flush_chunk")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveFlushChunk(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    internal struct FveEncoderWaitStats
    {
        public ulong RenderWaitUs;
        public ulong ConvertWaitUs;
        public ulong EncodeWaitUs;
        public ulong ReadbackWaitUs;
        public ulong CallbackUs;
    }

    [LibraryImport(DllName, EntryPoint = "fve_get_encoder_wait_stats")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveGetEncoderWaitStats(nint handle, out FveEncoderWaitStats stats);

    [LibraryImport(DllName, EntryPoint = "fve_create_mp4_muxer")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveCreateMp4Muxer(
        in FveEncoderConfig config,
        [In] byte[] spsPps,
        uint spsPpsSize,
        uint profileIdc,
        uint levelIdc,
        out nint outMuxer);

    [LibraryImport(DllName, EntryPoint = "fve_muxer_write_video_packet")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveMuxerWriteVideoPacket(
        nint muxer,
        [In] byte[] data,
        uint size,
        ulong frameIndex,
        int isIdr);

    [LibraryImport(DllName, EntryPoint = "fve_muxer_write_audio_float")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveMuxerWriteAudioFloat(
        nint muxer,
        [In] float[] samples,
        uint sampleCount);

    [LibraryImport(DllName, EntryPoint = "fve_muxer_write_audio_aac")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveMuxerWriteAudioAac(
        nint muxer,
        [In] byte[] data,
        uint size,
        uint sampleFrames);

    [LibraryImport(DllName, EntryPoint = "fve_muxer_finalize")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FveMuxerFinalize(nint muxer);

    [LibraryImport(DllName, EntryPoint = "fve_destroy_mp4_muxer")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void FveDestroyMp4Muxer(nint muxer);

    [LibraryImport(DllName, EntryPoint = "fve_get_last_error_message")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial uint FveGetLastErrorMessage(ref ushort buffer, uint bufferChars);

    [LibraryImport(DllName, EntryPoint = "fve_build_h264_headers")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial uint FveBuildH264Headers(
        uint width,
        uint height,
        uint fpsNum,
        uint fpsDen,
        uint profileIdc,
        uint levelIdc,
        int cabac,
        int transform8X8,
        uint log2MaxFrameNumMinus4,
        uint log2MaxPicOrderCntLsbMinus4,
        [Out] byte[]? buffer,
        uint bufferBytes);

    [LibraryImport(DllName, EntryPoint = "fve_build_hevc_headers")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial uint FveBuildHevcHeaders(
        uint width,
        uint height,
        uint encodedWidth,
        uint encodedHeight,
        uint fpsNum,
        uint fpsDen,
        uint profileIdc,
        uint tierFlag,
        uint levelIdc,
        uint minCuSizeEnum,
        uint maxCuSizeEnum,
        uint minTuSizeEnum,
        uint maxTuSizeEnum,
        uint maxTransformHierarchyDepthInter,
        uint maxTransformHierarchyDepthIntra,
        uint log2MaxPicOrderCntLsbMinus4,
        int ampEnabled,
        int saoEnabled,
        int transformSkipEnabled,
        int constrainedIntraPred,
        int strongIntraSmoothingEnabled,
        int loopFilterAcrossSlicesDisabled,
        int cuQpDeltaEnabled,
        [Out] byte[]? buffer,
        uint bufferBytes);

    internal static string GetLastErrorMessage()
    {
        Span<char> buffer = stackalloc char[512];
        var length = FveGetLastErrorMessage(
            ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(buffer)),
            (uint)buffer.Length);
        return length > 0 ? new string(buffer[..(int)Math.Min(length, (uint)buffer.Length - 1)]) : string.Empty;
    }

    internal static string GetAdapterNames()
    {
        Span<char> buffer = stackalloc char[1024];
        var length = FveEnumAdapterNames(
            ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(buffer)),
            (uint)buffer.Length);
        return length > 0 ? new string(buffer[..(int)Math.Min(length, (uint)buffer.Length - 1)]) : string.Empty;
    }

    internal static byte[] BuildH264Headers(
        uint width,
        uint height,
        uint fpsNum,
        uint fpsDen,
        uint profileIdc,
        uint levelIdc,
        bool cabac,
        bool transform8X8,
        uint log2MaxFrameNumMinus4,
        uint log2MaxPicOrderCntLsbMinus4)
    {
        var required = FveBuildH264Headers(
            width,
            height,
            fpsNum,
            fpsDen,
            profileIdc,
            levelIdc,
            cabac ? 1 : 0,
            transform8X8 ? 1 : 0,
            log2MaxFrameNumMinus4,
            log2MaxPicOrderCntLsbMinus4,
            null,
            0);
        if (required == 0)
            return [];

        var bytes = new byte[required];
        var written = FveBuildH264Headers(
            width,
            height,
            fpsNum,
            fpsDen,
            profileIdc,
            levelIdc,
            cabac ? 1 : 0,
            transform8X8 ? 1 : 0,
            log2MaxFrameNumMinus4,
            log2MaxPicOrderCntLsbMinus4,
            bytes,
            required);
        return written == required ? bytes : bytes[..(int)Math.Min(written, required)];
    }

    internal static byte[] BuildHevcHeaders(
        uint width,
        uint height,
        uint encodedWidth,
        uint encodedHeight,
        uint fpsNum,
        uint fpsDen,
        uint profileIdc = 1,
        uint tierFlag = 0,
        uint levelIdc = 123,
        uint minCuSizeEnum = 0,
        uint maxCuSizeEnum = 2,
        uint minTuSizeEnum = 0,
        uint maxTuSizeEnum = 3,
        uint maxTransformHierarchyDepthInter = 2,
        uint maxTransformHierarchyDepthIntra = 2,
        uint log2MaxPicOrderCntLsbMinus4 = 4,
        bool ampEnabled = true,
        bool saoEnabled = true,
        bool transformSkipEnabled = false,
        bool constrainedIntraPred = false,
        bool strongIntraSmoothingEnabled = true,
        bool loopFilterAcrossSlicesDisabled = false,
        bool cuQpDeltaEnabled = true)
    {
        var required = FveBuildHevcHeaders(
            width,
            height,
            encodedWidth,
            encodedHeight,
            fpsNum,
            fpsDen,
            profileIdc,
            tierFlag,
            levelIdc,
            minCuSizeEnum,
            maxCuSizeEnum,
            minTuSizeEnum,
            maxTuSizeEnum,
            maxTransformHierarchyDepthInter,
            maxTransformHierarchyDepthIntra,
            log2MaxPicOrderCntLsbMinus4,
            ampEnabled ? 1 : 0,
            saoEnabled ? 1 : 0,
            transformSkipEnabled ? 1 : 0,
            constrainedIntraPred ? 1 : 0,
            strongIntraSmoothingEnabled ? 1 : 0,
            loopFilterAcrossSlicesDisabled ? 1 : 0,
            cuQpDeltaEnabled ? 1 : 0,
            null,
            0);
        if (required == 0)
            return [];

        var bytes = new byte[required];
        var written = FveBuildHevcHeaders(
            width,
            height,
            encodedWidth,
            encodedHeight,
            fpsNum,
            fpsDen,
            profileIdc,
            tierFlag,
            levelIdc,
            minCuSizeEnum,
            maxCuSizeEnum,
            minTuSizeEnum,
            maxTuSizeEnum,
            maxTransformHierarchyDepthInter,
            maxTransformHierarchyDepthIntra,
            log2MaxPicOrderCntLsbMinus4,
            ampEnabled ? 1 : 0,
            saoEnabled ? 1 : 0,
            transformSkipEnabled ? 1 : 0,
            constrainedIntraPred ? 1 : 0,
            strongIntraSmoothingEnabled ? 1 : 0,
            loopFilterAcrossSlicesDisabled ? 1 : 0,
            cuQpDeltaEnabled ? 1 : 0,
            bytes,
            required);
        return written == required ? bytes : bytes[..(int)Math.Min(written, required)];
    }
}
