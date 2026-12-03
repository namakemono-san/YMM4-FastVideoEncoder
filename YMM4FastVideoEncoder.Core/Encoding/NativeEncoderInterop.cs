using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal static unsafe class NativeEncoderInterop
{
    private const string DllName = "YMM4FastVideoEncoder.Native.dll";

    static NativeEncoderInterop()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeEncoderInterop).Assembly, ResolveLibrary);
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
            return 0;

        var assemblyDir = Path.GetDirectoryName(assembly.Location);
        if (!string.IsNullOrEmpty(assemblyDir))
        {
            var localPath = Path.Combine(assemblyDir, DllName);
            if (File.Exists(localPath) && NativeLibrary.TryLoad(localPath, out var handle))
                return handle;

            var nativeSubPath = Path.Combine(assemblyDir, "Native", DllName);
            if (File.Exists(nativeSubPath) && NativeLibrary.TryLoad(nativeSubPath, out var subHandle))
                return subHandle;
        }

        return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var defaultHandle) ? defaultHandle : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FveEncoderConfig
    {
        public uint Width;
        public uint Height;
        public uint FpsNum;
        public uint FpsDen;
        public uint AudioSampleRate;
        public uint AudioChannels;
        public uint AudioBitrate;
        public ulong TargetBitrate;
        public ulong PeakBitrate;
        public uint GopLength;
        public uint Qp;
        public nint D3D11Device;
        public nint OutputPath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct FveProbeResult
    {
        public int Supported;
        public int HResult;
        public uint ValidationFlags;
        public uint SupportFlags;
        public uint MaxDpbCapacity;
        public fixed char AdapterName[128];

        public string GetAdapterName()
        {
            fixed (char* ptr = AdapterName)
            {
                return Marshal.PtrToStringUni((nint)ptr) ?? string.Empty;
            }
        }
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveProbeD3D12H264(
        nint d3d11Device,
        uint width,
        uint height,
        uint fpsNum,
        uint fpsDen,
        out FveProbeResult outResult);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveCreateD3D12H264Encoder(
        in FveEncoderConfig config,
        out nint outHandle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveEncodeD3D11Texture(
        nint handle,
        nint d3d11Texture,
        int reusePreviousInput);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveEncodeBgraBuffer(
        nint handle,
        byte* bgraData,
        uint stride,
        int reusePreviousInput);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveWriteAudioFloat(
        nint handle,
        float* samples,
        uint sampleCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveFinalizeEncoder(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void FveDestroyEncoder(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveCreateD3D12H264PacketEncoder(
        in FveEncoderConfig config,
        delegate* unmanaged[Cdecl]<nint, ulong, int, byte*, uint, void> callback,
        nint userData,
        byte* outSpsPps,
        uint spsPpsCapacity,
        out uint outSpsPpsSize,
        out uint outProfileIdc,
        out uint outLevelIdc,
        out nint outHandle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveBeginChunk(
        nint handle,
        ulong startFrameIndex,
        uint idrPicId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveFlushChunk(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveCreateMp4Muxer(
        in FveEncoderConfig config,
        byte* spsPps,
        uint spsPpsSize,
        uint profileIdc,
        uint levelIdc,
        out nint outMuxer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveMuxerWriteVideoPacket(
        nint muxer,
        byte* data,
        uint size,
        ulong frameIndex,
        int isIdr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveMuxerWriteAudioFloat(
        nint muxer,
        float* samples,
        uint sampleCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int FveMuxerFinalize(nint muxer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void FveDestroyMp4Muxer(nint muxer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern uint FveGetLastErrorMessage(char* buffer, uint bufferChars);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern uint FveBuildH264Headers(
        uint width,
        uint height,
        uint fpsNum,
        uint fpsDen,
        uint profileIdc,
        uint levelIdc,
        int cabac,
        int transform8x8,
        uint log2MaxFrameNumMinus4,
        uint log2MaxPicOrderCntLsbMinus4,
        byte* buffer,
        uint bufferBytes);

    internal static string GetLastErrorMessage()
    {
        Span<char> buffer = stackalloc char[512];
        fixed (char* ptr = buffer)
        {
            var length = FveGetLastErrorMessage(ptr, (uint)buffer.Length);
            return length > 0 ? new string(ptr, 0, (int)Math.Min(length, (uint)buffer.Length - 1)) : string.Empty;
        }
    }

    internal static byte[] BuildH264Headers(
        uint width,
        uint height,
        uint fpsNum,
        uint fpsDen,
        uint profileIdc,
        uint levelIdc,
        bool cabac,
        bool transform8x8,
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
            transform8x8 ? 1 : 0,
            log2MaxFrameNumMinus4,
            log2MaxPicOrderCntLsbMinus4,
            null,
            0);
        if (required == 0)
            return [];

        var bytes = new byte[required];
        fixed (byte* ptr = bytes)
        {
            FveBuildH264Headers(
                width,
                height,
                fpsNum,
                fpsDen,
                profileIdc,
                levelIdc,
                cabac ? 1 : 0,
                transform8x8 ? 1 : 0,
                log2MaxFrameNumMinus4,
                log2MaxPicOrderCntLsbMinus4,
                ptr,
                required);
        }

        return bytes;
    }
}
