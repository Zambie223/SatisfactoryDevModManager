using Sdmm.Core.Installs;

namespace Sdmm.Core.Installing;

/// <summary>Warnings shown before installing or removing mods (shared by the app and the command line tool).</summary>
public static class InstallChecks
{
    /// <summary>
    /// A warning when a drive holding one of <paramref name="paths"/> (the game's folder, the download cache) has less
    /// room than the downloads need, with margin for extracting them. Null when there's room. Remote installs pass no
    /// game path: their space can't be checked.
    /// </summary>
    public static string? DiskSpaceWarning(IEnumerable<string?> paths, long downloadBytes)
    {
        long need = downloadBytes * 3 + 200L * 1024 * 1024; // the zip, its extracted copy while staging, and slack
        var low = new List<string>();
        foreach (var path in paths.OfType<string>())
        {
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);
                if (drive.IsReady && drive.AvailableFreeSpace < need)
                    low.Add($"{drive.Name} has {drive.AvailableFreeSpace / 1048576.0:0} MB free");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { }
        }
        return low.Count == 0 ? null : $"Low disk space: {string.Join(", ", low.Distinct())}; this needs about {need / 1048576.0:0} MB.";
    }

    /// <summary>
    /// For a removal: the installed mods (that aren't being removed too) that require one of <paramref name="removing"/>,
    /// so the game won't load them afterwards. Null when nothing depends on them.
    /// </summary>
    public static string? DependentsWarning(IReadOnlyList<InstalledMod> installed, IReadOnlyCollection<string> removing)
    {
        if (removing.Count == 0) return null;
        var lines = installed
            .Where(m => m.Descriptor is not null && !removing.Contains(m.ModReference, StringComparer.OrdinalIgnoreCase))
            .SelectMany(m => m.Descriptor!.Plugins
                .Where(d => !d.Optional && d.Enabled && removing.Contains(d.Name, StringComparer.OrdinalIgnoreCase))
                .Select(d => $"{m.ModReference} needs {d.Name}"))
            .Distinct().ToList();
        return lines.Count == 0 ? null
            : $"Warning: {string.Join("; ", lines)}. The game won't load {(lines.Count == 1 ? "that mod" : "those mods")} without it.";
    }
}
