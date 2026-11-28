using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.SuccessorObserver;

internal static partial class CatalogInitialDevices
{
    private const ushort CharacterDevice = 0x2000;
    private const ushort TypeMask = 0xf000;
    private const int NoFollow = 0x100;
    private const uint StatType = 1;
    private const int ScanLimit = 262_144;

    internal static bool Matches(ImmutableArray<CatalogInitialDevice> devices, CancellationToken ct)
    {
        var kfd = devices.SingleOrDefault(static device => device.Path == "/dev/kfd");
        var reach = kfd is null ? "" : ReadKfdReach(devices, ct);
        if (reach is null) return false;
        foreach (var device in devices)
        {
            ct.ThrowIfCancellationRequested();
            if (Stat(-100, device.Path, NoFollow, StatType, out var status) != 0 ||
                (status.Mask & StatType) == 0 || (status.Mode & TypeMask) != CharacterDevice ||
                (status.Major, status.Minor) != (device.Major, device.Minor) ||
                PhysicalIdentity(device.Major, device.Minor, device == kfd ? reach : "") != device.PhysicalIdentity) return false;
        }
        return !devices.Any(static device => device.IsNvidiaGpu()) || MatchesNvidiaCoverage(devices, ct);
    }

    // Docker GPU requests may expose more than one NVIDIA device. Require whole-host
    // coverage of the native inventory when this protected domain approves those requests.
    private static bool MatchesNvidiaCoverage(ImmutableArray<CatalogInitialDevice> devices, CancellationToken ct)
    {
        var observed = new HashSet<uint>();
        foreach (var gpu in Directory.EnumerateDirectories("/proc/driver/nvidia/gpus"))
        {
            ct.ThrowIfCancellationRequested();
            const string label = "Device Minor:";
            var minorLine = File.ReadLines(Path.Combine(gpu, "information"))
                .SingleOrDefault(static line => line.StartsWith(label, StringComparison.Ordinal));
            if (minorLine is null || !uint.TryParse(minorLine.AsSpan(label.Length).Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var minor) || !observed.Add(minor) ||
                !devices.Any(device => device.IsNvidiaGpu() && device.Minor == minor)) return false;
        }
        if (observed.Count != devices.Count(static device => device.IsNvidiaGpu())) return false;

        var aliases = Directory.EnumerateFiles("/dev", "nvidia*");
        return aliases.All(path => devices.Any(device => device.Path == path));
    }

