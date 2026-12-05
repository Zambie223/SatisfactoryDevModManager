using Sdmm.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using Sdmm.Core.Config;
using Sdmm.Core.Discovery;
using Sdmm.Core.Installs;

namespace Sdmm.App.ViewModels;

/// <summary>A configured game install, as shown in the install pickers and the Installs tab.</summary>
public sealed partial class InstallItem : ObservableObject
{
    public InstallConfig Config { get; }

    [ObservableProperty] private string _status = "";

    public InstallItem(InstallConfig config)
    {
        Config = config;
        IsServer = config.IsRemote || IsLocalDedicatedServer(config.Path);
    }

    public string Name => Config.Name;
    public bool IsRemote => Config.IsRemote;

    /// <summary>
    /// A dedicated server: any remote install (a rented host over SFTP/FTP), or a local folder holding the dedicated
    /// server (FactoryServer) rather than the game. Servers are managed in Server mode; games in "My game" mode.
    /// </summary>
    public bool IsServer { get; }

    private static bool IsLocalDedicatedServer(string path)
    {
        try
        {
            return Sdmm.Core.Installs.GameInstall.Local("", path).Detect().Target != Sdmm.Core.Packaging.ModTarget.Windows;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false; // missing or unreadable folder: keep it with the games, where its status shows the problem
        }
    }
    public string Location => Config.Kind switch
    {
        InstallKind.Local => Config.Path,
        InstallKind.Sftp => $"sftp://{Config.User}@{Config.Host}:{Config.Port ?? 22}{Config.Path}",
        _ => $"{(Config.UseFtps ? "ftps" : "ftp")}://{Config.User}@{Config.Host}:{Config.Port ?? 21}{Config.Path}",
    };
    /// <summary>
    /// The address without the login name, for places that end up in screenshots (the server banner). The full form,
    /// with the user, is in <see cref="Location"/> for Settings.
    /// </summary>
    public string DisplayLocation => Config.Kind switch
    {
        InstallKind.Local => Config.Path,
        InstallKind.Sftp => $"sftp://{Config.Host}{(Config.Port is { } p and not 22 ? $":{p}" : "")}{Config.Path}",
        _ => $"{(Config.UseFtps ? "ftps" : "ftp")}://{Config.Host}{(Config.Port is { } p and not 21 ? $":{p}" : "")}{Config.Path}",
    };

    public string Kind => Config.Kind switch
    {
        InstallKind.Local => IsServer ? "Server on this PC" : "Game",
        InstallKind.Sftp => "Hosted server (SFTP)",
        _ => Config.UseFtps ? "Hosted server (FTPS)" : "Hosted server (FTP)",
    };

    /// <summary>Raised when a setting was edited in the list (launch options), so the caller saves the settings.</summary>
    public event Action<InstallItem>? Edited;

    /// <summary>Launch options apply to games only; SDMM doesn't start servers.</summary>
    public bool CanHaveLaunchOptions => !IsServer;

    /// <summary>
    /// The switches Play passes to the game exe, edited in Settings → Games &amp; servers. One line: line breaks become
    /// spaces, and surrounding spaces are dropped.
    /// </summary>
    public string LaunchOptions
    {
        get => Config.LaunchOptions ?? "";
        set
        {
            var clean = string.Join(' ', (value ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
            if (clean == (Config.LaunchOptions ?? "")) return;
            Config.LaunchOptions = clean.Length == 0 ? null : clean;
            OnPropertyChanged();
            Edited?.Invoke(this);
        }
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Location));
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(IsRemote));
    }

    public override string ToString() => Name;
}

/// <summary>One choice in a mod row's version dropdown.</summary>
public sealed class BuildOption(ModBuild build)
{
    public ModBuild Build { get; } = build;
    public string Display =>
        $"{Build.Tag}{(Build.Prerelease ? " (pre)" : "")}  ·  {(Build.IsImported ? "imported zip" : Build.RepoFullName)}" +
        (Build.PublishedAt is { } d ? $"  ·  {d.LocalDateTime:yyyy-MM-dd}" : "");
    public override string ToString() => Display;
}

public enum ModState { NotInstalled, Installed, UpdateAvailable, OtherVersion, ManagedBySmm, Manual, NoBuilds }

