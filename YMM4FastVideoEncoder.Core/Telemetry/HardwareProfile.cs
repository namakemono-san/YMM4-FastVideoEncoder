using System.Globalization;
using Microsoft.Win32;
using Vortice.DXGI;

namespace YMM4FastVideoEncoder.Core.Telemetry;

/// <summary>
/// The PC details that change export speed beyond the GPU name: CPU model, memory, GPU driver and VRAM.
/// Model names and versions only; nothing that identifies the user.
/// </summary>
internal sealed record HardwareProfile(string CpuName, double RamGb, string GpuDriver, double GpuVramGb)
{
    private static readonly Lazy<string> Cpu = new(ReadCpuName);

    public static HardwareProfile Describe(string? gpuName)
    {
        var (driver, vramGb) = ReadGpu(gpuName);
        var ramGb = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024 * 1024), 1);
        return new HardwareProfile(Cpu.Value, ramGb, driver, vramGb);
    }

    public string ToLogText() => FormattableString.Invariant(
        $"cpu=\"{CpuName}\" ram_gb={RamGb:F1} gpu_driver={GpuDriver} vram_gb={GpuVramGb:F1}");

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name = (key?.GetValue("ProcessorNameString") as string)?.Trim();
            return string.IsNullOrEmpty(name) ? "unknown" : SentryReporter.RedactSensitiveText(name).Replace('"', '\'');
        }
        catch
        {
            return "unknown";
        }
    }

    private static (string Driver, double VramGb) ReadGpu(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName))
            return ("unknown", 0);

        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (var i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    var description = adapter.Description1;
                    if (!string.Equals(description.Description.Trim(), gpuName.Trim(), StringComparison.OrdinalIgnoreCase))
                        continue;

                    var driver = adapter.CheckInterfaceSupport(typeof(IDXGIDevice), out var umdVersion)
                        ? FormatDriverVersion(umdVersion)
                        : "unknown";
                    var vramGb = Math.Round((long)description.DedicatedVideoMemory / (1024.0 * 1024 * 1024), 1);
                    return (driver, vramGb);
                }
            }
        }
        catch
        {
        }

        return ("unknown", 0);
    }

    // The UMD version packs four 16-bit parts, e.g. 32.0.15.6636 (shown by NVIDIA as 566.36).
    private static string FormatDriverVersion(long version) => string.Join('.',
        ((version >> 48) & 0xFFFF).ToString(CultureInfo.InvariantCulture),
        ((version >> 32) & 0xFFFF).ToString(CultureInfo.InvariantCulture),
        ((version >> 16) & 0xFFFF).ToString(CultureInfo.InvariantCulture),
        (version & 0xFFFF).ToString(CultureInfo.InvariantCulture));
}