    // KFD reaches every GPU in its topology. Bind each node to the approved DRM and
    // PCI identity and include the topology in the KFD device fingerprint.
    private static string? ReadKfdReach(ImmutableArray<CatalogInitialDevice> devices, CancellationToken ct)
    {
        var renderNodes = new SortedDictionary<uint, string>();
        var gpuIds = new HashSet<uint>();
        var physicalIds = new HashSet<ulong>();
        foreach (var node in Directory.EnumerateDirectories("/sys/class/kfd/kfd/topology/nodes"))
        {
            ct.ThrowIfCancellationRequested();
            if (!uint.TryParse(File.ReadAllText(Path.Combine(node, "gpu_id")).Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var gpuId)) return null;
            if (gpuId == 0) continue;
            if (!gpuIds.Add(gpuId) || gpuIds.Count > CatalogAuthorityV2.MaxNames) return null;

            var numbers = new Dictionary<string, ulong>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(Path.Combine(node, "properties")))
            {
                var separator = line.IndexOf(' ', StringComparison.Ordinal);
                if (separator <= 0) return null;
                var property = line[..separator];
                if (property is not ("drm_render_minor" or "location_id" or "domain" or "vendor_id" or "device_id" or "unique_id"))
                    continue;
                if (!ulong.TryParse(line.AsSpan(separator + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                    !numbers.TryAdd(property, value)) return null;
            }
            if (!numbers.TryGetValue("drm_render_minor", out var minor) || minor > uint.MaxValue ||
                !numbers.TryGetValue("location_id", out var location) || location > ushort.MaxValue ||
                !numbers.TryGetValue("domain", out var domain) || domain > ushort.MaxValue ||
                !numbers.TryGetValue("vendor_id", out var vendor) || vendor != 0x1002 ||
                !numbers.TryGetValue("device_id", out var device) || device is 0 or > ushort.MaxValue ||
                !numbers.TryGetValue("unique_id", out var unique) || unique == 0 || !physicalIds.Add(unique)) return null;

            var name = FormattableString.Invariant($"renderD{minor}");
            if (!devices.Any(node => node.Major == 226 && node.Minor == minor && node.Path == "/dev/dri/" + name)) return null;
            var pciPath = Path.Combine("/sys/class/drm", name, "device");
            var address = FormattableString.Invariant($"{domain:x4}:{location >> 8:x2}:{location >> 3 & 31:x2}.{location & 7:x1}");
            if (Path.GetFileName(Directory.ResolveLinkTarget(pciPath, returnFinalTarget: true)?.FullName) != address ||
                File.ReadAllText(Path.Combine(pciPath, "vendor")).Trim() != "0x1002" ||
                File.ReadAllText(Path.Combine(pciPath, "device")).Trim() != FormattableString.Invariant($"0x{device:x4}") ||
                !renderNodes.TryAdd((uint)minor, FormattableString.Invariant($"{address}/{gpuId}/{device}/{unique}")))
                return null;
        }
        return renderNodes.Count == 0 ? null : "\n" + string.Join('\n', renderNodes.Values);
    }

    private static string? PhysicalIdentity(uint major, uint minor, string reach)
    {
        var path = FormattableString.Invariant($"/sys/dev/char/{major}:{minor}");
        var resolved = Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName;
        if (resolved is null || !resolved.StartsWith("/sys/devices/", StringComparison.Ordinal)) return null;
        var uevent = File.ReadAllText(Path.Combine(resolved, "uevent"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resolved + "\n" + uevent + reach)));
    }

    internal static bool HoldsNoForeignDescriptors(ImmutableArray<CatalogInitialDevice> devices,
        Func<int, bool> belongsToResident, CancellationToken ct)
    {
        var numbers = devices.Select(device => (device.Major, device.Minor)).ToHashSet();
        // The render-only recipe can still share a physical GPU with a foreign opener
        // of that GPU's primary DRM node. Check sibling character nodes as occupants.
        foreach (var render in devices.Where(device => device.Path.StartsWith("/dev/dri/renderD", StringComparison.Ordinal)))
        {
            var path = Path.Combine("/sys/class/drm", Path.GetFileName(render.Path), "device/drm");
            foreach (var sibling in Directory.EnumerateDirectories(path))
            {
                var deviceFile = Path.Combine(sibling, "dev");
                if (!File.Exists(deviceFile)) continue;
                var fields = File.ReadAllText(deviceFile).Trim().Split(':');
                if (fields is not [var major, var minor] ||
                    !uint.TryParse(major, NumberStyles.None, CultureInfo.InvariantCulture, out var majorNumber) ||
                    !uint.TryParse(minor, NumberStyles.None, CultureInfo.InvariantCulture, out var minorNumber)) return false;
                numbers.Add((majorNumber, minorNumber));
            }
        }
        var inspected = 0;
        foreach (var process in Directory.EnumerateDirectories("/proc"))
        {
            ct.ThrowIfCancellationRequested();
            if (!int.TryParse(Path.GetFileName(process), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                continue;
            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(process, "fd")))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++inspected > ScanLimit) return false;
                    if (Stat(-100, fd, 0, StatType, out var status) != 0)
                    {
                        if (Marshal.GetLastPInvokeError() is 2 or 3 or 9) continue;
                        return false;
                    }
                    if ((status.Mask & StatType) == 0 || (status.Mode & TypeMask) == CharacterDevice &&
                        numbers.Contains((status.Major, status.Minor)) && !belongsToResident(pid)) return false;
                }
            }
            catch (DirectoryNotFoundException)
            {
                if (Directory.Exists(process)) return false;
            }
        }
        return true;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(128)] internal uint Major;
        [FieldOffset(132)] internal uint Minor;
    }

    [LibraryImport("libc.so.6", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Stat(int directory, string path, int flags, uint mask, out Statx status);
}
