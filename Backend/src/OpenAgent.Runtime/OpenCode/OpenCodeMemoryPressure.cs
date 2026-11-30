using System.Globalization;

namespace OpenAgent.Runtime.OpenCode;

internal static class OpenCodeMemoryPressure
{
    private const string Mount = "/sys/fs/cgroup";

    internal static bool IsHigh()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            // In a private cgroup namespace the unified path is usually "/".
            string? unified = File.ReadLines("/proc/self/cgroup").FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal));
            if (unified is null) return false;

            string path = Path.GetFullPath(Path.Combine(Mount, unified[4..]));
            for (DirectoryInfo? cgroup = new(path); cgroup is not null && IsWithinMount(cgroup.FullName); cgroup = cgroup.Parent)
            {
                string limit = Path.Combine(cgroup.FullName, "memory.max");
                string current = Path.Combine(cgroup.FullName, "memory.current");
                if (File.Exists(limit) && File.Exists(current)
                    && long.TryParse(File.ReadAllText(limit), CultureInfo.InvariantCulture, out long maximum) && maximum > 0
                    && long.TryParse(File.ReadAllText(current), CultureInfo.InvariantCulture, out long usage)
                    && usage >= maximum - maximum / 5)
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsWithinMount(string fullPath) =>
        fullPath == Mount || fullPath.StartsWith(Mount + "/", StringComparison.Ordinal);
}
