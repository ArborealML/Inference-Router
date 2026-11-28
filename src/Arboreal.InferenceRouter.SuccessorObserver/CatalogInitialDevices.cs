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
        if (!HasCompleteProcView()) return false;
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
        var scan = new ProcessDescriptorScan(numbers, belongsToResident, ct);
        foreach (var process in Directory.EnumerateDirectories("/proc"))
        {
            ct.ThrowIfCancellationRequested();
            if (!int.TryParse(Path.GetFileName(process), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                continue;
            if (!scan.ObserveProcess(process, pid)) return false;
        }
        return HasCompleteProcView();
    }

    internal static bool HasCompleteProcView()
    {
        // These Linux nsfs inode numbers designate the initial PID and user namespaces.
        // A child namespace cannot see all possible host GPU holders even with its own root.
        const string initialPid = "pid:[4026531836]";
        const string initialUser = "user:[4026531837]";
        if (new FileInfo("/proc/self/ns/pid").LinkTarget != initialPid || new FileInfo("/proc/1/ns/pid").LinkTarget != initialPid ||
            new FileInfo("/proc/self/ns/user").LinkTarget != initialUser ||
            !File.ReadLines("/proc/self/status").Any(HasGlobalPtrace)) return false;

        var mounts = File.ReadLines("/proc/self/mountinfo").Select(line => line.Split(' ')).ToArray();
        if (mounts.Any(static fields => fields.Length < 6 || MasksTaskView(fields[4]))) return false;
        var views = mounts.Where(static fields => fields[4] == "/proc").Take(2).ToArray();
        return views is [var view] && IsCompleteProcMount(view);

        static bool MasksTaskView(string mount) => mount.StartsWith("/proc/", StringComparison.Ordinal) && mount.Length > 6 &&
            (char.IsAsciiDigit(mount[6]) || mount.StartsWith("/proc/self", StringComparison.Ordinal) ||
             mount.StartsWith("/proc/thread-self", StringComparison.Ordinal));
    }

    internal static bool IsCompleteProcMount(string[] fields)
    {
        var separator = Array.IndexOf(fields, "-");
        return separator >= 6 && separator + 3 < fields.Length && fields[3] == "/" && fields[4] == "/proc" &&
            fields[separator + 1] == "proc" && FullOptions(fields[5]) && FullOptions(fields[separator + 3]);

        static bool FullOptions(string options) => options.Split(',').All(option =>
            !option.StartsWith("subset=", StringComparison.Ordinal) &&
            (!option.StartsWith("hidepid=", StringComparison.Ordinal) || option is "hidepid=0" or "hidepid=off"));
    }

    private static bool HasGlobalPtrace(string field)
    {
        const string effective = "CapEff:";
        const ulong sysPtrace = 1UL << 19;
        const ulong readOthers = (1UL << 1) | (1UL << 2); // CAP_DAC_OVERRIDE or CAP_DAC_READ_SEARCH
        return field.StartsWith(effective, StringComparison.Ordinal) &&
            ulong.TryParse(field.AsSpan(effective.Length).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                out var capabilities) && (capabilities & sysPtrace) != 0 && (capabilities & readOthers) != 0;
    }

    internal sealed class ProcessDescriptorScan(HashSet<(uint Major, uint Minor)> devices, Func<int, bool> belongsToResident,
        CancellationToken ct)
    {
        private int _inspected;

        internal bool ObserveProcess(string process, int pid)
        {
            var taskRoot = Path.Combine(process, "task");
            try
            {
                var hadThread = false;
                foreach (var thread in Directory.EnumerateDirectories(taskRoot))
                {
                    hadThread = true;
                    if (!Count() || !ObserveThread(process, thread, pid)) return false;
                }
                // Failure to enumerate an existing group is inconclusive even when its
                // leader has exited. Sibling threads can still own a distinct table.
                return hadThread || !Directory.Exists(process);
            }
            catch (DirectoryNotFoundException) { return !Directory.Exists(process); }
        }

        private bool ObserveThread(string process, string thread, int pid)
        {
            var stat = Path.Combine(thread, "stat");
            var before = ReadThreadIdentity(stat);
            if (before is null) return !Directory.Exists(thread);
            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(thread, "fd")))
                {
                    if (!Count()) return false;
                    if (Stat(-100, fd, 0, StatType, out var status) != 0)
                    {
                        if (Marshal.GetLastPInvokeError() is 2 or 3 or 9) continue;
                        return false;
                    }
                    if ((status.Mask & StatType) == 0) return false;
                    if ((status.Mode & TypeMask) != CharacterDevice || !devices.Contains((status.Major, status.Minor))) continue;
                    if (!belongsToResident(pid) || File.ReadAllText(Path.Combine(thread, "cgroup")) !=
                        File.ReadAllText(Path.Combine(process, "cgroup"))) return false;
                }
            }
            catch (DirectoryNotFoundException) { return !Directory.Exists(thread); }
            catch (FileNotFoundException) { return !Directory.Exists(thread); }

            return ReadThreadIdentity(stat) is { } after ? before == after : !Directory.Exists(thread);
        }

        private bool Count()
        {
            ct.ThrowIfCancellationRequested();
            return ++_inspected <= ScanLimit;
        }

        private static string? ReadThreadIdentity(string stat)
        {
            try
            {
                var line = File.ReadAllText(stat);
                var end = line.AsSpan().LastIndexOf(')');
                if (end < 1) return null;
                var fields = line[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return fields.Length > 19 ? fields[19] : null;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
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