/// <summary>One mod in the mod list, for the selected install.</summary>
public sealed partial class ModRow : ObservableObject
{
    public string ModReference { get; }
    public DiscoveredMod? Discovered { get; }
    public InstalledMod? Installed { get; }
    public IReadOnlyList<BuildOption> Builds { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(ActionText))]
    [NotifyPropertyChangedFor(nameof(ReleaseNotes))]
    [NotifyPropertyChangedFor(nameof(WebUrl))]
    [NotifyPropertyChangedFor(nameof(InstallTip))]
    [NotifyPropertyChangedFor(nameof(InstallSourceText))]
    private BuildOption? _selectedBuild;

    /// <summary>Dev builds from your sources (GitHub releases or imported zips) exist for this platform.</summary>
    public bool HasDevBuilds => Builds.Count > 0;

    /// <summary>Says plainly where Install takes the mod from.</summary>
    public string InstallSourceText => HasDevBuilds ? $"Installs from {(SelectedBuild?.Build.IsImported == true ? "an imported zip" : SelectedBuild?.Build.RepoFullName ?? "your GitHub sources")}." : "";

    /// <summary>True when the list is for a server; changes how mods installed outside SDMM are described.</summary>
    public bool OnServer { get; }

    /// <summary>Problems found with the installed copy (see Sdmm.Core.Installs.ModHealth). Empty when fine or not installed.</summary>
    public IReadOnlyList<ModProblem> Problems { get; }

    public ModRow(string modReference, DiscoveredMod? discovered, InstalledMod? installed, IReadOnlyList<BuildOption> builds,
        bool onServer = false, IReadOnlyList<ModProblem>? problems = null)
    {
        ModReference = modReference;
        Discovered = discovered;
        Installed = installed;
        Builds = builds;
        OnServer = onServer;
        Problems = problems ?? [];
        // Default selection: the newest build when it's newer than what's installed, so updating is one click; otherwise
        // the installed build if it's listed (a marker without a repo means an imported zip), else the newest.
        var newest = builds.FirstOrDefault(b => b.Build.Version is not null);
        var current = builds.FirstOrDefault(b => installed?.Marker is { } m && b.Build.Tag == m.SourceTag &&
                                                 (m.SourceRepo is null ? b.Build.IsImported : b.Build.RepoFullName == m.SourceRepo));
        _selectedBuild = newest?.Build.Version is { } latest && installed?.Descriptor?.EffectiveVersion is { } have && latest > have
            ? newest
            : current ?? newest;
    }

    /// <summary>"owner/repo" of the newest GitHub build (or of the installed one), else "" for mods only known from imported zips.</summary>
    public string Source => Discovered?.Builds.FirstOrDefault(b => !b.IsImported)?.RepoFullName ?? Installed?.Marker?.SourceRepo ?? "";

    /// <summary>Dev builds come from a GitHub source, or the installed copy is one SDMM got from GitHub.</summary>
    public bool FromGitHub => Discovered?.Builds.Any(b => !b.IsImported) == true ||
                              Installed is { Owner: ModOwner.Sdmm, Marker.SourceRepo: { } repo } && !IsFromSmr && repo.Contains('/');

    /// <summary>An imported zip has it, or the installed copy is one SDMM installed from a zip.</summary>
    public bool FromZip => Discovered?.Builds.Any(b => b.IsImported) == true ||
                           Installed is { Owner: ModOwner.Sdmm, Marker: { SourceRepo: null, IsAdoptedCopy: false } };

    /// <summary>When the newest dev build or SMR release came out, for sorting.</summary>
    public DateTimeOffset? NewestReleaseDate =>
        new[] { Latest?.Build.PublishedAt, Smr?.LatestReleaseDate }.Where(d => d is not null).Max();

    /// <summary>Where it can be installed from, for the list row ("GitHub · imported zip").</summary>
    public string AvailableText
    {
        get
        {
            var from = new List<string>();
            if (Discovered?.Builds.Any(b => !b.IsImported) == true) from.Add("GitHub");
            if (Discovered?.Builds.Any(b => b.IsImported) == true) from.Add("imported zip");
            return from.Count == 0 ? "" : "Available: " + string.Join(" · ", from);
        }
    }

    /// <summary>The row's "where from" line: what it can be installed from, then who installed the copy here.</summary>
    public string SourceLine => string.Join("   ·   ", new[] { AvailableText, InstalledByText }.Where(t => t.Length > 0));

    /// <summary>Who installed the copy here and where it came from, for the list row; empty when not installed.</summary>
    public string InstalledByText => Installed switch
    {
        null => "",
        { Owner: ModOwner.Smm } => "Installed by SMM",
        { Owner: ModOwner.Unmanaged } => OnServer ? "Installed by the host or by hand" : "Installed by hand",
        { Marker: { IsAdoptedCopy: true } } => $"Managed by {Product.Short}",
        _ when IsFromSmr => $"Managed by {Product.Short}",
        { Marker.SourceRepo: null } => $"Installed by {Product.Short} from a zip",
        _ => $"Installed by {Product.Short} from GitHub",
    };

    /// <summary>
    /// Marked as managed here (.sdmm.json) but not a dev build: another tool that shares the marker took it over or
    /// installed it from SMR. Labelled plainly as managed, without where it came from; it can be removed, not updated.
    /// </summary>
    public bool IsTakenOverOrFromSmr => Installed is { Owner: ModOwner.Sdmm, Marker: { } m } && (m.IsAdoptedCopy || IsFromSmr);

    public string InstalledText => Installed switch
    {
        null => "—",
        { Owner: ModOwner.Sdmm } m when IsTakenOverOrFromSmr => $"{m.Descriptor?.EffectiveVersion.ToString() ?? "?"}  ({Product.Short})",
        { Owner: ModOwner.Sdmm } m => $"{m.Descriptor?.EffectiveVersion.ToString() ?? "?"}  (dev{(m.Marker?.SourceTag is { } t ? ", " + t : "")})",
        { Owner: ModOwner.Smm } m => $"{m.Descriptor?.EffectiveVersion.ToString() ?? "?"}  (SMM)",
        var m => $"{m.Descriptor?.EffectiveVersion.ToString() ?? "?"}  (manual)",
    };

    /// <summary>Newest installable build shown (the list already honours the prerelease toggle).</summary>
    public BuildOption? Latest => Builds.FirstOrDefault(b => b.Build.Version is not null);

    private Sdmm.Core.Versioning.SemVersion? InstalledSemVer => Installed?.Descriptor?.EffectiveVersion;

    /// <summary>Status for the list: compares what is installed with the newest build available.</summary>
    public ModState State
    {
        get
        {
            if (Installed is { Owner: ModOwner.Smm }) return ModState.ManagedBySmm;
            if (Installed is { Owner: ModOwner.Unmanaged }) return ModState.Manual;
            if (Installed is null) return Latest is null ? ModState.NoBuilds : ModState.NotInstalled;
            // Installed from SMR: updated with the tool that installed it.
            if (IsFromSmr) return ModState.Installed;
            var latest = Latest?.Build.Version;
            var iv = InstalledSemVer;
            if (latest is null || iv is null) return ModState.Installed;
            if (latest > iv) return ModState.UpdateAvailable;
            return latest == iv ? ModState.Installed : ModState.OtherVersion;
        }
    }

    public string StateText => State switch
    {
        ModState.ManagedBySmm => "Managed by SMM",
        ModState.Manual => OnServer ? "Installed by the host or by hand" : $"Installed outside {Product.Short}",
        ModState.NotInstalled => "Not installed",
        ModState.NoBuilds => "No builds for this platform",
        ModState.UpdateAvailable => $"Update available: {Latest?.Build.Tag}",
        ModState.OtherVersion => "Newer than the latest listed build",
        _ => "Installed",
    };

    /// <summary>Longer explanation shown in the details panel.</summary>
    public string StateDetail => State switch
    {
        ModState.ManagedBySmm => OnServer
            ? $"SMM installed this mod on the server, so {Product.Short} won't change it. Update or remove it in SMM; to test a dev build here, remove it from the server's SMM profile first."
            : $"SMM installed this mod, so {Product.Short} won't change it. To test a dev build, remove it from your SMM profile and apply in SMM, then install it here.",
        ModState.Manual => OnServer
            ? $"This mod wasn't installed by {Product.Short} or SMM: most likely your host's own mod tool, or someone copied it in by hand. {Product.Short} won't change it; update or remove it where it was installed (for a host's tool, in the host's panel)."
            : $"This mod wasn't installed by {Product.Short} or SMM (it was copied in by hand or by another tool), so {Product.Short} won't change it. Delete its folder yourself if you want {Product.Short} to manage it.",
        ModState.NoBuilds => "No release has a build for this install's platform" + (Discovered is null ? " (it is no longer in your sources)." : "."),
        _ => "",
    };

    // ---- who manages it, and what's wrong with it -------------------------------------------------------------

    /// <summary>Short tag next to the name saying who installed the mod; empty when it isn't installed.</summary>
    public string OwnerBadge => Installed?.Owner switch
    {
        null => "",
        ModOwner.Sdmm => IsTakenOverOrFromSmr ? Product.Short : $"{Product.Short} dev",
        ModOwner.Smm => "SMM",
        _ => OnServer ? "Host / manual" : "Manual",
    };

    public System.Windows.Media.Brush OwnerBadgeBrush =>
        (System.Windows.Media.Brush)System.Windows.Application.Current.Resources[Installed?.Owner switch
        {
            ModOwner.Sdmm => "AccentBrush",
            ModOwner.Smm => "InfoBrush",
            _ => "MutedBrush",
        }];

    public string OwnerBadgeTip => Installed?.Owner switch
    {
        ModOwner.Sdmm => $"Managed by {Product.Short} (marked with .sdmm.json); {Product.Short} can update or remove it.",
        ModOwner.Smm => "Installed by SMM (marked with .smm); manage it in SMM.",
        null => "",
        _ => OnServer ? $"Installed by your host's mod tool or by hand; {Product.Short} leaves it alone." : $"Installed by hand or by another tool; {Product.Short} leaves it alone.",
    };

    public bool HasProblems => Problems.Count > 0 || SmrProblem is not null;

    /// <summary>The install's game branch, for picking SMR's report (set by the list before <see cref="Smr"/>).</summary>
    public GameBranch Branch { get; set; }

    /// <summary>
    /// The installed copy is a dev build (from GitHub or an imported zip). SMR's reports are about its published release,
    /// so they don't apply to these.
    /// </summary>
    public bool IsDevBuildCopy => Installed is { Owner: ModOwner.Sdmm } i && !IsFromSmr && i.Marker?.IsAdoptedCopy != true;

    /// <summary>
    /// SMR's report that the installed mod is broken or damaged on this install's branch, for copies that came from SMR
    /// (installed by SMM, the host, by hand, or from SMR). Null when SMR reports no problem.
    /// </summary>
    public Sdmm.Core.Smr.SmrReport? SmrProblem =>
        Smr is not null && Installed?.Descriptor is not null && !IsDevBuildCopy ? Sdmm.Core.Smr.SmrReport.For(Smr, Branch) : null;

    /// <summary>Red for a mod SMR reports as broken, otherwise the warning colour.</summary>
    public System.Windows.Media.Brush ProblemBrush => (System.Windows.Media.Brush)System.Windows.Application.Current.Resources[
        SmrProblem?.Level == Sdmm.Core.Smr.SmrReportLevel.Broken ? "BadBrush" : "WarnBrush"];

    private IEnumerable<(string Short, string Message)> AllProblems =>
        (SmrProblem is { } r ? [(r.Short, r.Message)] : Array.Empty<(string, string)>())
        .Concat(Problems.Select(p => (p.Short, p.Message)));

    /// <summary>A required dependency is missing or the wrong version (offers "Install missing dependencies").</summary>
    public bool HasUnmetDependencies => Problems.Any(p => p.Code is "DEPENDENCY_MISSING" or "DEPENDENCY_VERSION");

    /// <summary>The first problem in a few words, for the list ("Needs SML ^3.12.0 (+1 more)").</summary>
    public string ProblemShort => AllProblems.ToList() is { Count: > 0 } all ? all[0].Short + (all.Count > 1 ? $" (+{all.Count - 1} more)" : "") : "";

    /// <summary>Every problem, explained, for the details panel.</summary>
    public string ProblemsText => string.Join("\n\n", AllProblems.Select(p => "• " + p.Message));

    /// <summary>Tooltip on the Install buttons: why it's disabled, when it is.</summary>
    public string InstallTip => Installed?.Owner switch
    {
        ModOwner.Smm => $"Managed by SMM: {Product.Short} won't install over it. Change it in SMM.",
        ModOwner.Unmanaged => OnServer ? $"Installed by the host or by hand: {Product.Short} won't install over it." : $"Installed outside {Product.Short}: {Product.Short} won't install over it.",
        _ when SelectedBuild?.Build.Version is null => "No build for this platform to install.",
        _ => $"{ActionText} ({(SelectedBuild!.Build.IsImported ? "an imported zip" : "dev build from " + SelectedBuild.Build.RepoFullName)})",
    };

    public string RemoveTip => Installed?.Owner switch
    {
        null => "Not installed",
        ModOwner.Sdmm => "Remove this dev build",
        ModOwner.Smm => "Managed by SMM: remove it in SMM.",
        _ => $"Installed outside {Product.Short}: {Product.Short} won't delete it.",
    };

    /// <summary>
    /// Shown when the installed copy's .uplugin sets RequiredOnRemote to false (only known once it is installed, because
    /// GitHub release data doesn't include the .uplugin).
    /// </summary>
    public string RemoteNote => Installed?.Descriptor is { IsRequiredOnRemote: false }
        ? "Server-side only: its .uplugin sets RequiredOnRemote to false, so players joining a dedicated server don't need it. Server sync leaves it out."
        : "";

    /// <summary>Theme brush key for the status dot and text.</summary>
    public string StateBrushKey => State switch
    {
        ModState.Installed => "OkBrush",
        ModState.UpdateAvailable => "WarnBrush",
        ModState.OtherVersion => "InfoBrush",
        ModState.ManagedBySmm => "InfoBrush",
        _ => "MutedBrush",
    };

    public System.Windows.Media.Brush StateBrush =>
        (System.Windows.Media.Brush)System.Windows.Application.Current.Resources[StateBrushKey];

    /// <summary>" · installed 1.2.0" for the list row, or nothing when not installed (the status already says so).</summary>
    public string InstalledSuffix => Installed?.Descriptor?.EffectiveVersion is { } v ? $"  ·  installed {v}" : "";
    public string LatestText => Latest is { } l ? l.Build.Tag + (l.Build.Prerelease ? " (prerelease)" : "") : "None";

    public string Owner => (IsFromSmr || Source.Length == 0) && Smr?.Authors.FirstOrDefault() is { } author ? author.Username
        : IsFromSmr ? ""
        : Source.Contains('/') ? Source[..Source.IndexOf('/')]
        : Source.Length > 0 ? Source
        // No GitHub source: an imported zip (an SDMM marker without a repo, or only imported builds), else unknown.
        : Discovered?.Builds.Any(b => b.IsImported) == true || Installed?.Marker is { SourceRepo: null, IsAdoptedCopy: false } ? "imported zip"
        : "";

    /// <summary>" by " before the author, or nothing when the author is unknown.</summary>
    public string ByText => Owner.Length > 0 ? " by " : "";
    /// <summary>The GitHub repo's description.</summary>
    public string GitHubDescription =>
        Latest?.Build.RepoDescription ?? Discovered?.Builds.FirstOrDefault(b => b.RepoDescription is not null)?.RepoDescription
        ?? (Discovered is null
                ? Installed?.Owner == ModOwner.Sdmm
                    ? IsTakenOverOrFromSmr
                        ? $"Managed by {Product.Short}; not in your GitHub sources."
                        : $"Installed by {Product.Short}; no longer in your GitHub sources."
                    : "Not in your GitHub sources."
            : Discovered.Builds.All(b => b.IsImported) ? "Added from a zip with Install from zip; not in your GitHub sources."
            : "No description.");

    /// <summary>For the list row: SMR's short description when the mod is published there, otherwise GitHub's.</summary>
    public string Description => Smr?.ShortDescription is { Length: > 0 } s ? s : GitHubDescription;

    public string ReleaseNotes => SelectedBuild?.Build.ReleaseNotes is { } md ? TextFormat.MarkdownToPlain(md)
        : SelectedBuild?.Build.IsImported == true ? "Added from a zip with Install from zip, so there are no release notes."
        : "This release has no notes.";

    // ---- SMR (ficsit.app) listing, when the mod is published there ----------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSmr), nameof(Description), nameof(DisplayName), nameof(SmrAuthorsText), nameof(SmrStatsText),
        nameof(SmrReleaseText), nameof(SmrCompatText), nameof(SmrTagsText), nameof(SmrFullDescription), nameof(SmrPageUrl), nameof(SmrComparisonText),
        nameof(State), nameof(StateText), nameof(StateBrush), nameof(Owner), nameof(ByText),
        nameof(CanInstall), nameof(ActionText), nameof(InstallSourceText), nameof(InstallTip), nameof(ReleaseNotes),
        nameof(AvailableText), nameof(NewestReleaseDate), nameof(SourceLine),
        nameof(SmrProblem), nameof(HasProblems), nameof(ProblemShort), nameof(ProblemsText), nameof(ProblemBrush))]
    private Sdmm.Core.Smr.SmrMod? _smr;

    /// <summary>Installed from SMR by a tool that shares the .sdmm.json marker (its source is "ficsit.app/&lt;ModRef&gt;").</summary>
    public bool IsFromSmr => Installed?.Marker?.SourceRepo?.StartsWith(MainViewModel.SmrSourcePrefix, StringComparison.OrdinalIgnoreCase) == true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLogo))]
    private System.Windows.Media.ImageSource? _logo;

    /// <summary>Which details tab is showing: SMR when true, GitHub (the dev build) when false.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGitHubTab))]
    private bool _showSmrTab;

    public bool ShowGitHubTab
    {
        get => !ShowSmrTab;
        set => ShowSmrTab = !value;
    }

    public bool HasSmr => Smr is not null;
    public bool HasLogo => Logo is not null;

    /// <summary>SMR's display name ("Auto Trains") when published, else the mod reference.</summary>
    public string DisplayName => Smr?.Name is { Length: > 0 } n ? n : ModReference;

    public string SmrAuthorsText => Smr is null ? "" :
        string.Join(", ", Smr.Authors.Select(a => a.Role is { Length: > 0 } r && r != "creator" ? $"{a.Username} ({r})" : a.Username));

    public string SmrStatsText => Smr is null ? "" : $"{Smr.Downloads:N0} downloads  ·  {Smr.Views:N0} views";

    public string SmrReleaseText
    {
        get
        {
            if (Smr is null) return "";
            if (Smr.LatestRelease is { } v)
                return v + (Smr.LatestReleaseDate is { } d ? $"  ({d.LocalDateTime:yyyy-MM-dd})" : "");
            var pre = Smr.LatestBeta ?? Smr.LatestAlpha;
            return pre is null ? "No release on SMR yet" : $"No release on SMR yet (latest pre-release {pre})";
        }
    }

    public string SmrCompatText
    {
        get
        {
            if (Smr is null) return "";
            static string F(Sdmm.Core.Smr.SmrCompatibility? c) => c is null ? "not reported" : c.Note is { } n ? $"{c.State} ({n})" : c.State;
            return $"Early Access: {F(Smr.EarlyAccess)}  ·  Experimental: {F(Smr.Experimental)}";
        }
    }

    public string SmrTagsText => Smr is null || Smr.Tags.Count == 0 ? "" : string.Join("  ", Smr.Tags.Select(t => "#" + t));

    public string SmrFullDescription => Smr?.FullDescription is { Length: > 0 } md ? TextFormat.MarkdownToPlain(md)
        : Smr?.ShortDescription ?? "";

    public string? SmrPageUrl => Smr?.PageUrl;

    /// <summary>How the newest dev build compares with the published SMR release, shown on the GitHub tab.</summary>
    public string SmrComparisonText
    {
        get
        {
            if (Smr is null) return "";
            if (Smr.LatestRelease is null || !Sdmm.Core.Versioning.SemVersion.TryParse(Smr.LatestRelease, out var smrV)) return "Published on SMR, no release yet.";
            var dev = Latest?.Build.Version;
            if (dev is null) return $"SMR release: {Smr.LatestRelease}";
            return dev > smrV! ? $"SMR release: {Smr.LatestRelease}. The newest dev build ({dev}) is ahead of it."
                : dev == smrV ? $"SMR release: {Smr.LatestRelease}, the same version as the newest dev build."
                : $"SMR release: {Smr.LatestRelease}, newer than the newest dev build ({dev}).";
        }
    }

    public string? WebUrl => SelectedBuild?.Build.HtmlUrl ?? (Source.Contains('/') ? $"https://github.com/{Source}" : null);

    /// <summary>Label for the main action in the details panel, based on the selected build.</summary>
    public string ActionText
    {
        get
        {
            if (Installed is { Owner: ModOwner.Smm }) return "Managed by SMM";
            if (Installed is { Owner: ModOwner.Unmanaged }) return OnServer ? "Installed by the host or by hand" : $"Installed outside {Product.Short}";
            var v = SelectedBuild?.Build.Version;
            var iv = InstalledSemVer;
            if (Installed is null || iv is null || v is null) return "Install" + (v is null ? "" : $" {SelectedBuild!.Build.Tag}");
            if (v > iv) return $"Update to {SelectedBuild!.Build.Tag}";
            if (v < iv) return $"Switch to {SelectedBuild!.Build.Tag}";
            return "Reinstall";
        }
    }

    /// <summary>Two-letter tile text: the first two capitals of the mod reference ("DepotNetworkFix" → "DN").</summary>
    public string Initials
    {
        get
        {
            var caps = ModReference.Where(char.IsUpper).Take(2).ToArray();
            return caps.Length == 2 ? new string(caps) : ModReference[..Math.Min(2, ModReference.Length)].ToUpperInvariant();
        }
    }

    /// <summary>Used as the list item's accessible name (screen readers, UI automation).</summary>
    public override string ToString() => ModReference;

    private static readonly string[] TileColors = ["#3E5C76", "#5B4B8A", "#2F6F5E", "#7A4E3A", "#4F6D2E", "#7A3E5A", "#36618C", "#6B5B2E"];

    /// <summary>A muted colour picked from the name, so each mod keeps the same tile colour.</summary>
    public System.Windows.Media.Brush TileBrush
    {
        get
        {
            int h = 0;
            foreach (var c in ModReference) h = unchecked(h * 31 + c);
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(TileColors[(h & 0x7fffffff) % TileColors.Length]);
            var b = new System.Windows.Media.SolidColorBrush(color);
            b.Freeze();
            return b;
        }
    }

    /// <summary>
    /// False for SMM-managed or hand-installed copies: the planner would refuse them anyway, and this avoids a
    /// pointless download. The status text says why.
    /// </summary>
    public bool CanInstall => SelectedBuild?.Build.Version is not null && Installed?.Owner is null or ModOwner.Sdmm;
    public bool CanRemove => Installed?.Owner == ModOwner.Sdmm;
}

