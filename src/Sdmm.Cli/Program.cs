using System.Text;
using Sdmm.Core;
using Sdmm.Core.Cache;
using Sdmm.Core.Config;
using Sdmm.Core.Diagnostics;
using Sdmm.Core.Discovery;
using Sdmm.Core.GitHub;
using Sdmm.Core.Installing;
using Sdmm.Core.Installs;
using Sdmm.Core.Modpacks;
using Sdmm.Core.Packaging;
using Sdmm.Core.Security;
using Sdmm.Core.Smm;
using Sdmm.Core.Versioning;
using Sdmm.Remote;

namespace Sdmm.Cli;

/// <summary>Exit codes, documented in the help text so scripts can rely on them.</summary>
internal static class Exit
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int Usage = 2;
    public const int Stopped = 3;
    public const int ServerLocked = 4;
}

/// <summary>An expected failure: printed as is (no stack trace) with its exit code.</summary>
internal sealed class CliException(string message, int code = Exit.Error) : Exception(message)
{
    public int Code { get; } = code;
}

public static class Program
{
    /// <summary>The command line tool's name, as typed (the exe name without ".exe").</summary>
    public static string ExeName => Path.GetFileNameWithoutExtension(Product.CliExeName ?? Product.Id + "-cli.exe");

    public static string Help => $"""
        {Product.Name}, command line tool. Manages dev builds from your GitHub sources and imported zips,
        using the same settings, download cache and logs as the app.

        Usage: {ExeName} <command> [options]

        Commands:
          installs                       List your games and servers.
          mods                           List dev mods for a game or server: installed version, newest build, status.
          install <mod> [<version>]      Install a mod's newest build (or that version), or update it.
          remove <mod>                   Remove a dev build {Product.Short} installed.
          update                         Update every installed dev build that has a newer build.
          deps [<mod>]                   Install missing or outdated dependencies (of one mod, or of all installed mods)
                                           from your sources and imported zips.
          match                          Make a game and a server match, so SML lets you join.
                                           --game <name> --server <name>
                                           --change game|server   the side to change (default: game)
          modpack <name or file>         Apply a saved modpack (by name) or a .modpack.json file.
                                           --remove-others   also remove dev builds that aren't in the modpack
                                           --newest          newest builds instead of the modpack's versions (a saved
                                                             modpack is updated to them)

        Options:
          --on <name>                    The game or server to work on, by name or by number from 'installs'.
                                         Default: the game last selected in the app.
          --yes, -y                      Answer yes to confirmations.
          --accept-new-host-key          With --yes: trust a server key seen for the first time (otherwise it stops).
          --allow-flagged                With --yes: install files VirusTotal flags (otherwise it stops).
          --prereleases | --no-prereleases   Include pre-release builds or not (default: as set in the app).
          --config <path>                Use another settings file (as the app's --config).
          --version                      Print the version.
          --help, -h                     Print this help.

        Exit codes: 0 done, 1 error, 2 invalid arguments, 3 stopped (declined or refused),
                    4 the server's files are locked (the server is probably running: stop it, then try again).

        The game must be closed to change its mods. Restart a server after changing its mods.
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Args a;
        try
        {
            a = Args.Parse(args);
        }
        catch (CliException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine($"Run '{ExeName} --help' for usage.");
            return ex.Code;
        }
        if (a.ShowVersion)
        {
            Console.WriteLine($"{ExeName} {Installer.ToolVersion}");
            return Exit.Ok;
        }
        if (a.Help || a.Command is null)
        {
            Console.Write(Help.Replace("\n", Environment.NewLine) + Environment.NewLine);
            return a.Help ? Exit.Ok : Exit.Usage;
        }

        var configPath = Path.GetFullPath(a.Config ?? AppConfig.DefaultPath);
        var folder = Path.GetDirectoryName(configPath)!;
        FileLog.Configure(folder, detailed: false, version: Installer.ToolVersion);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) FileLog.WriteCrash("Unhandled error in the command line tool", ex);
        };
        var cfg = AppConfig.Load(configPath);
        FileLog.ShowLoginNames = cfg.LogLoginNames;
        FileLog.Configure(folder, cfg.VerboseLogging, Installer.ToolVersion);
        FileLog.Write("cli", $"{ExeName} {Installer.ToolVersion}: {string.Join(' ', args)}");

        try
        {
            using var cli = new Cli(cfg, configPath, a);
            return await cli.RunAsync();
        }
        catch (CliException ex)
        {
            Console.Error.WriteLine(ex.Message);
            FileLog.Write("cli", "Stopped: " + ex.Message);
            return ex.Code;
        }
        catch (Exception ex) when (RemoteFailure.FindRefusal(ex) is { } refusal)
        {
            Console.Error.WriteLine(Cli.LockedText(null, refusal.Message));
            FileLog.WriteError("cli", "Server refused", ex);
            return Exit.ServerLocked;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Error: " + ex.Message);
            FileLog.WriteError("cli", a.Command, ex);
            return Exit.Error;
        }
        finally
        {
            FileLog.Close();
        }
    }
}

/// <summary>Parsed command line: the command, its positional arguments and the options.</summary>
internal sealed class Args
{
    public string? Command { get; private set; }
    public List<string> Positional { get; } = [];
    public string? On { get; private set; }
    public string? Game { get; private set; }
    public string? Server { get; private set; }
    public string? Change { get; private set; }
    public string? Config { get; private set; }
    public bool Yes { get; private set; }
    public bool AcceptNewHostKey { get; private set; }
    public bool AllowFlagged { get; private set; }
    public bool RemoveOthers { get; private set; }
    public bool Newest { get; private set; }
    public bool? Prereleases { get; private set; }
    public bool Help { get; private set; }
    public bool ShowVersion { get; private set; }

    public static Args Parse(string[] args)
    {
        var a = new Args();
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length && !args[i + 1].StartsWith("--")
                ? args[++i]
                : throw new CliException($"{args[i]} needs a value.", Exit.Usage);
            switch (args[i])
            {
                case "--on": a.On = Value(); break;
                case "--game": a.Game = Value(); break;
                case "--server": a.Server = Value(); break;
                case "--change": a.Change = Value().ToLowerInvariant(); break;
                case "--config": a.Config = Value(); break;
                case "--yes" or "-y": a.Yes = true; break;
                case "--accept-new-host-key": a.AcceptNewHostKey = true; break;
                case "--allow-flagged": a.AllowFlagged = true; break;
                case "--remove-others": a.RemoveOthers = true; break;
                case "--newest": a.Newest = true; break;
                case "--prereleases": a.Prereleases = true; break;
                case "--no-prereleases": a.Prereleases = false; break;
                case "--help" or "-h" or "/?": a.Help = true; break;
                case "--version": a.ShowVersion = true; break;
                default:
                    if (args[i].StartsWith('-')) throw new CliException($"Unknown option '{args[i]}'.", Exit.Usage);
                    if (a.Command is null) a.Command = args[i].ToLowerInvariant();
                    else a.Positional.Add(args[i]);
                    break;
            }
        }
        if (a.Change is not (null or "game" or "server")) throw new CliException("--change must be 'game' or 'server'.", Exit.Usage);
        return a;
    }
}

/// <summary>Writes progress at once, in order (Progress&lt;T&gt; would post it to the thread pool).</summary>
internal sealed class ConsoleProgress(Action<string> write) : IProgress<string>
{
    public void Report(string value) => write(value);
}

/// <summary>
/// A game or server opened once for the whole command (one connection to a hosted server), with what's installed on
/// it. After a change only the changed mod folders are read again: over SFTP/FTP a full read costs round trips for
/// every mod.
/// </summary>
internal sealed class Session(InstallConfig config, OpenedInstall opened) : IDisposable
{
    public InstallConfig Config { get; } = config;
    public GameInstall Install => opened.Install;
    public GameInfo Info { get; } = opened.Install.Detect();
    public IReadOnlyList<InstalledMod> Installed { get; private set; } = ModScanner.Scan(opened.Install.FileSystem);
    public bool IsServer => Config.IsRemote || Info.Target != ModTarget.Windows;

    /// <summary>Reads these mods' folders again and updates <see cref="Installed"/>.</summary>
    public void Rescan(IReadOnlyCollection<string> modRefs)
    {
        if (modRefs.Count == 0) return;
        Installed = Installed.Where(m => !modRefs.Contains(m.ModReference, StringComparer.OrdinalIgnoreCase))
            .Concat(modRefs.Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(r => ModScanner.ScanMod(Install.FileSystem, r)))
            .ToList();
    }

    public void Dispose() => opened.Dispose();
}

/// <summary>The commands. Everything here is dev builds only: sources' GitHub releases and imported zips.</summary>
internal sealed partial class Cli(AppConfig cfg, string configPath, Args a) : IDisposable
{
    private const int KeepBuildsPerAsset = 2;
    private DiscoveryResult? _discovery;
    private IReadOnlyList<DiscoveredMod>? _mods;
    private readonly Dictionary<InstallConfig, Session> _sessions = [];

    private string CacheDir => cfg.ResolveCacheDirectory();
    private bool IncludePrereleases => a.Prereleases ?? cfg.IncludePrereleases;

    public async Task<int> RunAsync() => a.Command switch
    {
        "installs" => ListInstalls(),
        "mods" => await ListModsAsync(),
        "install" => await InstallAsync(),
        "remove" => await RemoveAsync(),
        "update" => await UpdateAsync(),
        "deps" => await DependenciesAsync(),
        "match" => await MatchAsync(),
        "modpack" => await ApplyModpackAsync(),
        _ => throw new CliException($"Unknown command '{a.Command}'.", Exit.Usage),
    };

    public void Dispose()
    {
        foreach (var s in _sessions.Values) s.Dispose();
        _sessions.Clear();
    }

    // ---- output, prompts and logging -------------------------------------------------------------------------

    private static void Say(string line = "")
    {
        Console.WriteLine(line);
        if (line.Length > 0) FileLog.Write("cli", line);
    }

    /// <summary>Asks yes/no. With --yes it's yes; without a console to ask on (redirected input) it's no.</summary>
    private bool Confirm(string question)
    {
        if (a.Yes)
        {
            Say(question + " yes (--yes)");
            return true;
        }
        if (Console.IsInputRedirected)
        {
            Say(question + " no (no console to ask on; pass --yes to answer yes)");
            return false;
        }
        Console.Write(question + " [y/N] ");
        var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
        bool yes = answer is "y" or "yes";
        FileLog.Write("cli", $"{question} {(yes ? "yes" : "no")}");
        return yes;
    }

    // ---- games and servers -------------------------------------------------------------------------------------

    /// <summary>Whether an install is a server, without connecting to hosted ones (for the 'installs' list).</summary>
    private static bool IsServer(InstallConfig c)
    {
        if (c.IsRemote) return true;
        try
        {
            return GameInstall.Local("", c.Path).Detect().Target != ModTarget.Windows;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string KindText(InstallConfig c) => c.Kind switch
    {
        InstallKind.Local => IsServer(c) ? "Server on this PC" : "Game",
        InstallKind.Sftp => "Hosted server (SFTP)",
        _ => c.UseFtps ? "Hosted server (FTPS)" : "Hosted server (FTP)",
    };

    /// <summary>The address without the login name (output gets pasted into bug reports).</summary>
    private static string Where(InstallConfig c) => c.Kind switch
    {
        InstallKind.Local => c.Path,
        InstallKind.Sftp => $"sftp://{c.Host}{(c.Port is { } p and not 22 ? $":{p}" : "")}{c.Path}",
        _ => $"{(c.UseFtps ? "ftps" : "ftp")}://{c.Host}{(c.Port is { } p and not 21 ? $":{p}" : "")}{c.Path}",
    };

    private int ListInstalls()
    {
        if (cfg.Installs.Count == 0)
        {
            Say("No games or servers yet. Add them in the app (Settings > Games & servers).");
            return Exit.Ok;
        }
        Table(["#", "Name", "Type", "Location"], cfg.Installs.Select((c, i) => new[]
        {
            (i + 1).ToString(),
            c.Name + (c.Key == cfg.LastGameInstall ? " (default)" : ""),
            KindText(c),
            Where(c),
        }).ToList());
        return Exit.Ok;
    }

    /// <summary>A game or server by name or number. With no name: the game last selected in the app (or the server, for a server role).</summary>
    private InstallConfig Pick(string? name, bool server = false)
    {
        if (name is null)
        {
            var key = server ? cfg.LastServerInstall : cfg.LastGameInstall;
            return cfg.Installs.FirstOrDefault(c => c.Key == key)
                   ?? throw new CliException($"Choose a {(server ? "server" : "game")} with {(server ? "--server" : "--on")} <name> (see 'installs').", Exit.Usage);
        }
        if (int.TryParse(name, out var n) && n >= 1 && n <= cfg.Installs.Count) return cfg.Installs[n - 1];
        return cfg.Installs.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
               ?? throw new CliException($"No game or server is named '{name}'. Known: {string.Join(", ", cfg.Installs.Select(c => $"'{c.Name}'"))}.", Exit.Usage);
    }

    /// <summary>Opens a game or server once per command and reads what's installed on it.</summary>
    private Session Open(InstallConfig c)
    {
        if (_sessions.TryGetValue(c, out var s)) return s;
        var opened = InstallFactory.Open(c, SecretProtector.Unprotect,
            fingerprint =>
            {
                Say($"First connection to '{c.Name}'. Server key fingerprint: {fingerprint}");
                if (a.AcceptNewHostKey) return true;
                if (a.Yes || Console.IsInputRedirected)
                {
                    Say("Not trusted automatically. Compare it with the fingerprint your host shows, then run again with --accept-new-host-key (or connect once in the app).");
                    return false;
                }
                return Confirm("Trust this key? It's saved, and a different key later is refused.");
            },
            fingerprint =>
            {
                c.TrustedFingerprint = fingerprint;
                cfg.Save(configPath);
                Say($"Saved the server key for '{c.Name}'.");
            });
        try
        {
            s = new Session(c, opened);
        }
        catch
        {
            opened.Dispose();
            throw;
        }
        return _sessions[c] = s;
    }

    /// <summary>The message for a hosted server whose Mods folder can't be changed.</summary>
    public static string LockedText(string? name, string serverError) =>
        $"The Mods folder on {(name is null ? "the server" : $"'{name}'")} can't be changed right now; the server is probably running. " +
        $"Stop it in your host's panel, wait until it shows as stopped, then try again. (The server said: {serverError})";

    /// <summary>Hosted servers lock their files while running; stop before changing anything, with the reason.</summary>
    private static void EnsureWritable(Session s)
    {
        if (!s.Config.IsRemote || ModsFolderAccess.Check(s.Install.FileSystem) is not { } error) return;
        throw new CliException(LockedText(s.Config.Name, error), Exit.ServerLocked);
    }

    private static string RestartNote(Session s) => s.Config.IsRemote
        ? "Start (or restart) the server from your host's panel so it loads the changes."
        : "Restart the server so it loads the changes.";

    // ---- builds --------------------------------------------------------------------------------------------------

    /// <summary>Your sources' mods (checked on GitHub) plus imported zips, read once per run.</summary>
    private async Task<IReadOnlyList<DiscoveredMod>> ModsAsync()
    {
        if (_mods is not null) return _mods;
        bool anySources = cfg.Sources.Users.Count + cfg.Sources.Orgs.Count + cfg.Sources.Repos.Count > 0;
        if (!anySources)
            Say("No mod sources yet; add them in the app (Settings > Mod sources). Only imported zips are available.");
        IReadOnlyList<DiscoveredMod> github = [];
        if (anySources)
        {
            Say("Checking GitHub for builds...");
            using var gh = CreateGitHub();
            _discovery = await new ModDiscovery(gh).DiscoverAsync(cfg.Sources);
            foreach (var e in _discovery.Errors) Say("GitHub: " + e);
            github = _discovery.Mods;
        }
        IReadOnlyList<ModBuild> imported;
        try
        {
            imported = new ImportedZips(Path.Combine(CacheDir, "imported")).List();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidModPackageException)
        {
            Say("Imported zips couldn't be read: " + ex.Message);
            imported = [];
        }
        return _mods = ImportedZips.Merge(github, imported);
    }

    private GitHubClient CreateGitHub() => new(SecretProtector.Unprotect(cfg.ProtectedReadToken), new FileEtagCache(Path.Combine(CacheDir, "http")));

    /// <summary>A mod's builds for a platform, newest first, following the pre-release setting.</summary>
    private List<ModBuild> BuildsFor(DiscoveredMod mod, ModTarget target) =>
        mod.Builds.Where(b => b.Version is not null && b.Assets.ContainsKey(target) && (IncludePrereleases || !b.Prerelease)).ToList();

    private static bool IsDevBuild(InstalledMod m) =>
        m.Owner == ModOwner.Sdmm && m.Marker?.SourceRepo?.StartsWith(ServerSync.SmrSourcePrefix, StringComparison.OrdinalIgnoreCase) != true;

    /// <summary>Asks before going on when a drive the downloads need (the game's, the cache's) is low on space. False when declined.</summary>
    private bool CheckDiskSpace(Session s, long downloadBytes)
    {
        if (InstallChecks.DiskSpaceWarning([s.Config.IsRemote ? null : s.Config.Path, CacheDir], downloadBytes) is not { } warning) return true;
        Say(warning);
        return Confirm("Install anyway?");
    }

    private PackageCache CreateCache() => new(Path.Combine(CacheDir, "packages"));

    /// <summary>
    /// Downloads (or reuses) the builds, runs the VirusTotal check when it's on, plans with the usual safety checks and
    /// installs. Returns false when stopped (declined, refused or flagged); errors throw.
    /// </summary>
    /// <param name="follow">Bring the change into the modpack this install follows (not when applying a modpack, which becomes the followed one).</param>
    private async Task<bool> InstallBuildsAsync(Session s, IReadOnlyList<ModBuild> builds, bool restartNote = true, bool follow = true, bool spaceChecked = false)
    {
        EnsureWritable(s);
        if (!spaceChecked && !CheckDiskSpace(s, builds.Sum(b => b.LocalZips is null && b.Assets.TryGetValue(s.Info.Target, out var x) ? x.Size : 0)))
            return false;
        var cache = CreateCache();
        var requests = await DownloadBuildsAsync(builds, s.Info.Target, cache);
        return await InstallRequestsAsync(s, requests, cache, restartNote, follow);
    }

    /// <summary>Downloads (or reuses from the cache) GitHub builds and imported zips for a platform.</summary>
    private async Task<List<InstallRequest>> DownloadBuildsAsync(IReadOnlyList<ModBuild> builds, ModTarget target, PackageCache cache)
    {
        var requests = new List<InstallRequest>();
        if (builds.Count == 0) return requests;
        using var gh = CreateGitHub();
        foreach (var b in builds)
        {
            if (!b.Assets.TryGetValue(target, out var asset))
                throw new CliException($"{b.ModReference} {b.Tag} has no {target} build.");
            if (b.LocalZips?.TryGetValue(target, out var localZip) == true)
            {
                Say($"{b.ModReference}: using imported {asset.Name} {b.Tag}");
                requests.Add(new InstallRequest(ModPackage.Open(localZip), new PackageSource(null, b.Tag, asset.Name)));
                continue;
            }
            Say($"{b.ModReference}: getting {asset.Name} ({asset.Size / 1048576.0:0.0} MB) from {b.RepoFullName} {b.Tag}");
            requests.Add(new InstallRequest(await cache.GetAsync(gh, b, target), new PackageSource(b.RepoFullName, b.Tag, asset.Name)));
        }
        return requests;
    }

    /// <summary>Plans (with the usual safety checks) and installs downloaded packages. False when stopped; errors throw.</summary>
    /// <param name="virusTotalChecked">The caller already ran the VirusTotal check.</param>
    private async Task<bool> InstallRequestsAsync(Session s, IReadOnlyList<InstallRequest> requests, PackageCache cache, bool restartNote = true,
        bool follow = true, bool virusTotalChecked = false)
    {
        if (requests.Count == 0) return true;
        if (!virusTotalChecked && !await VirusTotalAsync(requests)) return false;

        var smm = s.Config.IsRemote ? null : SmmState.Load(cfg.SmmDirectory);
        // A hosted server's mods were just read; planning from that list saves reading every mod again.
        var plan = new InstallPlanner().Plan(s.Install, requests, smm, s.Config.IsRemote ? s.Installed : null);
        foreach (var w in plan.Issues.Where(i => i.Level == IssueLevel.Warning)) Say("Note: " + w.Message);
        if (plan.IsBlocked)
        {
            foreach (var reason in plan.Issues.Where(i => i.Level == IssueLevel.Blocked).Select(i => i.Message).Distinct()) Say("Refused: " + reason);
            return false;
        }
        var confirmed = new HashSet<string>();
        if (plan.NeedingConfirmation.Count > 0)
        {
            foreach (var m in plan.NeedingConfirmation.Select(i => i.Message).Distinct()) Say("Problem: " + m);
            if (!Confirm("Install anyway?")) return false;
            foreach (var i in plan.NeedingConfirmation) confirmed.Add(i.Code);
        }
        var installer = new Installer(line => Say("  " + line));
        InstallResult result;
        try
        {
            // Leftovers from an install that was interrupted (crash, power loss); otherwise they'd stay forever.
            installer.CleanupStaging(s.Install);
            result = installer.Execute(plan, confirmed);
        }
        catch (Exception ex) when (s.Config.IsRemote && ModsFolderAccess.Check(s.Install.FileSystem) is { } lockError)
        {
            // The server locked the folder mid-install (it was started, say); the installer has rolled back.
            FileLog.WriteError("cli", "Locked during install", ex);
            throw new CliException(LockedText(s.Config.Name, lockError), Exit.ServerLocked);
        }
        Say($"Done: installed {result.Installed.Count}, already up to date {result.Skipped.Count}.");
        var changed = requests.Select(r => r.Package.ModReference).ToList();
        s.Rescan(changed);
        if (follow) FollowModpack(s, changed, []);
        var freed = cache.Prune(KeepBuildsPerAsset);
        if (freed > 0) Say($"Download cache: removed older builds ({freed / 1048576.0:0.0} MB freed; they can be downloaded again).");
        if (restartNote && s.IsServer && result.Installed.Count > 0) Say(RestartNote(s));
        return true;
    }

    /// <summary>Removes mods (SDMM's own; the installer refuses others) and records the change.</summary>
    private void Uninstall(Session s, IReadOnlyList<string> modRefs, bool follow = true)
    {
        if (modRefs.Count == 0) return;
        EnsureWritable(s);
        var installer = new Installer(line => Say("  " + line));
        foreach (var r in modRefs) installer.Uninstall(s.Install, r);
        s.Rescan(modRefs);
        if (follow) FollowModpack(s, modRefs, modRefs);
    }

    /// <summary>
    /// Like the app: the modpack this game or server follows (if any) takes in the mods this command installed or
    /// removed, so the app doesn't report them as changes made elsewhere.
    /// </summary>
    private void FollowModpack(Session s, IReadOnlyCollection<string> changed, IReadOnlyCollection<string> removed)
    {
        if (changed.Count == 0 || s.Config.ActiveModpack is not { } name ||
            cfg.Modpacks.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } pack)
            return;
        if (!ModpackIO.Follow(pack, s.Installed, s.IsServer, ServerSync.SmrSourcePrefix, changed, removed, DateTimeOffset.UtcNow)) return;
        cfg.Save(configPath);
        Say($"Updated the modpack '{pack.Name}' that '{s.Config.Name}' follows.");
    }

    /// <summary>The app's optional VirusTotal check (Settings > Security), for the files about to be installed.</summary>
    private async Task<bool> VirusTotalAsync(IReadOnlyList<InstallRequest> requests)
    {
        if (!cfg.VirusTotalEnabled || SecretProtector.Unprotect(cfg.ProtectedVirusTotalKey) is not { } key) return true;
        if (requests.Count == 0) return true;
        using var vt = new VirusTotalClient(key);
        var check = new VirusTotalCheck(vt, Path.Combine(CacheDir, "virustotal-checked.json"));
        var files = requests.Select(r => new VtFile($"{r.Package.ModReference} {r.Package.Descriptor.EffectiveVersion}", r.Package.ZipPath, r.Package.Sha256)).ToList();
        var results = await check.CheckAsync(files, cfg.VirusTotalUpload, new ConsoleProgress(s => Say(s)));
        foreach (var r in results.Where(r => r.Outcome != VtOutcome.AlreadyChecked))
            Say(r.Outcome switch
            {
                VtOutcome.Clean => $"VirusTotal: {r.File.Name} is clean ({r.Stats}).",
                VtOutcome.Flagged => $"VirusTotal: {r.File.Name} is FLAGGED ({r.Stats}). Report: {r.ReportUrl}",
                _ => $"VirusTotal: {r.File.Name} not checked: {r.Note}.",
            });
        var flagged = results.Where(r => r.Outcome == VtOutcome.Flagged).ToList();
        if (flagged.Count == 0) return true;
        bool go = a.AllowFlagged || (!a.Yes && Confirm("VirusTotal flags the file(s) above. Install anyway?"));
        if (!go)
        {
            if (a.Yes && !a.AllowFlagged) Say("Stopped: VirusTotal flags a file. Check the report; pass --allow-flagged to install anyway.");
            return false;
        }
        check.MarkAccepted(flagged.Select(r => r.File.Sha256));
        return true;
    }

    // ---- commands -------------------------------------------------------------------------------------------------

    private async Task<int> ListModsAsync()
    {
        var s = Open(Pick(a.On));
        var mods = await ModsAsync();
        var byRef = s.Installed.GroupBy(m => m.ModReference, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var rows = new List<string[]>();
        foreach (var mod in mods.OrderBy(m => m.ModReference, StringComparer.OrdinalIgnoreCase))
        {
            var newest = BuildsFor(mod, s.Info.Target).FirstOrDefault();
            if (newest is null) continue;
            byRef.TryGetValue(mod.ModReference, out var inst);
            rows.Add([mod.ModReference, inst?.Descriptor?.EffectiveVersion.ToString() ?? "-", newest.Tag, StatusOf(inst, newest),
                      newest.IsImported ? "imported zip" : newest.RepoFullName]);
        }
        // Dev builds installed here whose mod isn't in the sources any more.
        foreach (var inst in s.Installed.Where(m => IsDevBuild(m) && !rows.Any(r => r[0].Equals(m.ModReference, StringComparison.OrdinalIgnoreCase))))
            rows.Add([inst.ModReference, inst.Descriptor?.EffectiveVersion.ToString() ?? "?", "-", "Not in your sources", inst.Marker?.SourceRepo ?? (inst.Marker?.AdoptedFrom is null ? "imported zip" : "-")]);
        Say($"{s.Config.Name} ({s.Info.Target}, {s.Installed.Count} mods installed in total):");
        if (rows.Count == 0) Say("No dev mods from your sources for this platform.");
        else Table(["Mod", "Installed", "Newest", "Status", "Source"], rows);

        var problems = ModHealth.Check(s.Installed, s.Info.Changelist, s.Config.IsRemote ? null : SmmState.Load(cfg.SmmDirectory), s.Config.IsRemote ? null : s.Config.Path);
        var listed = rows.Select(r => r[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (modRef, list) in problems.Where(p => listed.Contains(p.Key)))
            foreach (var p in list) Say($"Problem: {p.Message}");
        if (DependencyFixer.FindUnmet(s.Installed).Count > 0)
            Say($"Some dependencies are missing or outdated; '{Program.ExeName} deps' installs the ones your sources have.");
        return Exit.Ok;
    }

    private static string StatusOf(InstalledMod? inst, ModBuild newest) => inst switch
    {
        null => "Not installed",
        { Owner: ModOwner.Smm } => "Installed by SMM",
        { Owner: ModOwner.Unmanaged } => "Installed by hand or by the host",
        { Descriptor: null } => "Damaged copy",
        _ when newest.Version! > inst.Descriptor!.EffectiveVersion => "Update available",
        _ when newest.Version == inst.Descriptor!.EffectiveVersion => "Up to date",
        _ => "Other version",
    };

    private async Task<int> InstallAsync()
    {
        if (a.Positional.Count is 0 or > 2) throw new CliException("Usage: install <mod> [<version>]", Exit.Usage);
        var s = Open(Pick(a.On));
        var target = s.Info.Target;
        var mod = (await ModsAsync()).FirstOrDefault(m => m.ModReference.Equals(a.Positional[0], StringComparison.OrdinalIgnoreCase))
                  ?? throw new CliException($"'{a.Positional[0]}' isn't among your sources' mods or imported zips. Run 'mods' to see them.", Exit.Usage);
        var builds = BuildsFor(mod, target);
        ModBuild? build;
        if (a.Positional.Count == 2)
        {
            var wanted = a.Positional[1].TrimStart('v', 'V');
            build = mod.Builds.FirstOrDefault(b => b.Assets.ContainsKey(target) &&
                                                   (b.Tag.TrimStart('v', 'V').Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
                                                    (SemVersion.TryParse(wanted, out var v) && b.Version == v)))
                    ?? throw new CliException($"{mod.ModReference} has no {target} build '{a.Positional[1]}'. Builds: {string.Join(", ", builds.Select(b => b.Tag))}", Exit.Usage);
        }
        else build = builds.FirstOrDefault() ?? throw new CliException($"{mod.ModReference} has no {target} build.", Exit.Stopped);

        // As in the app, no "are you sure" for a server: the command is the decision. Real problems still ask.
        return await InstallBuildsAsync(s, [build]) ? Exit.Ok : Exit.Stopped;
    }

    private Task<int> RemoveAsync()
    {
        if (a.Positional.Count != 1) throw new CliException("Usage: remove <mod>", Exit.Usage);
        var s = Open(Pick(a.On));
        var mod = s.Installed.FirstOrDefault(m => m.ModReference.Equals(a.Positional[0], StringComparison.OrdinalIgnoreCase))
                  ?? throw new CliException($"{a.Positional[0]} isn't installed on '{s.Config.Name}'.", Exit.Stopped);
        if (mod.Owner != ModOwner.Sdmm)
            throw new CliException($"{mod.ModReference} wasn't installed by {Product.Short} ({(mod.Owner == ModOwner.Smm ? "SMM manages it" : "it was installed by hand or by the host")}), so it's left alone.", Exit.Stopped);
        if (InstallChecks.DependentsWarning(s.Installed, [mod.ModReference]) is { } deps) Say(deps);
        if (!Confirm($"Remove {mod.ModReference} {mod.Descriptor?.EffectiveVersion} from '{s.Config.Name}'? The build stays in the download cache."))
            return Task.FromResult(Exit.Stopped);
        Uninstall(s, [mod.ModReference]);
        Say($"Removed {mod.ModReference}.");
        if (s.IsServer) Say(RestartNote(s));
        return Task.FromResult(Exit.Ok);
    }

    private async Task<int> UpdateAsync()
    {
        var s = Open(Pick(a.On));
        var mods = (await ModsAsync()).ToDictionary(m => m.ModReference, StringComparer.OrdinalIgnoreCase);
        var updates = new List<(InstalledMod Have, ModBuild Newest)>();
        foreach (var inst in s.Installed.Where(m => IsDevBuild(m) && m.Descriptor is not null))
            if (mods.TryGetValue(inst.ModReference, out var mod) && BuildsFor(mod, s.Info.Target).FirstOrDefault() is { } newest &&
                newest.Version! > inst.Descriptor!.EffectiveVersion)
                updates.Add((inst, newest));
        if (updates.Count == 0)
        {
            Say($"Every dev build on '{s.Config.Name}' is up to date.");
            return Exit.Ok;
        }
        foreach (var (have, newest) in updates) Say($"  {have.ModReference}: {have.Descriptor!.EffectiveVersion} -> {newest.Tag}");
        if (!Confirm($"Update {updates.Count} dev build{(updates.Count == 1 ? "" : "s")} on '{s.Config.Name}'?")) return Exit.Stopped;
        return await InstallBuildsAsync(s, updates.Select(u => u.Newest).ToList()) ? Exit.Ok : Exit.Stopped;
    }

    /// <summary>
    /// Installs the dependencies that are missing or too old, for one mod or for every installed mod, from your sources
    /// and imported zips; the rest are listed with why. Shows the whole plan first.
    /// </summary>
    private async Task<int> DependenciesAsync()
    {
        if (a.Positional.Count > 1) throw new CliException("Usage: deps [<mod>]", Exit.Usage);
        var s = Open(Pick(a.On));
        if (a.Positional.Count == 1 && !s.Installed.Any(m => m.ModReference.Equals(a.Positional[0], StringComparison.OrdinalIgnoreCase)))
            throw new CliException($"{a.Positional[0]} isn't installed on '{s.Config.Name}'.", Exit.Stopped);
        var needs = DependencyFixer.FindUnmet(s.Installed, a.Positional.Count == 1 ? [a.Positional[0]] : null);
        if (needs.Count == 0)
        {
            Say("No dependencies are missing or outdated.");
            return Exit.Ok;
        }
        var fixes = DependencyFixer.Plan(needs, await ModsAsync(), s.Info.Target, IncludePrereleases);
        var fixable = fixes.Where(f => f.Build is not null).ToList();
        var cant = fixes.Where(f => !f.CanFix).ToList();
        foreach (var f in fixable)
            Say($"  install {f.Need.ModReference} {f.Build!.Tag} from {(f.Build.IsImported ? "an imported zip" : f.Build.RepoFullName)}");
        foreach (var f in cant) Say($"  can't install {f.Need.Describe()}: {f.WhyNot}");
        if (fixable.Count == 0) return Exit.Stopped;
        if (!Confirm($"Install {fixable.Count} dependenc{(fixable.Count == 1 ? "y" : "ies")} into '{s.Config.Name}'?")) return Exit.Stopped;
        if (!await InstallBuildsAsync(s, fixable.Select(f => f.Build!).ToList())) return Exit.Stopped;
        var still = DependencyFixer.FindUnmet(s.Installed, a.Positional.Count == 1 ? [a.Positional[0]] : null);
        if (still.Count > 0)
            Say($"Still missing or outdated: {string.Join(", ", still.Select(n => n.Describe()))}. A dependency's own dependencies show up once it's installed; run 'deps' again.");
        return cant.Count > 0 || still.Count > 0 ? Exit.Stopped : Exit.Ok;
    }

    private async Task<int> MatchAsync()
    {
        var gameConfig = Pick(a.Game);
        var serverConfig = Pick(a.Server, server: true);
        if (gameConfig == serverConfig) throw new CliException("--game and --server are the same install.", Exit.Usage);
        bool changeServer = a.Change == "server";
        var direction = changeServer ? SyncDirection.ServerMatchesGame : SyncDirection.GameMatchesServer;
        var server = Open(serverConfig);
        var game = Open(gameConfig);
        var target = changeServer ? server : game;
        var other = changeServer ? game : server;
        var mods = new DiscoveryResult(await ModsAsync(), [], []);
        IReadOnlyList<SyncItem> Compare() => ServerSync.Compare(server.Installed, game.Installed, mods, target.Info.Target, direction);
        var items = Compare();

        Say($"Comparing '{game.Config.Name}' (game) with '{server.Config.Name}' (server); changing {(changeServer ? "the server" : "the game")}:");
        Table(["Mod", "Server", "Game", "Status", "Details"], items
            .OrderBy(i => i.Status is SyncStatus.Install or SyncStatus.Remove ? 0 : i.Status == SyncStatus.InSync ? 2 : 1)
            .ThenBy(i => i.ModReference, StringComparer.OrdinalIgnoreCase)
            .Select(i => new[] { i.ModReference, i.ServerVersion ?? "-", i.LocalVersion ?? "-", StatusText(i.Status), i.Message }).ToList(), wrapLast: true);

        var installs = items.Where(i => i.Status == SyncStatus.Install && i.Build is not null).Select(i => i.Build!).ToList();
        var removes = items.Where(i => i.Status == SyncStatus.Remove).Select(i => i.ModReference).ToList();
        int byHand = items.Count(i => i.Status is SyncStatus.BuildNotFound or SyncStatus.ManagedElsewhere or SyncStatus.FromSmr);
        if (installs.Count + removes.Count == 0)
        {
            Say(byHand == 0 ? "They match; SML should let you join." : $"Nothing {Product.Short} can change; {byHand} line(s) need fixing by hand (see Details).");
            return byHand == 0 ? Exit.Ok : Exit.Stopped;
        }
        var plan = new List<string>();
        if (installs.Count > 0) plan.Add("install " + string.Join(", ", installs.Select(b => $"{b.ModReference} {b.Tag}")));
        if (removes.Count > 0) plan.Add("remove " + string.Join(", ", removes));
        if (InstallChecks.DependentsWarning(target.Installed, removes) is { } deps) Say(deps);
        if (!Confirm($"Change '{target.Config.Name}' to match '{other.Config.Name}': {string.Join("; ", plan)}?")) return Exit.Stopped;

        if (installs.Count > 0 && !await InstallBuildsAsync(target, installs, restartNote: false)) return Exit.Stopped;
        Uninstall(target, removes);
        int left = Compare().Count(i => i.Status is SyncStatus.Install or SyncStatus.Remove or SyncStatus.BuildNotFound or SyncStatus.ManagedElsewhere or SyncStatus.FromSmr);
        Say($"Finished: {installs.Count} installed, {removes.Count} removed. " +
            (left == 0 ? "Everything that could be matched now matches." : $"{left} line(s) still differ."));
        if (target.IsServer) Say(RestartNote(target));
        return left > 0 ? Exit.Stopped : Exit.Ok;
    }

    private static string StatusText(SyncStatus s) => s switch
    {
        SyncStatus.InSync => "In sync",
        SyncStatus.Install => "Install",
        SyncStatus.Remove => "Remove",
        SyncStatus.ServerOnly => "Server only",
        SyncStatus.ClientOnly => "Game only",
        SyncStatus.BuildNotFound => "Build not found",
        SyncStatus.FromSmr => "Install with SMM",
        _ => "Managed elsewhere",
    };

    /// <summary>
    /// Applies a modpack. As in the app, mods that can't be found are left out and listed, and the rest is applied;
    /// with --newest a saved modpack is updated to the newer versions it installed.
    /// </summary>
    private async Task<int> ApplyModpackAsync()
    {
        if (a.Positional.Count != 1) throw new CliException("Usage: modpack <name or .modpack.json file>", Exit.Usage);
        var arg = a.Positional[0];
        Modpack pack = File.Exists(arg)
            ? ModpackIO.Import(File.ReadAllText(arg), DateTimeOffset.Now)
            : cfg.Modpacks.FirstOrDefault(p => p.Name.Equals(arg, StringComparison.OrdinalIgnoreCase))
              ?? throw new CliException($"No modpack is named '{arg}' (saved: {string.Join(", ", cfg.Modpacks.Select(p => $"'{p.Name}'"))}), and there's no such file.", Exit.Usage);
        bool saved = cfg.Modpacks.Contains(pack);
        var s = Open(Pick(a.On));
        var target = s.Info.Target;
        var installed = s.Installed;

        var wanted = pack.Mods.Where(m => m.Enabled && m.AppliesTo(s.IsServer)).ToList();
        var all = (await ModsAsync()).ToDictionary(m => m.ModReference, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<ModBuild> Candidates(ModpackMod m) =>
            ModpackVersions.Candidates(all.TryGetValue(m.ModReference, out var dm) ? dm : null, m, target);
        // --newest: newer builds than the saved versions, following the pre-release setting (SMR mods are SMM's).
        var targets = new Dictionary<string, SemVersion>(StringComparer.OrdinalIgnoreCase);
        if (a.Newest)
            foreach (var m in wanted.Where(m => m.Source != ModpackSource.Smr))
                if (ModpackVersions.Newer(Candidates(m), m, IncludePrereleases) is { } newer)
                {
                    targets[m.ModReference] = newer.Newest;
                    Say($"Newer: {m.ModReference} {newer.Saved} -> {newer.Newest}");
                }
        var changes = ModpackPlanner.Plan(pack, installed, s.IsServer, a.RemoveOthers, targets);
        var skipped = changes.Skipped.Select(x => $"{x.Mod} ({x.Why})").ToList();
        skipped.AddRange(changes.Install.Where(m => m.Source == ModpackSource.Smr).Select(m => $"{m.ModReference} (comes from SMR; install it with SMM)"));
        var builds = new List<ModBuild>();
        var notFound = new List<string>();
        var missingRepos = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in changes.Install.Where(m => m.Source != ModpackSource.Smr))
        {
            var version = targets.TryGetValue(m.ModReference, out var t) ? t : ModpackVersions.Saved(m);
            var build = ModpackVersions.Pick(Candidates(m), m, version, IncludePrereleases);
            if (build is not null) builds.Add(build);
            else
            {
                notFound.Add(ModpackVersions.NotFoundReason(m, target, _discovery?.ScannedRepos ?? [], cfg.Sources));
                if (m.Source == ModpackSource.GitHub && m.Repo is { Length: > 0 } repo && !cfg.Sources.Covers(repo)) missingRepos.Add(repo);
            }
        }
        var remove = changes.Remove;

        void SaveNewerVersions(IEnumerable<string> nowAtTarget)
        {
            if (!saved) return;
            var updated = ModpackVersions.SaveNewerVersions(pack, targets, nowAtTarget);
            if (updated.Count == 0) return;
            cfg.Save(configPath);
            Say($"The modpack '{pack.Name}' now saves the newer versions of {string.Join(", ", updated)}.");
        }

        foreach (var n in notFound) Say("Can't be installed, left out: " + n);
        if (missingRepos.Count > 0) Say($"To install those, add {string.Join(", ", missingRepos)} to your sources in the app (Settings > Mod sources).");
        foreach (var x in skipped) Say("Skipped: " + x);
        if (changes.KeptForeign.Count > 0)
            Say($"Left alone (not in the modpack, but installed by SMM, the host or by hand): {string.Join(", ", changes.KeptForeign)}");
        if (builds.Count + remove.Count == 0)
        {
            SaveNewerVersions(changes.Unchanged);
            Say(notFound.Count > 0 ? $"Nothing else to change on '{s.Config.Name}'." : $"'{s.Config.Name}' already matches '{pack.Name}'.");
            return notFound.Count > 0 ? Exit.Stopped : Exit.Ok;
        }
        string Current(string modRef) => installed.FirstOrDefault(i => i.ModReference.Equals(modRef, StringComparison.OrdinalIgnoreCase))?.Descriptor?.EffectiveVersion is { } v ? $" (replaces {v})" : "";
        foreach (var b in builds) Say($"  install {b.ModReference} {b.Tag} from {(b.IsImported ? "an imported zip" : b.RepoFullName)}{Current(b.ModReference)}");
        foreach (var r in remove) Say($"  remove {r} (not in the modpack)");
        if (InstallChecks.DependentsWarning(installed, remove) is { } deps) Say(deps);
        if (notFound.Count > 0) Say("Mods that need the ones left out won't load until those are installed.");
        if (!CheckDiskSpace(s, builds.Sum(b => b.LocalZips is null ? b.Assets[target].Size : 0))) return Exit.Stopped;
        if (!Confirm($"Apply '{pack.Name}' to '{s.Config.Name}'?")) return Exit.Stopped;

        // A saved modpack becomes the one this install follows, so these changes aren't recorded in the one it followed before.
        if (builds.Count > 0 && !await InstallBuildsAsync(s, builds, restartNote: false, follow: !saved, spaceChecked: true)) return Exit.Stopped;
        Uninstall(s, remove, follow: !saved);
        Say($"Applied '{pack.Name}': {builds.Count} installed or changed, {remove.Count} removed, {skipped.Count + notFound.Count} skipped.");
        if (saved && s.Config.ActiveModpack != pack.Name)
        {
            // As in the app: a saved modpack that was applied is the one this game or server follows from now on.
            s.Config.ActiveModpack = pack.Name;
            cfg.Save(configPath);
            Say($"'{s.Config.Name}' now follows the modpack '{pack.Name}'.");
        }
        // Updated to newer versions: the modpack keeps them, as it would for any update made while it's followed.
        SaveNewerVersions(changes.Unchanged.Concat(builds.Select(b => b.ModReference)));
        if (s.IsServer) Say(RestartNote(s));
        return notFound.Count > 0 ? Exit.Stopped : Exit.Ok;
    }

    // ---- tables ----------------------------------------------------------------------------------------------------

    /// <summary>Plain-text columns. With <paramref name="wrapLast"/>, the last column wraps to the console width.</summary>
    private static void Table(string[] header, IReadOnlyList<string[]> rows, bool wrapLast = false)
    {
        int cols = header.Length;
        var widths = Enumerable.Range(0, cols).Select(i => Math.Max(header[i].Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
        int width = 120;
        try { if (!Console.IsOutputRedirected) width = Math.Max(60, Console.WindowWidth - 1); }
        catch (IOException) { }
        if (wrapLast) widths[cols - 1] = Math.Max(20, width - widths.Take(cols - 1).Sum() - 2 * (cols - 1));
        string Line(string[] cells)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < cols; i++)
            {
                var text = cells[i];
                if (wrapLast && i == cols - 1) sb.Append(text);
                else sb.Append(i == cols - 1 ? text : text.PadRight(widths[i] + 2));
            }
            return sb.ToString().TrimEnd();
        }
        Say(Line(header));
        Say(Line(header.Select((h, i) => new string('-', wrapLast && i == cols - 1 ? Math.Min(widths[i], 40) : widths[i])).ToArray()));
        foreach (var r in rows)
        {
            if (!wrapLast || r[cols - 1].Length <= widths[cols - 1])
            {
                Say(Line(r));
                continue;
            }
            // Wrap the last column under itself.
            var words = r[cols - 1].Split(' ');
            var lines = new List<string>();
            var current = new StringBuilder();
            foreach (var w in words)
            {
                if (current.Length > 0 && current.Length + 1 + w.Length > widths[cols - 1]) { lines.Add(current.ToString()); current.Clear(); }
                if (current.Length > 0) current.Append(' ');
                current.Append(w);
            }
            if (current.Length > 0) lines.Add(current.ToString());
            var first = r.ToArray();
            first[cols - 1] = lines[0];
            Say(Line(first));
            var indent = new string(' ', widths.Take(cols - 1).Sum() + 2 * (cols - 1));
            foreach (var l in lines.Skip(1)) Say(indent + l);
        }
    }
}
