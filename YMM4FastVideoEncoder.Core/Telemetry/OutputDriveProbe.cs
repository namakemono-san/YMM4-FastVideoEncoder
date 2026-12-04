using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace YMM4FastVideoEncoder.Core.Telemetry;

internal static partial class OutputDriveProbe
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int StorageDeviceSeekPenaltyProperty = 7;
    private const uint FileShareReadWrite = 0x3;
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceSeekPenaltyDescriptor
    {
        public uint Version;
        public uint Size;
        public byte IncursSeekPenalty;
    }

    public static string Describe(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return "unknown";

            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return "network";

            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root))
                return "unknown";

            var type = new DriveInfo(root).DriveType;
            if (type != DriveType.Fixed)
                return type.ToString().ToLowerInvariant();

            return QuerySeekPenalty(root) switch
            {
                true => "fixed_hdd",
                false => "fixed_ssd",
                null => "fixed"
            };
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private static bool? QuerySeekPenalty(string root)
    {
        using var handle = CreateFile(@"\\.\" + root.TrimEnd('\\'), 0, FileShareReadWrite, 0, OpenExisting, 0, 0);
        if (handle.IsInvalid)
            return null;

        var query = new StoragePropertyQuery { PropertyId = StorageDeviceSeekPenaltyProperty };
        if (!DeviceIoControl(
                handle,
                IoctlStorageQueryProperty,
                ref query,
                Marshal.SizeOf<StoragePropertyQuery>(),
                out var descriptor,
                Marshal.SizeOf<DeviceSeekPenaltyDescriptor>(),
                out _,
                0))
            return null;

        return descriptor.IncursSeekPenalty != 0;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string fileName, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device,
        uint code,
        ref StoragePropertyQuery input,
        int inputSize,
        out DeviceSeekPenaltyDescriptor output,
        int outputSize,
        out int returned,
        nint overlapped);
}