/// <summary>
/// One line in the server sync review. Actionable lines (install or remove) have a checkbox; "From SMR" lines are only
/// reported (install those with SMM).
/// </summary>
public sealed partial class SyncLine(Sdmm.Core.Installing.SyncItem item) : ObservableObject
{
    public Sdmm.Core.Installing.SyncItem Item { get; } = item;
    public string Mod => Item.ModReference;
    public string Server => Item.ServerVersion ?? "—";
    public string Local => Item.LocalVersion ?? "—";
    public string Message => Item.Message;
    public bool IsActionable => Item.IsActionable && Item.Status != Sdmm.Core.Installing.SyncStatus.FromSmr;

    /// <summary>Whether "Match" applies this line. Every actionable line starts selected.</summary>
    [ObservableProperty] private bool _isSelected = item.IsActionable && item.Status != Sdmm.Core.Installing.SyncStatus.FromSmr;

    public string Status => Item.Status switch
    {
        Sdmm.Core.Installing.SyncStatus.InSync => "In sync",
        Sdmm.Core.Installing.SyncStatus.Install => "Install",
        Sdmm.Core.Installing.SyncStatus.FromSmr => "From SMR",
        Sdmm.Core.Installing.SyncStatus.Remove => "Remove",
        Sdmm.Core.Installing.SyncStatus.ServerOnly => "Server only",
        Sdmm.Core.Installing.SyncStatus.ClientOnly => "Game only",
        Sdmm.Core.Installing.SyncStatus.BuildNotFound => "Build not found",
        _ => "Managed elsewhere",
    };
}
