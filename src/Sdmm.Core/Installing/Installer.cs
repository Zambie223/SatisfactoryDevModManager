using Sdmm.Core.Packaging;
using Sdmm.Core.Installs;

namespace Sdmm.Core.Installing;

public sealed record InstallResult(IReadOnlyList<string> Installed, IReadOnlyList<string> Skipped);

/// <summary>
/// Executes an <see cref="InstallPlan"/>. Each mod is extracted to a staging folder, then swapped in with directory
/// renames. Old copies are kept until the whole batch succeeds, so a failure rolls every mod in the batch back.
/// </summary>
/// <remarks>
/// Staging lives in FactoryGame/.sdmm-staging, outside Mods: Unreal scans Mods recursively for .uplugin files,
/// so a staged copy inside Mods could load as a duplicate plugin if the game started meanwhile. It is on the same
/// volume as Mods, so the renames do not copy data.
/// </remarks>
public sealed class Installer
{
    public const string StagingDir = "FactoryGame/.sdmm-staging";
    public static string ToolVersion { get; } = typeof(Installer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly Action<string> _log;
    private readonly TimeProvider _time;

    public Installer(Action<string>? log = null, TimeProvider? time = null)
    {
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
    }

    public InstallResult Execute(InstallPlan plan, IReadOnlySet<string>? confirmedCodes = null)
    {
        confirmedCodes ??= new HashSet<string>();
        if (plan.IsBlocked)
            throw new InvalidOperationException("The install plan has blocking issues:\n" +
                string.Join("\n", plan.Issues.Where(i => i.Level == IssueLevel.Blocked).Select(i => i.Message)));
        if (!plan.CanExecute(confirmedCodes))
            throw new InvalidOperationException("The install plan has unconfirmed issues:\n" +
                string.Join("\n", plan.NeedingConfirmation.Where(i => !confirmedCodes.Contains(i.Code)).Select(i => i.Message)));

        var fs = plan.Install.FileSystem;
        var batchDir = InstallPaths.Combine(StagingDir, Guid.NewGuid().ToString("N"));
        var done = new List<Swap>();
        var installed = new List<string>();
        var skipped = new List<string>();

        try
        {
            foreach (var action in plan.Actions)
            {
                var modRef = action.Request.Package.ModReference;
                if (action.Kind == ActionKind.AlreadyInstalled)
                {
                    _log($"{modRef}: this exact build is already installed, skipping.");
                    skipped.Add(modRef);
                    continue;
                }

                // Re-check ownership right before touching anything, in case something changed since planning.
                EnsureOursOrAbsent(fs, action.Destination, modRef);
                if (action.StaleOtherRoot is not null) EnsureOursOrAbsent(fs, action.StaleOtherRoot.Folder, modRef);

                var staged = InstallPaths.Combine(batchDir, "new", modRef);
                _log($"{modRef}: extracting {Path.GetFileName(action.Request.Package.ZipPath)}");
                WriteFiles(fs, staged, action.Request.Package);
                fs.WriteAllText(InstallPaths.Combine(staged, SdmmMarker.FileName), BuildMarker(action, plan.Game.Target).ToJson());

                var swap = new Swap(action.Destination, staged);
                if (fs.DirectoryExists(action.Destination))
                {
                    swap.OldDestination = InstallPaths.Combine(batchDir, "old", modRef);
                    fs.MoveDirectory(action.Destination, swap.OldDestination);
                }
                done.Add(swap); // registered before the move-in, so rollback restores the old copy if the move-in fails
                fs.MoveDirectory(staged, action.Destination);
                swap.MovedIn = true;

                if (action.StaleOtherRoot is { } stale && fs.DirectoryExists(stale.Folder))
                {
                    swap.StaleFolder = stale.Folder;
                    swap.StaleBackup = InstallPaths.Combine(batchDir, "old-other", modRef);
                    fs.MoveDirectory(stale.Folder, swap.StaleBackup);
                }

                _log($"{modRef}: installed {action.Request.Package.Descriptor.EffectiveVersion} to {action.Destination}");
                installed.Add(modRef);
            }
        }
        catch (Exception ex)
        {
            _log($"Install failed: {ex.Message}. Rolling back.");
            Rollback(fs, done);
            TryDelete(fs, batchDir);
            throw;
        }

        TryDelete(fs, batchDir);
        TryDeleteIfEmpty(fs, StagingDir);
        return new InstallResult(installed, skipped);
    }

    /// <summary>Files up to this size are read into memory and uploaded side by side; bigger ones stream from the zip.</summary>
    internal const long ParallelBufferLimit = 4 * 1024 * 1024;

    // Never let a zip plant an ownership marker.
    private static bool IsMarkerFile(string rel) =>
        rel.Equals(SdmmMarker.FileName, StringComparison.OrdinalIgnoreCase) ||
        rel.Equals(ModScanner.SmmMarkerFileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Writes a package's files into its staging folder. Where the file system takes several requests at once (SFTP),
    /// the folders are made first and the files then go up side by side: over a slow link each request is a round trip,
    /// so this saves most of the wait. Everything lands in the staging folder, which replaces the installed copy only
    /// once every file is written, so the order files arrive in doesn't matter. Returns only after every upload ended.
    /// </summary>
    private static void WriteFiles(IInstallFileSystem fs, string staged, ModPackage package)
    {
        int atOnce = fs.MaxConcurrentRequests;
        if (atOnce <= 1)
        {
            foreach (var (rel, open, _) in package.ExtractEntries())
            {
                if (IsMarkerFile(rel)) continue;
                using var s = open();
                fs.WriteFile(InstallPaths.Combine(staged, rel), s);
            }
            return;
        }

        // Folders first, parents before children, so the uploads don't each check or create them.
        var folders = package.ExtractEntries()
            .Where(e => !IsMarkerFile(e.RelativePath) && e.RelativePath.Contains('/'))
            .Select(e => e.RelativePath[..e.RelativePath.LastIndexOf('/')])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(f => f.Count(c => c == '/'))
            .ToList();
        fs.CreateDirectory(staged);
        foreach (var f in folders) fs.CreateDirectory(InstallPaths.Combine(staged, f));

        // The zip is read on this thread only (its entries can't be read from several threads); small files are
        // copied into memory and handed to an upload task, big ones are uploaded from here while the others run.
        using var slots = new SemaphoreSlim(atOnce, atOnce);
        var uploads = new List<Task>();
        Exception? failure = null;
        try
        {
            foreach (var (rel, open, length) in package.ExtractEntries())
            {
                if (IsMarkerFile(rel)) continue;
                if (uploads.Any(t => t.IsFaulted)) break; // one failed: the install is rolled back, stop sending more
                var path = InstallPaths.Combine(staged, rel);
                if (length <= ParallelBufferLimit)
                {
                    var buffer = new MemoryStream((int)length);
                    using (var s = open()) s.CopyTo(buffer);
                    buffer.Position = 0;
                    slots.Wait();
                    uploads.Add(Task.Run(() =>
                    {
                        try
                        {
                            using (buffer) fs.WriteFile(path, buffer);
                        }
                        finally
                        {
                            slots.Release();
                        }
                    }));
                }
                else
                {
                    slots.Wait();
                    try
                    {
                        using var s = open();
                        fs.WriteFile(path, s);
                    }
                    finally
                    {
                        slots.Release();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        // Wait for every upload, even after a failure: the rollback deletes the staging folder they write into.
        try
        {
            Task.WaitAll(uploads.ToArray());
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count > 0)
        {
            failure ??= ae.InnerExceptions[0];
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>Removes a mod this tool installed. Refuses folders owned by SMM or without our marker.</summary>
    public void Uninstall(GameInstall install, string modReference, IGameProcessDetector? processes = null)
    {
        if (install.LocalRoot is { } root)
        {
            var running = (processes ?? new GameProcessDetector()).FindRunning(root);
            if (running.Count > 0) throw new InvalidOperationException($"Close the game first: {running[0]} is running from this install.");
        }
        var fs = install.FileSystem;
        // Only this mod's folders: a full scan per mod made batches over SFTP quadratic (minutes per mod on a hosted server).
        var matches = ModScanner.ScanMod(fs, modReference);
        if (matches.Count == 0) throw new InvalidOperationException($"{modReference} is not installed.");
        var notOurs = matches.FirstOrDefault(m => m.Owner != ModOwner.Sdmm);
        if (notOurs is not null)
            throw new InvalidOperationException($"{notOurs.Folder} was not installed by {Product.Short} ({notOurs.Owner}); leaving it alone.");

        var batchDir = InstallPaths.Combine(StagingDir, Guid.NewGuid().ToString("N"));
        foreach (var m in matches)
        {
            fs.MoveDirectory(m.Folder, InstallPaths.Combine(batchDir, m.InGameFeatures ? "gf" : "mods", m.ModReference));
            _log($"{modReference}: removed {m.Folder}");
        }
        TryDelete(fs, batchDir);
        TryDeleteIfEmpty(fs, StagingDir);
    }

    private Packaging.ModTarget? _target;
    private GameInstall? _targetFor;

    /// <summary>The install's platform, read once per Installer (Detect reads version files, a round trip each remotely).</summary>
    private Packaging.ModTarget TargetOf(GameInstall install)
    {
        if (_targetFor != install || _target is null)
        {
            _target = install.Detect().Target;
            _targetFor = install;
        }
        return _target.Value;
    }

    /// <summary>Deletes staging leftovers from an interrupted run. Builds are still in the package cache.</summary>
    public void CleanupStaging(GameInstall install)
    {
        var fs = install.FileSystem;
        if (!fs.DirectoryExists(StagingDir)) return;
        _log($"Removing leftover staging folder {StagingDir} from an interrupted run.");
        fs.DeleteDirectory(StagingDir);
    }

    private SdmmMarker BuildMarker(PlannedAction action, Packaging.ModTarget installTarget)
    {
        var pkg = action.Request.Package;
        // Updating a taken-over mod keeps who it came from (and SMM's saved profile entries), so the tool that took it
        // over can still hand it back afterwards.
        var previous = (action.Existing ?? action.StaleOtherRoot)?.Marker;
        return new SdmmMarker
        {
            AdoptedFrom = previous?.AdoptedFrom,
            PreviousSmmMarker = previous?.PreviousSmmMarker,
            PreviousSmmProfiles = previous?.PreviousSmmProfiles,
            ModReference = pkg.ModReference,
            Version = pkg.Descriptor.EffectiveVersion.ToString(),
            Target = pkg.Target ?? installTarget,
            Sha256 = pkg.Sha256,
            SourceRepo = action.Request.Source.Repo,
            SourceTag = action.Request.Source.Tag,
            AssetName = action.Request.Source.AssetName ?? Path.GetFileName(pkg.ZipPath),
            InstalledAtUtc = _time.GetUtcNow(),
            ToolVersion = ToolVersion,
        };
    }

    private static void EnsureOursOrAbsent(IInstallFileSystem fs, string folder, string modRef)
    {
        if (!fs.DirectoryExists(folder)) return;
        var name = folder[(folder.LastIndexOf('/') + 1)..];
        var m = ModScanner.Inspect(fs, folder, name, folder.Contains("/GameFeatures/", StringComparison.OrdinalIgnoreCase));
        if (m.Owner != ModOwner.Sdmm)
            throw new InvalidOperationException($"{folder} is no longer managed by {Product.Short} ({m.Owner}); not replacing {modRef}.");
    }

    private void Rollback(IInstallFileSystem fs, List<Swap> done)
    {
        for (int i = done.Count - 1; i >= 0; i--)
        {
            var s = done[i];
            try
            {
                if (s.StaleBackup is not null && s.StaleFolder is not null && fs.DirectoryExists(s.StaleBackup))
                    fs.MoveDirectory(s.StaleBackup, s.StaleFolder);
                if (s.MovedIn && fs.DirectoryExists(s.Destination))
                    fs.DeleteDirectory(s.Destination);
                if (s.OldDestination is not null && fs.DirectoryExists(s.OldDestination))
                    fs.MoveDirectory(s.OldDestination, s.Destination);
                _log($"Rolled back {s.Destination}");
            }
            catch (Exception ex)
            {
                _log($"Rollback failed for {s.Destination}: {ex.Message}. The previous copy may be in {s.OldDestination ?? "(none)"}.");
            }
        }
    }

    private void TryDelete(IInstallFileSystem fs, string dir)
    {
        try
        {
            fs.DeleteDirectory(dir);
        }
        catch (Exception ex)
        {
            _log($"Could not delete {dir}: {ex.Message}. It will be cleaned up next time.");
        }
    }

    private static void TryDeleteIfEmpty(IInstallFileSystem fs, string dir)
    {
        try
        {
            if (fs.DirectoryExists(dir) && fs.ListDirectories(dir).Count == 0 && fs.ListFiles(dir).Count == 0)
                fs.DeleteDirectory(dir);
        }
        catch (IOException)
        {
        }
    }

    private sealed class Swap(string destination, string staged)
    {
        public string Destination { get; } = destination;
        public string Staged { get; } = staged;
        public string? OldDestination { get; set; }
        public bool MovedIn { get; set; }
        public string? StaleFolder { get; set; }
        public string? StaleBackup { get; set; }
    }
}
