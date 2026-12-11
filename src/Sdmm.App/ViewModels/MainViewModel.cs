using Sdmm.Core;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sdmm.Core.Cache;
using Sdmm.Core.Config;
using Sdmm.Core.Discovery;
using Sdmm.Core.GitHub;
using Sdmm.Core.Installing;
using Sdmm.Core.Installs;
using Sdmm.Core.Packaging;
using Sdmm.Core.Smm;
using Sdmm.Remote;

namespace Sdmm.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IDialogs _dialogs;
    private readonly string _configPath;
    private readonly AppConfig _config;
    private DiscoveryResult? _discovery;
    private SmmState _smm;

    public ObservableCollection<InstallItem> Installs { get; } = [];
    public ObservableCollection<ModRow> Mods { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];
    public ObservableCollection<SyncLine> SyncLines { get; } = [];

    /// <summary>
    /// The install the mod list shows and Install/Remove act on. It follows the mode: <see cref="SelectedLocal"/> when
    /// managing this PC's game, <see cref="SelectedServer"/> when managing the server. Set only through those.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(PlayCommand), nameof(OpenModsFolderCommand))]
    [NotifyPropertyChangedFor(nameof(TargetBannerText), nameof(RestartBannerText))]
    private InstallItem? _selectedInstall;

    /// <summary>The game install picked in "My game" mode; also what server sync installs into.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncFromServerCommand), nameof(ApplySyncCommand))]
    private InstallItem? _selectedLocal;

    /// <summary>The server picked in "Server" mode; also what server sync compares against.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncFromServerCommand), nameof(ApplySyncCommand))]
    private InstallItem? _selectedServer;

    [ObservableProperty] private InstallItem? _selectedInstallInList;

    /// <summary>False: manage this PC's game. True: manage the server's mods directly (install, update, remove there).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClientMode), nameof(InstallPickerHeader), nameof(TargetBannerText))]
    private bool _isServerMode;

    public bool IsClientMode
    {
        get => !IsServerMode;
        set => IsServerMode = !value;
    }

    public string InstallPickerHeader => IsServerMode ? "Server" : "Game installation";

    /// <summary>Shown above the mod list in server mode, so it's obvious where installs go.</summary>
    public string TargetBannerText => !IsServerMode ? ""
        : SelectedInstall is { } s
            ? s.IsRemote
                ? $"Managing the server '{s.Name}' ({s.DisplayLocation}). Installs and removals happen on the server. Stop it in your host's panel first (hosts lock the files while it runs) and start it again afterwards."
                : $"Managing the server '{s.Name}' ({s.DisplayLocation}). Installs and removals happen on the server; restart it afterwards."
            : "Managing a server: add one or pick one in the sidebar.";

    /// <summary>Servers whose mods changed since SDMM last saw them running (keys): they need a restart to load the changes.</summary>
    private readonly HashSet<string> _restartPending = [];

    /// <summary>Shown over a server's mod list after its mods changed, in place of a message to click away after every change.</summary>
    public string RestartBannerText => SelectedInstall is { IsServer: true } s && _restartPending.Contains(s.Config.Key)
        ? (s.IsRemote
            ? "Mods changed on this server. Start (or restart) it from your host's panel so it loads them. Everyone joining needs exactly the same versions."
            : "Mods changed on this server. Restart it so it loads them. Everyone joining needs exactly the same versions.")
        : "";

    /// <summary>After installing or removing mods on a server: shows the restart banner for it.</summary>
    private void NoteServerChanged(InstallItem item)
    {
        if (item.IsServer && _restartPending.Add(item.Config.Key)) OnPropertyChanged(nameof(RestartBannerText));
    }

    private void ClearRestartPending(InstallItem item)
    {
        if (_restartPending.Remove(item.Config.Key)) OnPropertyChanged(nameof(RestartBannerText));
    }

    [RelayCommand]
    private void DismissRestartBanner()
    {
        if (SelectedInstall is { } s) ClearRestartPending(s);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(CanSwitchInstall))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(InstallCommand), nameof(RemoveCommand), nameof(SyncFromServerCommand), nameof(ApplySyncCommand), nameof(InstallFromZipCommand),
        nameof(UpdateAllCommand), nameof(InstallDependenciesCommand), nameof(ApplyActiveModpackCommand))]
    private bool _isBusy;

    /// <summary>Bound to the install pickers so the selection can't change mid-operation.</summary>
    public bool IsIdle => !IsBusy;

    /// <summary>The running operation only reads (a server's or game's mods, or GitHub): switching installs is fine.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitchInstall))]
    private bool _isReadOnlyBusy;

    /// <summary>
    /// The mode switch and the game and server pickers stay usable while SDMM is only reading, so a slow server can't
    /// hold them hostage; switching cancels that read. They're locked while something is being changed.
    /// </summary>
    public bool CanSwitchInstall => !IsBusy || IsReadOnlyBusy;

    /// <summary>Cancels the read in progress (closing its connection), when the user picks another install meanwhile.</summary>
    private CancellationTokenSource? _readCts;

    /// <summary>The install the current mod rows were built for. Install/Remove refuse if it differs from the selection.</summary>
    private InstallItem? _rowsFor;
    private bool _selectionChangedWhileBusy;

    [ObservableProperty] private string _status = "Ready";
    [ObservableProperty] private string _rateLimitText = "";

    // Settings → Mod sources (one entry per line)
    [ObservableProperty] private string _usersText = "";
    [ObservableProperty] private string _orgsText = "";
    [ObservableProperty] private string _reposText = "";
    [ObservableProperty] private string _topic = "";
    [ObservableProperty] private bool _includeForks;
    [ObservableProperty] private bool _includeArchived;
    [ObservableProperty] private string _tokenStatus = "";

    [ObservableProperty] private bool _includePrereleases;
    [ObservableProperty] private string _cacheSizeText = "";

    /// <summary>Cached builds kept per mod file; older ones are deleted after each install (downloaded again if needed).</summary>
    private const int KeepBuildsPerAsset = 2;

    /// <summary>Local installs only (the "My game" picker and server sync's target). A live, filtered view of <see cref="Installs"/>.</summary>
    public System.ComponentModel.ICollectionView LocalInstalls { get; }
    /// <summary>Servers only (the "Server" picker and server sync).</summary>
    public System.ComponentModel.ICollectionView ServerInstalls { get; }
    public bool HasServers => Installs.Any(i => i.IsServer);
    public bool HasLocalInstalls => Installs.Any(i => !i.IsServer);

    public string ConfigPath => _configPath;
    public bool HasSources => _config.Sources.Users.Count + _config.Sources.Orgs.Count + _config.Sources.Repos.Count > 0;
    public string CachePath => _config.ResolveCacheDirectory();

    public MainViewModel(IDialogs dialogs, string? configPath = null)
    {
        _dialogs = dialogs;
        _configPath = configPath ?? AppConfig.DefaultPath;
        try
        {
            _config = AppConfig.Load(_configPath);
        }
        catch (Exception ex)
        {
            _dialogs.Error("Settings", $"Could not read {_configPath}: {ex.Message}\nStarting with default settings; the file will be overwritten when you save.");
            _config = new AppConfig();
        }
        _smm = SmmState.Load(_config.SmmDirectory);
        _verboseLogging = _config.VerboseLogging;
        ConfigureLogs();

        // Launch options are edited straight in the Games & servers list; save whenever one changes.
        Installs.CollectionChanged += (_, e) =>
        {
            foreach (InstallItem i in e.NewItems ?? Array.Empty<InstallItem>())
                i.Edited += item =>
                {
                    SaveConfig();
                    Log(item.LaunchOptions.Length == 0 ? $"{item.Name}: launch options cleared." : $"{item.Name}: launch options set to \"{item.LaunchOptions}\".");
                };
        };
        foreach (var i in _config.Installs) Installs.Add(new InstallItem(i));
        LocalInstalls = new System.Windows.Data.ListCollectionView(Installs) { Filter = o => o is InstallItem { IsServer: false } };
        ServerInstalls = new System.Windows.Data.ListCollectionView(Installs) { Filter = o => o is InstallItem { IsServer: true } };
        Installs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasServers));
            OnPropertyChanged(nameof(HasLocalInstalls));
            UpdateEmptyState();
        };
        // Set the backing fields so no scan starts before the window is shown; StartAsync does the first load.
        // The app always starts in "My game" mode, so it never connects to a server unasked.
        // The game and server selected when SDMM last closed, else the first of each.
        _selectedLocal = Installs.FirstOrDefault(i => !i.IsServer && i.Config.Key == _config.LastGameInstall)
                         ?? Installs.FirstOrDefault(i => !i.IsServer);
        _selectedServer = Installs.FirstOrDefault(i => i.IsServer && i.Config.Key == _config.LastServerInstall)
                          ?? Installs.FirstOrDefault(i => i.IsServer);
        _selectedInstall = _selectedLocal;
        _includePrereleases = _config.IncludePrereleases;
        _useSmr = _config.UseSmr;
        _checkUpdatesOnStartup = _config.CheckForUpdatesOnStartup;
        _refreshAfterAway = _config.RefreshAfterAway;
        _refreshAfterAwayMinutes = _config.RefreshAfterAwayMinutes > 0 ? _config.RefreshAfterAwayMinutes : 30;
        LoadSourcesIntoForm();
        UpdateTokenStatus();
        UpdateVirusTotalStatus();
        UpdateCacheSize();
        Log($"Settings: {_configPath}");
        Log($"Download cache: {CachePath}");
        if (_smm.Found) Log($"SMM settings found ({_smm.Installations.Count} installs, {_smm.Profiles.Count} profiles); read-only.");
        foreach (var w in _smm.Warnings) Log("SMM: " + w);
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    // ---- mod list view: search, filter, selection ---------------------------------------------------------

    /// <summary>One-click filter sets at the top of the Filters dropdown (the filters the list started with).</summary>
    public static IReadOnlyList<string> FilterPresets { get; } =
        ["All mods", "Installed here", "Updates available", "Not installed", "Managed elsewhere", "Has problems"];

    public static IReadOnlyList<string> StatusOptions { get; } = ["Any", "Installed here", "Not installed"];
    public static IReadOnlyList<string> SortOptions { get; } = ["Name", "Needs attention first", "Installed first", "Newest release first"];

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private ModRow? _selectedMod;

    // Filters: within a group any ticked option matches; the groups (and the toggles) must all match.
    [ObservableProperty] private string _statusFilter = "Any";
    [ObservableProperty] private bool _fromGitHub;
    [ObservableProperty] private bool _fromZip;
    [ObservableProperty] private bool _bySdmm;
    [ObservableProperty] private bool _bySmm;
    [ObservableProperty] private bool _byOther;
    [ObservableProperty] private bool _onlyUpdates;
    [ObservableProperty] private bool _onlyProblems;
    [ObservableProperty] private string _sortBy = "Name";
    [ObservableProperty] private bool _isFilterMenuOpen;

    private static readonly HashSet<string> FilterProperties =
    [
        nameof(SearchText), nameof(StatusFilter), nameof(FromGitHub), nameof(FromZip), nameof(BySdmm),
        nameof(BySmm), nameof(ByOther), nameof(OnlyUpdates), nameof(OnlyProblems), nameof(SortBy),
    ];

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } p && FilterProperties.Contains(p)) FiltersChanged();
    }

    private void FiltersChanged()
    {
        if (ModsView is System.Windows.Data.ListCollectionView lcv) lcv.CustomSort = new ModRowOrder(SortBy);
        ModsView.Refresh();
        OnPropertyChanged(nameof(ModCountText)); OnPropertyChanged(nameof(NoMatchText));
        OnPropertyChanged(nameof(ActiveFilters)); OnPropertyChanged(nameof(HasActiveFilters)); OnPropertyChanged(nameof(FilterButtonText));
    }

    /// <summary>A filter in effect, shown as a removable chip under the search box.</summary>
    public sealed record FilterChip(string Label, string Key);

    public IReadOnlyList<FilterChip> ActiveFilters
    {
        get
        {
            var chips = new List<FilterChip>();
            if (StatusFilter != "Any") chips.Add(new(StatusFilter, nameof(StatusFilter)));
            if (FromGitHub) chips.Add(new("From GitHub", nameof(FromGitHub)));
            if (FromZip) chips.Add(new("From imported zips", nameof(FromZip)));
            if (BySdmm) chips.Add(new($"Installed by {Product.Short}", nameof(BySdmm)));
            if (BySmm) chips.Add(new("Installed by SMM", nameof(BySmm)));
            if (ByOther) chips.Add(new("Installed by the host or by hand", nameof(ByOther)));
            if (OnlyUpdates) chips.Add(new("Updates available", nameof(OnlyUpdates)));
            if (OnlyProblems) chips.Add(new("Has problems", nameof(OnlyProblems)));
            if (SortBy != "Name") chips.Add(new("Sorted: " + SortBy.ToLowerInvariant(), nameof(SortBy)));
            return chips;
        }
    }

    public bool HasActiveFilters => ActiveFilters.Count > 0;

    public string FilterButtonText => ActiveFilters.Count(c => c.Key != nameof(SortBy)) is var n and > 0 ? $"Filters ({n})" : "Filters";

    [RelayCommand]
    private void RemoveFilter(string? key)
    {
        switch (key)
        {
            case nameof(StatusFilter): StatusFilter = "Any"; break;
            case nameof(FromGitHub): FromGitHub = false; break;
            case nameof(FromZip): FromZip = false; break;
            case nameof(BySdmm): BySdmm = false; break;
            case nameof(BySmm): BySmm = false; break;
            case nameof(ByOther): ByOther = false; break;
            case nameof(OnlyUpdates): OnlyUpdates = false; break;
            case nameof(OnlyProblems): OnlyProblems = false; break;
            case nameof(SortBy): SortBy = "Name"; break;
        }
    }

    /// <summary>Clears the filters (not the search or the sort).</summary>
    [RelayCommand]
    private void ClearFilters()
    {
        StatusFilter = "Any";
        FromGitHub = FromZip = BySdmm = BySmm = ByOther = OnlyUpdates = OnlyProblems = false;
    }

    [RelayCommand]
    private void ApplyPreset(string? preset)
    {
        ClearFilters();
        switch (preset)
        {
            case "Installed here": StatusFilter = "Installed here"; break;
            case "Not installed": StatusFilter = "Not installed"; break;
            case "Updates available": OnlyUpdates = true; break;
            case "Managed elsewhere": BySmm = ByOther = true; break;
            case "Has problems": OnlyProblems = true; break;
        }
        IsFilterMenuOpen = false;
    }

    /// <summary>The list's sort orders (ties go by name).</summary>
    private sealed class ModRowOrder(string sortBy) : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (x is not ModRow a || y is not ModRow b) return 0;
            int c = sortBy switch
            {
                "Needs attention first" => Rank(a).CompareTo(Rank(b)),
                "Installed first" => (a.Installed is null).CompareTo(b.Installed is null),
                "Newest release first" => Nullable.Compare(b.NewestReleaseDate, a.NewestReleaseDate),
                _ => 0,
            };
            return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        }

        private static int Rank(ModRow r) => r.HasProblems ? 0 : r.State == ModState.UpdateAvailable ? 1 : r.Installed is not null ? 2 : 3;
    }
    [ObservableProperty] private string _lastLogLine = "";
    [ObservableProperty] private bool _isLogOpen;

    private System.ComponentModel.ICollectionView? _modsView;

    /// <summary>The mod list as shown: filtered by the search box and the filter dropdown.</summary>
    public System.ComponentModel.ICollectionView ModsView
    {
        get
        {
            if (_modsView is null)
            {
                _modsView = System.Windows.Data.CollectionViewSource.GetDefaultView(Mods);
                _modsView.Filter = o => o is ModRow r && MatchesFilter(r);
                if (_modsView is System.Windows.Data.ListCollectionView lcv) lcv.CustomSort = new ModRowOrder(SortBy);
            }
            return _modsView;
        }
    }

    public string ModCountText
    {
        get
        {
            int shown = Mods.Count(MatchesFilter);
            return shown == Mods.Count ? $"{Mods.Count} mods" : $"{shown} of {Mods.Count} mods";
        }
    }

    /// <summary>Shown when there are mods but the search or filter hides all of them; empty otherwise.</summary>
    public string NoMatchText
    {
        get
        {
            if (Mods.Count == 0 || Mods.Any(MatchesFilter)) return "";
            var why = new List<string>();
            if (SearchText.Trim().Length > 0) why.Add($"the search \"{SearchText.Trim()}\"");
            if (ActiveFilters.Any(c => c.Key != nameof(SortBy))) why.Add("the filters");
            return $"No mods match {string.Join(" and ", why)}.";
        }
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = "";
        ClearFilters();
    }

    private bool MatchesFilter(ModRow r)
    {
        var q = SearchText.Trim();
        // The list shows SMR's name where there is one, so search that too (and the authors).
        if (q.Length > 0 &&
            !r.ModReference.Contains(q, StringComparison.OrdinalIgnoreCase) &&
            !r.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
            !r.Source.Contains(q, StringComparison.OrdinalIgnoreCase) &&
            !r.Description.Contains(q, StringComparison.OrdinalIgnoreCase) &&
            !r.SmrAuthorsText.Contains(q, StringComparison.OrdinalIgnoreCase))
            return false;
        if (StatusFilter == "Installed here" && r.Installed is null) return false;
        if (StatusFilter == "Not installed" && r.Installed is not null) return false;
        if ((FromGitHub || FromZip) && !(FromGitHub && r.FromGitHub || FromZip && r.FromZip)) return false;
        if ((BySdmm || BySmm || ByOther) &&
            !(BySdmm && r.Installed?.Owner == ModOwner.Sdmm || BySmm && r.Installed?.Owner == ModOwner.Smm || ByOther && r.Installed?.Owner == ModOwner.Unmanaged))
            return false;
        if (OnlyUpdates && r.State != ModState.UpdateAvailable) return false;
        if (OnlyProblems && !r.HasProblems) return false;
        return true;
    }

    [RelayCommand]
    private void CloseDetails() => SelectedMod = null;

    [RelayCommand]
    private void ToggleLog() => IsLogOpen = !IsLogOpen;

    // ---- sidebar tools ------------------------------------------------------------------------------------

    private bool CanUseLocalInstall() => SelectedInstall is { IsRemote: false };

    /// <summary>Opens FactoryGame\Mods of the selected local install in Explorer.</summary>
    [RelayCommand(CanExecute = nameof(CanUseLocalInstall))]
    private void OpenModsFolder()
    {
        var mods = Path.Combine(SelectedInstall!.Config.Path, "FactoryGame", "Mods");
        if (!Directory.Exists(mods))
        {
            _dialogs.Error("Open Mods folder", $"{mods} does not exist.");
            return;
        }
        Sdmm.Core.Diagnostics.FileLog.Write("process", $"explorer.exe \"{mods}\"");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{mods}\"") { UseShellExecute = true });
    }

    /// <summary>
    /// Starts the selected install's own game exe, so a test copy runs the copy rather than the Steam install
    /// (launching through Steam always starts the Steam install). Its launch options (Settings → Games &amp; servers)
    /// are passed on the command line, since Steam's own launch options don't apply to an exe started directly.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUseLocalInstall))]
    private void Play()
    {
        var root = SelectedInstall!.Config.Path;
        var exe = new[] { "FactoryGameSteam.exe", "FactoryGameEGS.exe", "FactoryGame.exe" }
            .Select(n => Path.Combine(root, n)).FirstOrDefault(File.Exists);
        if (exe is null)
        {
            _dialogs.Error("Play", $"No game exe (FactoryGameSteam.exe, FactoryGameEGS.exe or FactoryGame.exe) found in {root}.");
            return;
        }
        var options = SelectedInstall.Config.LaunchOptions ?? "";
        Log(options.Length == 0 ? $"Starting {exe}" : $"Starting {exe} {options}");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, options) { UseShellExecute = true, WorkingDirectory = root });
    }

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        // Only open web links; nothing else should be launched from a URL that came from GitHub data.
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        Sdmm.Core.Diagnostics.FileLog.Write("process", $"opening {uri.AbsoluteUri} in the browser");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    public void Log(string line)
    {
        Sdmm.Core.Diagnostics.FileLog.Write("app", line);
        var text = $"{DateTime.Now:HH:mm:ss}  {line}";
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) Append(text);
        else d.BeginInvoke(() => Append(text));

        void Append(string t)
        {
            LogLines.Add(t);
            while (LogLines.Count > 2000) LogLines.RemoveAt(0);
            LastLogLine = t;
        }
    }

    private void SaveConfig()
    {
        _config.Installs = Installs.Select(i => i.Config).ToList();
        _config.IncludePrereleases = IncludePrereleases;
        _config.Save(_configPath);
    }

    private GitHubClient CreateGitHub() =>
        new(SecretProtector.Unprotect(_config.ProtectedReadToken),
            new FileEtagCache(Path.Combine(CachePath, "http")));

    private PackageCache CreateCache() => new(Path.Combine(CachePath, "packages"));

    /// <summary>Zips added with "Install from zip…"; kept next to the download cache, but never pruned or cleared with it.</summary>
    private ImportedZips CreateImported() => new(Path.Combine(CachePath, "imported"));

    /// <summary>The GitHub mods from the last check plus imported zips, merged by mod reference.</summary>
    private IReadOnlyList<DiscoveredMod> AllMods()
    {
        IReadOnlyList<ModBuild> imported;
        try
        {
            imported = CreateImported().List();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidModPackageException)
        {
            Log("Imported zips couldn't be read: " + ex.Message);
            imported = [];
        }
        return ImportedZips.Merge(_discovery?.Mods ?? [], imported);
    }

    /// <summary>SFTP connections kept open between actions (each new connection costs about 2 s on a hosted server).</summary>
    private readonly ServerConnections _connections = new();

    public void CloseServerConnections() => _connections.Dispose();

    /// <summary>Opens an install. For an SFTP server this reuses the connection kept from the last action.</summary>
    private OpenedInstall Open(InstallItem item)
    {
        if (IsBusy && !IsReadOnlyBusy) lock (_touched) _touched.Add(item);
        return _connections.Open(item, () => Connect(item));
    }

    private OpenedInstall Connect(InstallItem item) =>
        InstallFactory.Open(item.Config, SecretProtector.Unprotect,
            fingerprint => _dialogs.Confirm("New server key",
                $"First connection to {item.Name}.\n\nServer fingerprint:\n{fingerprint}\n\n" +
                "Accept it? If you can, compare it with the one your host shows. It is saved, and a different key later is refused."),
            fingerprint =>
            {
                item.Config.TrustedFingerprint = fingerprint;
                Application.Current.Dispatcher.Invoke(SaveConfig);
                Log($"{item.Name}: saved server fingerprint {fingerprint}");
            });

    /// <param name="readOnly">Only reads (lists mods, checks GitHub): the install pickers stay usable meanwhile.</param>
    /// <param name="quiet">Started by the app, not the user (coming back after a while): failures go to the activity log
    /// instead of a dialog.</param>
    private async Task RunBusy(string status, Func<Task> work, bool readOnly = false, bool quiet = false)
    {
        IsBusy = true;
        IsReadOnlyBusy = readOnly;
        Status = status;
        try
        {
            while (true)
            {
                try
                {
                    await work();
                    Status = "Ready";
                    break;
                }
                // The server refused to change (or read) files: on hosted servers that almost always means it's running.
                catch (Exception ex) when (Sdmm.Remote.RemoteFailure.FindRefusal(ex) is { } refusal)
                {
                    Log("ERROR: " + ex.Message);
                    await RefreshTouchedAsync();
                    if (quiet || !AskServerStopped(SelectedInstall, refusal.Message))
                    {
                        Status = "The server refused the change; it's probably running.";
                        break;
                    }
                    Status = status;
                }
            }
        }
        catch (OperationCanceledException) when (_selectionChangedWhileBusy)
        {
            // Another game or server was picked while this one was being read; it's read next (below).
            Status = "Ready";
            Log("Stopped reading to switch to the newly picked install.");
        }
        catch (Exception ex)
        {
            Status = "Failed: " + ex.Message;
            Log("ERROR: " + ex.Message);
            Sdmm.Core.Diagnostics.FileLog.WriteError("error", status.TrimEnd('.', '…'), ex);
            if (!quiet) _dialogs.Error(status.TrimEnd('.', '…'), Explain(ex));
            await RefreshTouchedAsync();
        }
        finally
        {
            IsBusy = false;
            IsReadOnlyBusy = false;
            if (!readOnly) DropTouchedReads();
        }
        // Settings changed during the operation: check GitHub again once (no loop, the flags are cleared first).
        if (_refreshWhenIdle)
        {
            _refreshWhenIdle = false;
            _selectionChangedWhileBusy = false;
            await RefreshAsync();
        }
        // The selection changed during the operation: rebuild once (from the saved read, if there is one).
        else if (_selectionChangedWhileBusy)
        {
            _selectionChangedWhileBusy = false;
            await RebuildRowsAsync(reuseScan: true);
        }
    }

    /// <summary>A failed install rolls back, but the list should show what's really there for the mods it touched.</summary>
    private async Task RefreshTouchedAsync()
    {
        bool touched;
        lock (_changed) touched = _changed.Count > 0;
        if (!touched) return;
        try { await RefreshAfterChangeAsync(); }
        catch (Exception refreshError) { Log("Couldn't re-read the changed mods: " + refreshError.Message); }
    }

    /// <summary>
    /// The server's files can't be changed right now. Hosted servers (Indifferent Broccoli, and presumably most hosts)
    /// lock them while the game server runs, so that's what this says, with a way to try again once it's stopped.
    /// Returns true to try again.
    /// </summary>
    private bool AskServerStopped(InstallItem? item, string serverSaid)
    {
        var name = item is null ? "the server" : $"'{item.Name}'";
        Log($"{(item?.Name ?? "Server")}: refused a change, probably because it's running ({serverSaid}).");
        return _dialogs.Choose("Server is probably running",
            $"{Product.Short} can't change the mod files on {name} right now. That almost always means the server is running: hosted servers lock their files while the game server runs.\n\n" +
            $"Stop the server in your host's panel and wait until it shows as stopped, then try again. Start it again when you're done in {Product.Short}.\n\n" +
            $"(The server said: {serverSaid})",
            [("Try again", "The server is stopped now. Check again and carry on.")]) == 0;
    }

    /// <summary>The error text shown to the user, with a hint for the causes people can fix themselves.</summary>
    private static string Explain(Exception ex) => ex switch
    {
        UnauthorizedAccessException => ex.Message + "\n\nWindows refused access. Close the game and anything that might have the mod folder open (Explorer, an editor, a virus scan), then try again. If the game is in a protected folder, check that your Windows account can write to it.",
        IOException io when io.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027) =>
            ex.Message + "\n\nThe drive is full. Free some space, or clear the download cache under Settings → Storage.",
        IOException when ex.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) =>
            ex.Message + "\n\nSomething has a file open: close the game, then try again.",
        _ => ex.Message,
    };

    /// <summary>Set when sources or the token changed while busy; RunBusy checks GitHub again when it finishes.</summary>
    private bool _refreshWhenIdle;

    private void EnsureRowsMatchSelection()
    {
        if (_rowsFor is null || _rowsFor != SelectedInstall)
            throw new InvalidOperationException("The mod list is out of date for the selected install. Click 'Check for new mod builds' and try again.");
    }

    partial void OnIncludePrereleasesChanged(bool value)
    {
        SaveConfig();
        if (IsBusy) _selectionChangedWhileBusy = true;
        else _ = RebuildRowsAsync(reuseScan: true);
    }

    partial void OnSelectedInstallChanged(InstallItem? value)
    {
        ServerLockText = "";
        if (IsBusy)
        {
            _selectionChangedWhileBusy = true;
            if (IsReadOnlyBusy) _readCts?.Cancel(); // only reading: stop now rather than wait for a slow server
        }
        else _ = RebuildRowsAsync(reuseScan: true); // its saved read, if it has one
    }

    partial void OnSelectedLocalChanged(InstallItem? value)
    {
        if (!IsServerMode) SelectedInstall = value;
        RememberSelection();
    }

    partial void OnSelectedServerChanged(InstallItem? value)
    {
        if (IsServerMode) SelectedInstall = value;
        RememberSelection();
    }

    /// <summary>Saves the picked game and server, so the next launch starts with them selected.</summary>
    private void RememberSelection()
    {
        var game = SelectedLocal?.Config.Key;
        var server = SelectedServer?.Config.Key;
        if (game == _config.LastGameInstall && server == _config.LastServerInstall) return;
        _config.LastGameInstall = game;
        _config.LastServerInstall = server;
        SaveConfig();
    }

    partial void OnIsServerModeChanged(bool value)
    {
        SelectedMod = null;
        SelectedInstall = value ? SelectedServer : SelectedLocal;
        UpdateEmptyState();
        Log(value ? $"Now managing the server{(SelectedServer is { } s ? $" '{s.Name}'" : "")}." : "Now managing this PC's game.");
    }

    // ---- discovery and the mod list ---------------------------------------------------------------------

    /// <summary>First load after the window appears: check GitHub if sources exist, else just read the install.</summary>
    public Task StartAsync() => HasSources ? RefreshAsync() : RebuildRowsAsync();

    // ---- first launch -------------------------------------------------------------------------------------

    /// <summary>
    /// Finds game installs on the first launch (and after settings were reset): every Steam library, Epic's manifests
    /// and SMM's install list. Runs once; installs removed later aren't added back.
    /// </summary>
    public void DetectInstallsOnFirstLaunch()
    {
        if (_config.InstallsAutoDetected) return;
        int added = AutoDetect();
        _config.InstallsAutoDetected = true;
        SaveConfig();
        if (added == 0 && !HasLocalInstalls)
            _dialogs.Info("No game found",
                $"{Product.Short} couldn't find Satisfactory in your Steam libraries, Epic Games or SMM's install list.\n\n" +
                "Add it under Settings → Games & servers → Add game folder… (the folder that contains FactoryGame).");
    }

    /// <summary>
    /// Says that mods can't appear until sources are added, and offers to open Settings → Mod sources. Used at startup
    /// and by "Check for new mod builds" when there are none.
    /// </summary>
    public void PromptForSources()
    {
        if (HasSources) return;
        Log("No GitHub sources configured yet.");
        if (_dialogs.Confirm("Add mod sources",
                $"{Product.Short} doesn't know where to look for mods yet, so the list stays empty.\n\n" +
                "It finds dev builds in the GitHub releases of the users, organizations or repos you add under " +
                "Settings → Mod sources (for example your own GitHub user name and those of the people you test with).\n\nOpen Mod sources now?"))
            _dialogs.ShowSources();
    }

    private bool CanRefresh() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => RefreshCoreAsync(automatic: false);

    /// <summary>Set during an automatic refresh: no pop-ups (problems go to the activity log, the banners still show).</summary>
    private bool _quietRefresh;

    /// <summary>
    /// Checks GitHub (when there are sources) and reads the selected install again. Every saved read is dropped first,
    /// so the other installs are read again the next time they're picked.
    /// </summary>
    private Task RefreshCoreAsync(bool automatic) => RunBusy("Checking GitHub…", readOnly: true, quiet: automatic, work: async () =>
    {
        _scans.Clear();
        _quietRefresh = automatic;
        try
        {
            await CheckGitHubAndReadAsync(automatic);
        }
        finally
        {
            _quietRefresh = false;
        }
    });

    private async Task CheckGitHubAndReadAsync(bool automatic)
    {
        var sources = _config.Sources;
        if (sources.Users.Count + sources.Orgs.Count + sources.Repos.Count == 0)
        {
            await BuildRowsAsync();
            if (!automatic) PromptForSources();
            return;
        }
        using var gh = CreateGitHub();
        _discovery = await new ModDiscovery(gh).DiscoverAsync(sources);
        foreach (var e in _discovery.Errors) Log("GitHub: " + e);
        Log($"Scanned {_discovery.ScannedRepos.Count} repos, found {_discovery.Mods.Count} mods with releases.");
        if (gh.LastRateLimit is { } rl)
            RateLimitText = $"GitHub API: {rl.Remaining}/{rl.Limit} left, resets {rl.Reset.ToLocalTime():t}";
        _smm = SmmState.Load(_config.SmmDirectory);
        await BuildRowsAsync();
        await LoadSmrAsync(refreshAll: true);
        if (automatic && _discovery.IsIncomplete) Log($"Some sources couldn't be read ({_discovery.Problems.Count}); click 'Check for new mod builds' for details.");
        else ReportDiscoveryProblems(_discovery);
    }

    /// <summary>
    /// Warns when the mod list is incomplete or out of date: the GitHub request limit ran out, GitHub was down, or
    /// sources failed. Without this, a used-up limit only showed as "0/60" in the sidebar and a partial list.
    /// </summary>
    private void ReportDiscoveryProblems(DiscoveryResult d)
    {
        if (!d.IsIncomplete) return;
        bool hasToken = SecretProtector.Unprotect(_config.ProtectedReadToken) is not null;
        var limited = d.Problems.Where(p => p.Kind == ProblemKind.RateLimited).ToList();
        var stale = d.Problems.Where(p => p.Kind == ProblemKind.Stale).ToList();
        var failed = d.Problems.Where(p => p.Kind == ProblemKind.Failed).ToList();
        bool rateLimited = d.RateLimitResetsAt is not null || limited.Count > 0;

        static string List(IEnumerable<string> items)
        {
            var all = items.Distinct().ToList();
            return string.Join(", ", all.Take(8)) + (all.Count > 8 ? $" and {all.Count - 8} more" : "");
        }

        var text = new System.Text.StringBuilder();
        string title;
        if (rateLimited)
        {
            title = "GitHub request limit reached";
            text.Append(hasToken
                ? "GitHub's request limit for your token ran out during this check."
                : "GitHub allows 60 requests per hour without a token, and that ran out during this check.");
            text.Append(d.Mods.Count == 0 && stale.Count == 0 ? " No mods could be loaded." : " The mod list is incomplete.");
        }
        else
        {
            title = "Some sources couldn't be read";
            text.Append("The mod list may be incomplete or out of date.");
        }
        text.AppendLine().AppendLine();
        if (limited.Count > 0)
            text.AppendLine($"Not read because of the limit ({limited.Count}): {List(limited.Select(p => p.Source))}.");
        if (stale.Count > 0)
            text.AppendLine($"Shown from the last successful check, may be out of date ({stale.Count}): {List(stale.Select(p => FriendlySource(p.Source)))}.");
        if (failed.Count > 0)
            text.AppendLine($"Failed ({failed.Count}):\n• " + string.Join("\n• ", failed.Take(5).Select(p => p.Message)) + (failed.Count > 5 ? $"\n• …and {failed.Count - 5} more (see the activity log)" : ""));
        if (d.RateLimitResetsAt is { } reset)
            text.AppendLine().Append($"The limit resets at {reset.ToLocalTime():t}. Check again after that.");

        Log($"{title}: {d.Problems.Count} source(s) affected.");
        if (rateLimited && !hasToken)
        {
            text.AppendLine().AppendLine().Append("A free read-only GitHub token raises the limit to 5,000 requests per hour. Open the token settings now?");
            if (_dialogs.Confirm(title, text.ToString())) _dialogs.ShowSources(expandTokenHelp: true);
        }
        else
        {
            _dialogs.Error(title, text.ToString());
        }
    }

    /// <summary>"/repos/bob/ModA/releases?per_page=100" → "bob/ModA"; "/users/bob/repos?..." → "user bob".</summary>
    private static string FriendlySource(string path)
    {
        var m = System.Text.RegularExpressions.Regex.Match(path, @"^/repos/([^/]+/[^/?]+)");
        if (m.Success) return m.Groups[1].Value;
        m = System.Text.RegularExpressions.Regex.Match(path, @"^/(users|orgs)/([^/?]+)");
        if (m.Success) return (m.Groups[1].Value == "users" ? "user " : "org ") + m.Groups[2].Value;
        return path;
    }

    private async Task RebuildRowsAsync(bool reuseScan = false)
    {
        if (IsBusy) return;
        bool saved = reuseScan && SelectedInstall is { } picked && _scans.ContainsKey(picked);
        await RunBusy(saved ? "Updating the list…" : SelectedInstall is { IsServer: true } ? "Reading the server…" : "Reading install…", readOnly: true, work: async () =>
        {
            await BuildRowsAsync(reuseScan);
            // Rows for an install picked after the last GitHub check (or the first one, added on first launch)
            // haven't been looked up on SMR yet; without this they showed no icons until the next check.
            await LoadSmrAsync(refreshAll: false);
        });
    }

    /// <param name="reuseScan">Use the last read of this install instead of reading it again (nothing on disk changed).</param>
    private async Task BuildRowsAsync(bool reuseScan = false)
    {
        var keepSelected = SelectedMod?.ModReference;
        Mods.Clear();
        _rowsFor = null;
        var item = SelectedInstall;
        if (item is null)
        {
            OnPropertyChanged(nameof(ModCountText)); OnPropertyChanged(nameof(NoMatchText));
            UpdateEmptyState();
            return;
        }

        InstallRead read;
        bool fresh = !(reuseScan && _scans.ContainsKey(item));
        using var readCts = new CancellationTokenSource();
        _readCts = readCts;
        try
        {
            read = fresh ? await Task.Run(() => ReadInstall(item, readCts.Token)) : _scans[item];
        }
        catch (Exception) when (readCts.IsCancellationRequested)
        {
            throw new OperationCanceledException(readCts.Token);
        }
        catch (InvalidOperationException) when (item.IsRemote)
        {
            if (!await TryFixServerFolderAsync(item)) throw;
            read = await Task.Run(() => ReadInstall(item, readCts.Token));
        }
        finally
        {
            if (_readCts == readCts) _readCts = null;
        }
        // A hosted server whose Mods folder is locked is almost certainly running: say so now, not only in the banner.
        // Only once per server per session for reading (checking for builds re-reads it); changes always ask.
        while (fresh && !_quietRefresh && read.LockError is { } locked && !_lockPromptDeclined.Contains(item.Config.Key))
        {
            if (!AskServerStopped(item, locked))
            {
                _lockPromptDeclined.Add(item.Config.Key);
                break;
            }
            read = await Task.Run(() => ReadInstall(item));
        }
        if (read.LockError is null) _lockPromptDeclined.Remove(item.Config.Key);
        // Hosts lock the Mods folder while the server runs, and changes need it unlocked: locked now means the server
        // was started after the last change, so it has loaded it.
        else ClearRestartPending(item);
        _scans[item] = read;
        var (target, installed, lockError, problems) = (read.Target, read.Mods, read.LockError, read.Problems);
        item.Status = $"{target}, {installed.Count} mod{(installed.Count == 1 ? "" : "s")}" + (lockError is null ? "" : " · Mods folder locked");
        ServerLockText = lockError is null ? "" : LockedMessage(lockError);
        if (lockError is not null) Log($"{item.Name}: the Mods folder can't be changed right now ({lockError}).");

        var byRef = installed.GroupBy(m => m.ModReference, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var rows = new List<ModRow>();
        foreach (var mod in AllMods())
        {
            var builds = mod.Builds
                .Where(b => b.Assets.ContainsKey(target) && (IncludePrereleases || !b.Prerelease))
                .Select(b => new BuildOption(b)).ToList();
            byRef.TryGetValue(mod.ModReference, out var inst);
            rows.Add(new ModRow(mod.ModReference, mod, inst, builds, item.IsServer, ProblemsFor(mod.ModReference)));
        }
        // Dev builds installed here that are no longer in the sources, so they can still be removed.
        foreach (var inst in installed.Where(m => m.Owner == ModOwner.Sdmm && rows.All(r => !r.ModReference.Equals(m.ModReference, StringComparison.OrdinalIgnoreCase))))
            rows.Add(new ModRow(inst.ModReference, null, inst, [], item.IsServer, ProblemsFor(inst.ModReference)));
        int problemCount = rows.Count(r => r.HasProblems);
        if (problemCount > 0) Log($"{item.Name}: {problemCount} installed mod(s) have problems; filter by 'Has problems' to see them.");

        IReadOnlyList<ModProblem> ProblemsFor(string modRef) => problems.TryGetValue(modRef, out var list) ? list : [];

        foreach (var r in rows.OrderBy(r => r.ModReference, StringComparer.OrdinalIgnoreCase))
        {
            ApplySmr(r);
            // Picking another source or version changes whether Install is possible.
            r.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ModRow.CanInstall)) InstallCommand.NotifyCanExecuteChanged();
            };
            Mods.Add(r);
        }
        _rowsFor = item;
        SelectedMod = keepSelected is null ? null : Mods.FirstOrDefault(r => r.ModReference == keepSelected);
        OnPropertyChanged(nameof(ModCountText)); OnPropertyChanged(nameof(NoMatchText));
        ModsView.Refresh();
        UpdateEmptyState();
        InstallCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        RefreshUpdateCount();
        // Only the listed mods' dependencies: other tools' mods outside your sources aren't listed (or fixed up).
        _unmet = DependencyFixer.FindUnmet(installed, Mods.Select(r => r.ModReference));
        UpdateModpackState(item, installed);
        UpdateDependencyBanner();
    }

    private sealed record InstallRead(ModTarget Target, IReadOnlyList<InstalledMod> Mods, string? LockError,
        IReadOnlyDictionary<string, IReadOnlyList<ModProblem>> Problems, long Changelist = 0);

    /// <summary>
    /// The last full read of each install (patched after a change), reused when the install is picked again: switching
    /// between the game and server tabs doesn't read them again. "Check for new mod builds" (and coming back after a
    /// while, see <see cref="RefreshAfterAwayAsync"/>) drops them all; a change that reaches an install that isn't
    /// selected drops its read (see <see cref="_touched"/>).
    /// </summary>
    private readonly Dictionary<InstallItem, InstallRead> _scans = new();

    /// <summary>The saved read of the selected install, if there is one.</summary>
    private (InstallItem Item, InstallRead Read)? CurrentScan =>
        SelectedInstall is { } i && _scans.TryGetValue(i, out var read) ? (i, read) : null;

    /// <summary>Installs opened by the running change (not a read-only operation); see <see cref="DropTouchedReads"/>.</summary>
    private readonly HashSet<InstallItem> _touched = new();

    /// <summary>
    /// After a change: drops the saved reads of the installs it opened other than the selected one (sync, modpacks and
    /// matching can change the other side). The selected install's read is patched by RefreshAfterChangeAsync.
    /// </summary>
    private void DropTouchedReads()
    {
        List<InstallItem> touched;
        lock (_touched) { touched = _touched.ToList(); _touched.Clear(); }
        foreach (var t in touched)
            if (t != SelectedInstall) _scans.Remove(t);
    }

    /// <summary>Mods changed by the running operation (installed, removed, taken over); RefreshAfterChangeAsync re-reads only these.</summary>
    private readonly HashSet<string> _changed = new(StringComparer.OrdinalIgnoreCase);

    private void MarkChanged(IEnumerable<string> modRefs)
    {
        lock (_changed) foreach (var r in modRefs) _changed.Add(r);
    }

    /// <summary>
    /// After installing, removing or taking over mods: re-reads only the changed mod folders and rebuilds the list from
    /// the last full read. Over SFTP/FTP a full read costs a round trip per file; this needs a few per changed mod.
    /// Falls back to a full read when there's no earlier read of this install.
    /// </summary>
    private async Task RefreshAfterChangeAsync(InstallItem? item = null)
    {
        item ??= SelectedInstall;
        List<string> refs;
        lock (_changed) { refs = _changed.ToList(); _changed.Clear(); }
        if (item is null) return;
        NoteForModpack(item, refs);
        if (item != SelectedInstall)
        {
            _scans.Remove(item); // read it fresh when it's picked again
            return;
        }
        if (!_scans.TryGetValue(item, out var prev))
        {
            await BuildRowsAsync();
            return;
        }
        var smm = item.IsRemote ? null : _smm;
        var read = await Task.Run(() =>
        {
            using var o = Open(item);
            var fs = o.Install.FileSystem;
            var mods = prev.Mods.Where(m => !refs.Contains(m.ModReference, StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (var r in refs)
                foreach (var (root, inGf) in new[] { (InstallPaths.ModsDir, false), (InstallPaths.GameFeaturesDir, true) })
                {
                    var folder = InstallPaths.Combine(root, r);
                    if (fs.DirectoryExists(folder)) mods.Add(ModScanner.Inspect(fs, folder, r, inGf));
                }
            var problems = ModHealth.Check(mods, prev.Changelist, smm, item.IsRemote ? null : item.Config.Path, fs);
            // A change just went through, so the Mods folder was writable.
            return prev with { Mods = mods, Problems = problems, LockError = null };
        });
        _scans[item] = read;
        Log($"Re-read {refs.Count} changed mod folder{(refs.Count == 1 ? "" : "s")} on {item.Name}.");
        await BuildRowsAsync(reuseScan: true);
    }

    /// <summary>
    /// Reads an install's platform and mods, checks the installed mods for problems (ModHealth), and for a hosted
    /// server checks the Mods folder can be changed.
    /// </summary>
    /// <param name="ct">Cancels by closing the connection, so even a slow SFTP/FTP listing stops at once.</param>
    private InstallRead ReadInstall(InstallItem item, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var opened = Open(item);
        using var stop = ct.Register(() =>
        {
            // A kept-open connection has to be closed itself; disposing what Open returned only hands it back.
            _connections.Abort(item);
            try { opened.Dispose(); }
            catch (Exception) { } // closing mid-operation; the read throws and is treated as cancelled
        });
        var info = opened.Install.Detect();
        var fs = opened.Install.FileSystem;
        // The write check (several steps, ~3 s on a hosted server) runs alongside the scan where the connection takes
        // several requests at once. Its throwaway folder starts with a dot, which scans skip.
        var access = item.IsRemote && fs.MaxConcurrentRequests > 1 ? Task.Run(() => ModsFolderAccess.Check(fs)) : null;
        IReadOnlyList<InstalledMod> mods;
        try
        {
            mods = ModScanner.Scan(fs);
        }
        catch
        {
            try { access?.Wait(); } catch (Exception) { } // finish (or fail) before the connection is handed back
            throw;
        }
        var lockError = !item.IsRemote ? null : access is not null ? access.GetAwaiter().GetResult() : ModsFolderAccess.Check(fs);
        var problems = ModHealth.Check(mods, info.Changelist, item.IsRemote ? null : _smm, item.IsRemote ? null : item.Config.Path, fs);
        return new InstallRead(info.Target, mods, lockError, problems, info.Changelist);
    }

    /// <summary>Servers whose "probably running" prompt was dismissed while just reading them (asked again once unlocked).</summary>
    private readonly HashSet<string> _lockPromptDeclined = [];

    /// <summary>Shown under the server banner when the hosted server's Mods folder is locked; empty otherwise.</summary>
    [ObservableProperty] private string _serverLockText = "";

    /// <summary>
    /// Explains a locked Mods folder. Hosts such as Indifferent Broccoli lock it while the server runs, so the fix is
    /// to stop the server in the host's panel, change mods, then start it again.
    /// </summary>
    private static string LockedMessage(string serverError) =>
        "The server's Mods folder is locked, so mods can't be changed right now; the server is probably running. Stop it in your host's panel, then check again.";

    /// <summary>What to do with the server around a change: hosted ones lock their files while running.</summary>
    private static string ServerNote(InstallItem item) => item.IsRemote
        ? "If the server is running, stop it in your host's panel first; start it again afterwards."
        : "Restart the server afterwards.";

    /// <summary>
    /// Before changing a hosted server's mods: if its Mods folder is locked, says the server is probably running and
    /// offers to check again once it's stopped. False if it stays locked (nothing is changed then).
    /// </summary>
    private bool EnsureServerWritable(InstallItem item, GameInstall install)
    {
        if (!item.IsRemote) return true;
        if (ModsFolderAccess.Check(install.FileSystem) is not { } error)
        {
            ServerLockText = "";
            return true;
        }
        while (true)
        {
            ServerLockText = LockedMessage(error);
            // Called from worker threads; the prompt marshals itself to the UI thread.
            if (!AskServerStopped(item, error))
            {
                Log($"{item.Name}: the Mods folder is locked ({error}); nothing was changed.");
                return false;
            }
            if (ModsFolderAccess.Check(install.FileSystem) is not { } again)
            {
                ServerLockText = "";
                return true;
            }
            error = again;
        }
    }

    /// <summary>
    /// A hosted server's "Game folder" didn't hold the game. Hosts' logins often start a level or more above it, so
    /// look for FactoryGame below it: one match is used automatically (and logged); several are offered in turn.
    /// Returns true if the path was changed (read again).
    /// </summary>
    private async Task<bool> TryFixServerFolderAsync(InstallItem item)
    {
        Status = $"Looking for the game folder on '{item.Name}'…";
        var found = await Task.Run(() =>
        {
            using var opened = Open(item);
            return GameRootFinder.FindAll(opened.Install.FileSystem);
        });
        string Full(string rel) => "/" + string.Join('/', new[] { item.Config.Path.Trim('/'), rel }.Where(s => s.Length > 0));
        var candidates = found.Where(f => f.Length > 0).Select(Full).ToList();
        if (candidates.Count == 0) return false;

        string? path = candidates.Count == 1 ? candidates[0]
            : candidates.FirstOrDefault(c => _dialogs.Confirm("Game folder found",
                $"'{item.Name}' has the game in more than one folder:\n{string.Join("\n", candidates)}\n\nUse {c} as the server's Game folder? (No shows the next one.)"));
        if (path is null) return false;
        Log($"{item.Name}: the game wasn't in {item.Config.Path}; found it in {path} and switched the server's Game folder there (change it under Settings → Games & servers).");
        item.Config.Path = path;
        item.Refresh();
        SaveConfig();
        RememberSelection();
        return true;
    }

    // ---- empty list -----------------------------------------------------------------------------------------

    public enum EmptyStateKind { None, NoServer, NoInstall, NoSources, NoMods }

    [ObservableProperty] private EmptyStateKind _emptyState;
    [ObservableProperty] private string _emptyStateText = "";
    [ObservableProperty] private string _emptyStateButtonText = "";

    /// <summary>Explains an empty mod list and offers the one step that fills it.</summary>
    private void UpdateEmptyState()
    {
        if (Mods.Count > 0 && SelectedInstall is not null)
        {
            EmptyState = EmptyStateKind.None;
            return;
        }
        (EmptyState, EmptyStateText, EmptyStateButtonText) =
            IsServerMode && !HasServers ? (EmptyStateKind.NoServer,
                "No server is set up yet. Add a hosted server with its SFTP or FTP login, or a dedicated server on this PC, to install and update its mods directly.", "Add server…")
            : IsServerMode && SelectedInstall is null ? (EmptyStateKind.NoServer, "Pick a server in the sidebar.", "")
            : !IsServerMode && !HasLocalInstalls ? (EmptyStateKind.NoInstall,
                "No game installation is set up yet. Auto-detect finds Steam and Epic installs, or add the folder yourself.", "Games & servers…")
            : !HasSources ? (EmptyStateKind.NoSources,
                $"No mod sources yet. {Product.Short} lists the dev builds it finds in the GitHub releases of the users, organizations or repos you add under Settings → Mod sources.", "Add sources…")
            : (EmptyStateKind.NoMods,
                "No mods found. Click Check for new mod builds, or check that your sources publish releases with Alpakit zips (<Mod>-Windows.zip and so on).", "");
    }

    [RelayCommand]
    private void EmptyStateAction()
    {
        switch (EmptyState)
        {
            case EmptyStateKind.NoServer: AddServerInstall(); break;
            case EmptyStateKind.NoInstall: _dialogs.ShowInstalls(); break;
            case EmptyStateKind.NoSources: _dialogs.ShowSources(); break;
        }
    }

    // ---- SMR (ficsit.app) listings ---------------------------------------------------------------------------

    private readonly Dictionary<string, Sdmm.Core.Smr.SmrMod> _smrMods = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Mod references already looked up on SMR (found or not), so a rebuild only asks about new ones.</summary>
    private readonly HashSet<string> _smrLookedUp = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Decoded logos by SMR mod id. Failed downloads aren't stored, so the next check tries again.</summary>
    private readonly Dictionary<string, System.Windows.Media.ImageSource> _logos = new(StringComparer.Ordinal);
    private static readonly TimeSpan LogoMaxAge = TimeSpan.FromDays(7);

    [ObservableProperty] private bool _useSmr;

    partial void OnUseSmrChanged(bool value)
    {
        _config.UseSmr = value;
        SaveConfig();
        if (!value)
        {
            _smrMods.Clear();
            _smrLookedUp.Clear();
            foreach (var r in Mods) { r.Smr = null; r.Logo = null; r.ShowSmrTab = false; }
            ModsView.Refresh();
            Log("SMR lookups turned off.");
        }
        else if (!IsBusy)
        {
            _ = RunBusy("Looking up mods on SMR…", () => LoadSmrAsync(refreshAll: true));
        }
    }

    private void ApplySmr(ModRow row)
    {
        if (!UseSmr || !_smrMods.TryGetValue(row.ModReference, out var smr)) return;
        row.Branch = BranchOf(SelectedInstall);
        row.Smr = smr;
        if (_logos.TryGetValue(smr.Id, out var logo)) row.Logo = logo;
    }

    /// <summary>
    /// Looks the listed mods up on SMR (batched into few requests), then fetches logos (cached on disk for a week).
    /// <paramref name="refreshAll"/> re-asks about every mod (after a GitHub check, so stats stay current); otherwise
    /// only mods not looked up yet are asked about. SMR is optional extra information, so failures are logged only.
    /// </summary>
    private async Task LoadSmrAsync(bool refreshAll)
    {
        if (!UseSmr || Mods.Count == 0) return;
        using var smr = new Sdmm.Core.Smr.SmrClient();
        var refs = Mods.Select(m => m.ModReference).Where(r => refreshAll || !_smrLookedUp.Contains(r))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (refs.Count > 0)
        {
            try
            {
                var found = await smr.GetModsAsync(refs);
                foreach (var r in refs)
                {
                    _smrLookedUp.Add(r);
                    _smrMods.Remove(r);
                }
                foreach (var (r, mod) in found) _smrMods[r] = mod;
                Log($"SMR: {found.Count} of {refs.Count} mods are published on ficsit.app.");
            }
            catch (Sdmm.Core.Smr.SmrException ex)
            {
                Log("SMR lookup skipped: " + ex.Message);
                return;
            }
        }
        foreach (var r in Mods) ApplySmr(r);
        ModsView.Refresh();
        RefreshUpdateCount();

        var logoDir = Path.Combine(CachePath, "smr-logos");
        var wanted = Mods.Select(r => r.Smr).OfType<Sdmm.Core.Smr.SmrMod>()
            .Where(m => m.LogoUrl is not null && !_logos.ContainsKey(m.Id)).DistinctBy(m => m.Id).ToList();
        foreach (var mod in wanted)
        {
            var image = await LoadLogoAsync(smr, mod, logoDir);
            if (image is null)
            {
                Log($"SMR: couldn't load the logo for {mod.ModReference}.");
                continue;
            }
            _logos[mod.Id] = image;
            foreach (var r in Mods.Where(r => r.Smr?.Id == mod.Id)) r.Logo = image;
        }
    }

    private static int _logoCachePruned;

    /// <summary>
    /// Once per session: deletes cached SMR logos not refreshed for 30 days. Browsing SMR caches a logo per mod seen,
    /// so without this the folder only ever grows. Ones still needed are downloaded again.
    /// </summary>
    private static void PruneLogoCache(string dir)
    {
        if (Interlocked.Exchange(ref _logoCachePruned, 1) == 1 || !Directory.Exists(dir)) return;
        try
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.img").Where(f => DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(30)))
            {
                f.Delete();
                Sdmm.Core.Diagnostics.FileLog.Write("cache", $"pruned SMR logo {f.FullName}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Loads an SMR logo from the disk cache (a week old at most) or downloads it. Null if unavailable.</summary>
    internal static async Task<System.Windows.Media.ImageSource?> LoadLogoAsync(Sdmm.Core.Smr.SmrClient smr, Sdmm.Core.Smr.SmrMod mod, string dir)
    {
        PruneLogoCache(dir);
        try
        {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, mod.Id + ".img");
            byte[]? bytes = null;
            if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < LogoMaxAge)
                bytes = await File.ReadAllBytesAsync(file);
            if (bytes is null)
            {
                bytes = await smr.DownloadLogoAsync(mod.LogoUrl!);
                if (bytes is null) return null;
                await File.WriteAllBytesAsync(file, bytes);
                Sdmm.Core.Diagnostics.FileLog.Write("cache", $"saved SMR logo {file}");
            }
            return DecodeImage(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Decodes PNG/JPEG/WebP through Windows' codecs. WebP needs the WebP codec that ships with most Windows 10/11
    /// installs; without it this returns null and the row keeps its initials tile.
    /// </summary>
    private static System.Windows.Media.ImageSource? DecodeImage(byte[] bytes)
    {
        try
        {
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 168; // the largest tile is 84 px; 2x for high-DPI screens
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException or IOException)
        {
            return null;
        }
    }

    // ---- coming back after a while -------------------------------------------------------------------------

    /// <summary>How long the app must have been in the background before it checks again, in minutes (Settings → Updates).</summary>
    public static IReadOnlyList<int> RefreshAfterAwayChoices { get; } = [15, 30, 60, 120];

    [ObservableProperty] private bool _refreshAfterAway;
    [ObservableProperty] private int _refreshAfterAwayMinutes;

    partial void OnRefreshAfterAwayChanged(bool value)
    {
        _config.RefreshAfterAway = value;
        SaveConfig();
    }

    partial void OnRefreshAfterAwayMinutesChanged(int value)
    {
        _config.RefreshAfterAwayMinutes = value;
        SaveConfig();
    }

    /// <summary>
    /// The app was in the background for <paramref name="away"/>. If that's at least the chosen time, checks GitHub and
    /// reads the selected install again, without pop-ups. Skipped while something is running.
    /// </summary>
    public async Task RefreshAfterAwayAsync(TimeSpan away)
    {
        if (!RefreshAfterAway || away < TimeSpan.FromMinutes(RefreshAfterAwayMinutes) || IsBusy) return;
        Log($"Back after {away.TotalMinutes:0} minutes: checking for new builds and reading {SelectedInstall?.Name ?? "the install"} again.");
        await RefreshCoreAsync(automatic: true);
    }

    // ---- SDMM updates -------------------------------------------------------------------------------------

    [ObservableProperty] private bool _checkUpdatesOnStartup;

    partial void OnCheckUpdatesOnStartupChanged(bool value)
    {
        _config.CheckForUpdatesOnStartup = value;
        SaveConfig();
    }

    // ---- logs ---------------------------------------------------------------------------------------------------

    /// <summary>The detailed log (Settings → Storage). Off by default; crash.log is written regardless.</summary>
    [ObservableProperty] private bool _verboseLogging;

    partial void OnVerboseLoggingChanged(bool value)
    {
        if (!value) Sdmm.Core.Diagnostics.FileLog.Write("log", "Detailed logging off.");
        _config.VerboseLogging = value;
        ConfigureLogs();
        SaveConfig();
        Log(value ? $"Detailed logging on: {Sdmm.Core.Diagnostics.FileLog.Path}" : "Detailed logging off.");
        OnPropertyChanged(nameof(LogFolder));
    }

    /// <summary>Where both log files live: next to the settings file.</summary>
    public string LogFolder => Path.GetDirectoryName(Path.GetFullPath(_configPath))!;

    private void ConfigureLogs()
    {
        Sdmm.Core.Diagnostics.FileLog.ShowLoginNames = _config.LogLoginNames;
        Sdmm.Core.Diagnostics.FileLog.Configure(LogFolder, _config.VerboseLogging);
        if (_config.VerboseLogging)
            Sdmm.Core.Diagnostics.FileLog.Write("app", $"{Brand.Current.Name} {AppInfo.Version} on {Environment.OSVersion}, .NET {Environment.Version}; settings {_configPath}");
    }

    /// <summary>Opens the folder holding the log files in Explorer.</summary>
    [RelayCommand]
    private void OpenLogFolder()
    {
        Directory.CreateDirectory(LogFolder);
        Log($"Opening {LogFolder} in Explorer");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{LogFolder}\"") { UseShellExecute = true });
    }

    public string AppVersionText => $"v{AppInfo.Version}";

    /// <summary>Set just before the self-updater closes the app, so closing doesn't ask about the running operation.</summary>
    public bool ClosingForUpdate { get; private set; }

    /// <summary>Called after startup; respects the startup toggle and a skipped version.</summary>
    public Task CheckForUpdatesOnStartupAsync() =>
        _config.CheckForUpdatesOnStartup ? CheckForAppUpdateAsync(manual: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task CheckForUpdates() => CheckForAppUpdateAsync(manual: true);

    private async Task CheckForAppUpdateAsync(bool manual)
    {
        Sdmm.Core.Updates.UpdateCheckResult result;
        try
        {
            using var gh = CreateGitHub();
            result = await Sdmm.Core.Updates.UpdateChecker.CheckAsync(gh, AppInfo.UpdateSource, AppInfo.Version);
        }
        catch (Exception ex) when (ex is GitHubApiException or System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            Log("Update check failed: " + ex.Message);
            if (manual) _dialogs.Error("Check for updates", "Couldn't check for updates: " + ex.Message);
            return;
        }

        Log("Update check: " + result.Message);
        if (result.Status != Sdmm.Core.Updates.UpdateCheckStatus.UpdateAvailable)
        {
            if (manual)
            {
                var msg = result.Status == Sdmm.Core.Updates.UpdateCheckStatus.SourceNotFound
                    ? result.Message + $"\n\n{Product.Short}'s release page isn't published yet, so there's nothing to check against."
                    : result.Message;
                _dialogs.Info("Check for updates", msg);
            }
            return;
        }

        var update = result.Update!;
        if (!manual && string.Equals(_config.SkippedUpdateTag, update.Tag, StringComparison.Ordinal))
        {
            Log($"Update {update.Tag} was skipped earlier; not asking again.");
            return;
        }

        bool canSelfUpdate = AppUpdater.CanSelfUpdate(out var reason);
        switch (_dialogs.AskUpdate(update, AppInfo.Version.ToString(), canSelfUpdate, reason))
        {
            case UpdateChoice.SkipVersion:
                _config.SkippedUpdateTag = update.Tag;
                SaveConfig();
                Log($"Skipping {Product.Short} {update.Tag}. A newer release will still be offered.");
                break;
            case UpdateChoice.UpdateNow when !canSelfUpdate:
                OpenUrl(update.HtmlUrl ?? AppInfo.UpdateSource.ReleasesUrl);
                break;
            case UpdateChoice.UpdateNow:
                await RunBusy($"Downloading {Product.Short} {update.Tag}…", async () =>
                {
                    using var gh = CreateGitHub();
                    if (await AppUpdater.ApplyAsync(gh, AppInfo.UpdateSource, update) is { } cliNote) Log(cliNote);
                    Log($"Updated to {update.Tag}; restarting.");
                    ClosingForUpdate = true; // the new copy is already starting; don't ask whether to close
                    Application.Current.Shutdown();
                });
                break;
        }
    }

    // ---- missing dependencies ---------------------------------------------------------------------------

    /// <summary>Dependencies of the listed mods that are missing or the wrong version, from the last read of the install.</summary>
    private IReadOnlyList<DependencyNeed> _unmet = [];

    /// <summary>Above the list: which dependencies are missing, with a button to install them. Empty when none are.</summary>
    [ObservableProperty] private string _dependencyBannerText = "";

    private void UpdateDependencyBanner()
    {
        DependencyBannerText = _unmet.Count == 0 ? ""
            : _unmet.Count == 1
                ? $"{_unmet[0].ModReference} is {(_unmet[0].Installed is null ? "missing" : "the wrong version")}: {string.Join(", ", _unmet[0].Requirements.Select(r => $"{r.NeededBy} needs {r.RangeText}").Distinct())}. The game won't start with it like this."
                : $"{_unmet.Count} dependencies are missing or the wrong version: {string.Join(", ", _unmet.Select(n => n.ModReference))}. The game won't start with them like this.";
        InstallDependenciesCommand.NotifyCanExecuteChanged();
    }

    private bool CanInstallDependencies(ModRow? row) =>
        !IsBusy && SelectedInstall is not null && (row is null ? _unmet.Count > 0 : row.HasUnmetDependencies);

    /// <summary>
    /// Installs the dependencies that are missing or too old, for one mod (from the details panel) or for every listed
    /// mod (the banner). Each comes from your GitHub sources or imported zips; otherwise it says which ones to get with
    /// SMM instead. Shows the whole plan first.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanInstallDependencies))]
    private Task InstallDependenciesAsync(ModRow? row) => RunBusy("Installing missing dependencies…", async () =>
    {
        EnsureRowsMatchSelection();
        var item = SelectedInstall!;
        if (CurrentScan is not { } scan || scan.Item != item) return;
        var needs = row is null ? _unmet
            : DependencyFixer.FindUnmet(scan.Read.Mods, [row.ModReference]);
        if (needs.Count == 0)
        {
            _dialogs.Info("Install missing dependencies", "Nothing is missing any more.");
            return;
        }
        var fixes = DependencyFixer.Plan(needs, AllMods(), scan.Read.Target, IncludePrereleases);
        var github = fixes.Where(f => f.Build is not null).ToList();
        var cant = fixes.Where(f => !f.CanFix).ToList();

        var text = new System.Text.StringBuilder();
        if (github.Count > 0)
        {
            text.Append($"Install into '{item.Name}':\n");
            foreach (var f in github)
                text.Append($"\n• {f.Need.ModReference} {f.Build!.Tag} from {(f.Build.IsImported ? "an imported zip" : f.Build.RepoFullName)}");
        }
        if (cant.Count > 0)
        {
            if (text.Length > 0) text.Append("\n\n");
            text.Append(github.Count > 0 ? "These can't be installed from here:\n" : $"{Product.Short} can't install these:\n");
            foreach (var f in cant) text.Append($"\n• {f.Need.Describe()}: {f.WhyNot}");
        }
        if (github.Count == 0)
        {
            _dialogs.Error("Install missing dependencies", text.ToString());
            return;
        }
        if (item.IsServer) text.Append("\n\n" + ServerNote(item));
        if (!_dialogs.Confirm("Install missing dependencies", text.ToString())) return;

        if (await InstallBuildsAsync(item, github.Select(f => f.Build!).ToList()))
            await RefreshAfterChangeAsync(item);
        if (_unmet.Count > 0)
            Log($"Still unmet after installing: {string.Join(", ", _unmet.Select(n => n.Describe()))}. A dependency's own dependencies show up here once it's installed.");
    });

    // ---- install / remove -------------------------------------------------------------------------------

    private bool CanInstall(ModRow? row) => !IsBusy && row?.CanInstall == true && SelectedInstall is not null;

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private Task InstallAsync(ModRow? row) => RunBusy($"Installing {row?.ModReference}…", async () =>
    {
        EnsureRowsMatchSelection();
        var item = SelectedInstall!;
        // No "are you sure" for a server: the click is the decision, and the restart banner afterwards says what's next.
        // Real problems (dependencies, low disk space, VirusTotal, a locked server) still ask or explain.
        await InstallBuildsAsync(item, [row!.SelectedBuild!.Build]);
        await RefreshAfterChangeAsync(item);
    });

    /// <summary>
    /// Downloads, plans (with confirmations) and installs a batch of builds into one install. Returns false if the
    /// plan was refused or the user cancelled; failures throw.
    /// </summary>
    private async Task<bool> InstallBuildsAsync(InstallItem item, IReadOnlyList<ModBuild> builds)
    {
        using var opened = await Task.Run(() => Open(item));
        var info = await Task.Run(() => opened.Install.Detect());
        if (!await Task.Run(() => EnsureServerWritable(item, opened.Install))) return false;

        long bytes = builds.Sum(b => b.Assets.TryGetValue(info.Target, out var a) && b.LocalZips is null ? a.Size : 0);
        if (DiskSpaceWarning(item, bytes) is { } space && !_dialogs.Confirm("Low disk space", space + "\n\nInstall anyway?"))
            return false;

        using var gh = CreateGitHub();
        var cache = CreateCache();
        var requests = new List<InstallRequest>();
        foreach (var b in builds)
        {
            if (!b.Assets.TryGetValue(info.Target, out var asset))
                throw new InvalidOperationException($"{b.ModReference} {b.Tag} has no {info.Target} build.");
            if (b.LocalZips?.TryGetValue(info.Target, out var localZip) == true)
            {
                // Imported by hand: no download. The marker records no repo, which means "local file".
                Log($"{b.ModReference}: using imported {asset.Name} {b.Tag}");
                var local = await Task.Run(() => ModPackage.Open(localZip));
                requests.Add(new InstallRequest(local, new PackageSource(null, b.Tag, asset.Name)));
                continue;
            }
            Log($"{b.ModReference}: getting {asset.Name} ({asset.Size / 1048576.0:0.0} MB) from {b.RepoFullName} {b.Tag}");
            var pkg = await cache.GetAsync(gh, b, info.Target);
            requests.Add(new InstallRequest(pkg, new PackageSource(b.RepoFullName, b.Tag, asset.Name)));
        }
        return await InstallRequestsAsync(item, opened, requests, cache, CachedRemoteMods(item));
    }

    /// <summary>
    /// The installed mods from the last full read of a hosted server, or null to read them again. Over SFTP/FTP a full
    /// read costs round trips for every mod; the installer re-checks each folder it changes, so this list is enough
    /// for planning. Local installs are read fresh, which is cheap.
    /// </summary>
    private IReadOnlyList<InstalledMod>? CachedRemoteMods(InstallItem item) =>
        item.IsRemote && CurrentScan is { } s && s.Item == item ? s.Read.Mods : null;

    /// <summary>Plans (with confirmations) and installs downloaded packages into an open install. False if refused or cancelled.</summary>
    /// <param name="installed">What's installed, when the caller just read it; saves the planner reading it again.</param>
    /// <param name="virusTotalChecked">The caller already ran the VirusTotal check.</param>
    private async Task<bool> InstallRequestsAsync(InstallItem item, OpenedInstall opened, IReadOnlyList<InstallRequest> requests, PackageCache cache,
        IReadOnlyList<InstalledMod>? installed = null, bool virusTotalChecked = false)
    {
        if (!virusTotalChecked && !await VirusTotalGateAsync(requests)) return false;
        MarkChanged(requests.Select(r => r.Package.ModReference));
        var plan = await Task.Run(() => new InstallPlanner().Plan(opened.Install, requests, item.IsRemote ? null : _smm, installed));
        foreach (var w in plan.Issues.Where(i => i.Level == IssueLevel.Warning)) Log($"Note: {w.Message}");

        if (plan.IsBlocked)
        {
            var reasons = plan.Issues.Where(i => i.Level == IssueLevel.Blocked).Select(i => "• " + i.Message).Distinct();
            _dialogs.Error("Can't install", string.Join("\n\n", reasons));
            Log("Install refused: " + string.Join(" | ", plan.Issues.Where(i => i.Level == IssueLevel.Blocked).Select(i => i.Code).Distinct()));
            return false;
        }

        var confirmed = new HashSet<string>();
        var needs = plan.NeedingConfirmation;
        if (needs.Count > 0)
        {
            var text = string.Join("\n\n", needs.Select(i => "• " + i.Message).Distinct()) + "\n\nInstall anyway?";
            if (!_dialogs.Confirm("Problems found", text))
            {
                Log("Install cancelled.");
                return false;
            }
            foreach (var i in needs) confirmed.Add(i.Code);
        }

        InstallResult result;
        try
        {
            result = await Task.Run(() =>
            {
                var installer = new Installer(Log);
                // Leftovers from an install that was interrupted (crash, power loss); otherwise they'd stay forever.
                installer.CleanupStaging(opened.Install);
                return installer.Execute(plan, confirmed);
            });
        }
        catch (Exception ex) when (item.IsRemote && ModsFolderAccess.Check(opened.Install.FileSystem) is { } lockError)
        {
            // The server locked the folder mid-install (it was started, say); the installer has rolled back.
            ServerLockText = LockedMessage(lockError);
            throw new Sdmm.Remote.RemoteRefusedException(lockError, ex);
        }
        Log($"Done: installed {result.Installed.Count}, already up to date {result.Skipped.Count}.");
        var freed = await Task.Run(() => cache.Prune(KeepBuildsPerAsset));
        if (freed > 0) Log($"Download cache: removed older builds ({freed / 1048576.0:0.0} MB freed; they can be downloaded again).");
        UpdateCacheSize();
        if (result.Installed.Count > 0) NoteServerChanged(item);
        return true;
    }

    private bool CanRemove(ModRow? row) => !IsBusy && row?.CanRemove == true && SelectedInstall is not null;

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private Task RemoveAsync(ModRow? row) => RunBusy($"Removing {row?.ModReference}…", async () =>
    {
        EnsureRowsMatchSelection();
        var item = SelectedInstall!;
        // Every installed mod counts, not just the listed ones (SMM's mods can depend on a dev build too).
        var installedHere = CurrentScan is { } last && last.Item == item ? last.Read.Mods
            : await Task.Run(() => { using var o = Open(item); return ModScanner.Scan(o.Install.FileSystem); });
        var deps = DependentsWarning(installedHere, [row!.ModReference]);
        if (!_dialogs.Confirm("Remove dev build", $"Remove {row.ModReference} from {item.Name}?\n\nThe build stays in the download cache, so you can reinstall it without downloading again." +
                (deps is null ? "" : "\n\n" + deps)))
            return;
        bool removed = await Task.Run(() =>
        {
            using var opened = Open(item);
            if (!EnsureServerWritable(item, opened.Install)) return false;
            MarkChanged([row.ModReference]);
            new Installer(Log).Uninstall(opened.Install, row.ModReference);
            NoteForModpack(item, [row.ModReference], removed: true);
            return true;
        });
        if (!removed) return;
        NoteServerChanged(item);
        await RefreshAfterChangeAsync(item);
    });

    // ---- server sync ------------------------------------------------------------------------------------

    private bool CanSync() => !IsBusy && SelectedLocal is not null && SelectedServer is not null;

    /// <summary>The pair and direction the sync lines were compared for; Match refuses if any changed since.</summary>
    private (InstallItem Server, InstallItem Local, SyncDirection Direction)? _syncFor;

    [ObservableProperty] private string _syncSummary = "";

    /// <summary>Sync window: change the game to match the server (default), or the server to match the game.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncGameMatchesServer), nameof(SyncTargetText))]
    [NotifyCanExecuteChangedFor(nameof(ApplySyncCommand))]
    private bool _syncServerMatchesGame;

    public bool SyncGameMatchesServer
    {
        get => !SyncServerMatchesGame;
        set => SyncServerMatchesGame = !value;
    }

    public string SyncTargetText => SyncServerMatchesGame
        ? $"Changes the server '{SelectedServer?.Name}' to match your game '{SelectedLocal?.Name}'."
        : $"Changes your game '{SelectedLocal?.Name}' to match the server '{SelectedServer?.Name}'.";

    partial void OnSyncServerMatchesGameChanged(bool value)
    {
        SyncLines.Clear();
        SyncSummary = "";
        _syncFor = null;
    }

    private SyncDirection CurrentSyncDirection => SyncServerMatchesGame ? SyncDirection.ServerMatchesGame : SyncDirection.GameMatchesServer;

    [RelayCommand(CanExecute = nameof(CanSync))]
    private Task SyncFromServerAsync() => RunBusy("Comparing with the server…", CompareWithServerAsync);

    private async Task CompareWithServerAsync()
    {
        var server = SelectedServer!;
        var local = SelectedLocal!;
        var direction = CurrentSyncDirection;
        if (_discovery is null) await RefreshFromGitHubForSync();

        var (serverMods, localMods, serverTarget, localTarget) = await Task.Run(() =>
        {
            using var s = Open(server);
            var st = s.Install.Detect().Target;
            using var l = Open(local);
            var lt = l.Install.Detect().Target;
            return (ModScanner.Scan(s.Install.FileSystem), ModScanner.Scan(l.Install.FileSystem), st, lt);
        });
        var items = ServerSync.Compare(serverMods, localMods, new DiscoveryResult(AllMods(), [], []),
            direction == SyncDirection.GameMatchesServer ? localTarget : serverTarget, direction);
        SyncLines.Clear();
        // Every mod on either side is listed (SMM's and hand-installed ones too): what will change first, then what needs
        // fixing by hand, then one-sided mods, then the ones already in sync.
        static int Order(SyncStatus s) => s switch
        {
            SyncStatus.Install or SyncStatus.FromSmr or SyncStatus.Remove => 0,
            SyncStatus.BuildNotFound or SyncStatus.ManagedElsewhere => 1,
            SyncStatus.ServerOnly or SyncStatus.ClientOnly => 2,
            _ => 3,
        };
        foreach (var i in items.OrderBy(i => Order(i.Status)).ThenBy(i => i.ModReference, StringComparer.OrdinalIgnoreCase))
            SyncLines.Add(new SyncLine(i));
        _syncFor = (server, local, direction);

        int toInstall = items.Count(i => i.Status == SyncStatus.Install);
        int toRemove = items.Count(i => i.Status == SyncStatus.Remove);
        int blocking = items.Count(i => i.Status is SyncStatus.BuildNotFound or SyncStatus.ManagedElsewhere or SyncStatus.FromSmr);
        int oneSided = items.Count(i => i.Status is SyncStatus.ServerOnly or SyncStatus.ClientOnly);
        var (changing, other) = direction == SyncDirection.GameMatchesServer ? (local.Name, server.Name) : (server.Name, local.Name);
        SyncSummary = toInstall + toRemove + blocking == 0
            ? $"{local.Name} and {server.Name} match; SML should let you join." + (oneSided > 0 ? $" ({oneSided} mod{(oneSided == 1 ? " is" : "s are")} only needed on one side.)" : "")
            : $"To make {changing} match {other}: install {toInstall}, remove {toRemove}." + (blocking > 0 ? $" {blocking} need{(blocking == 1 ? "s" : "")} fixing by hand (see Details)." : "");
        Log($"Compared {local.Name} with {server.Name} ({direction}): {toInstall} to install, {toRemove} to remove, {blocking} to fix by hand, {oneSided} one-sided.");
        ApplySyncCommand.NotifyCanExecuteChanged();
    }

    private async Task RefreshFromGitHubForSync()
    {
        using var gh = CreateGitHub();
        _discovery = await new ModDiscovery(gh).DiscoverAsync(_config.Sources);
        foreach (var e in _discovery.Errors) Log("GitHub: " + e);
        ReportDiscoveryProblems(_discovery);
    }

    private bool CanApplySync() => !IsBusy && SyncLines.Any(l => l.IsActionable) &&
                                   _syncFor is { } p && p.Server == SelectedServer && p.Local == SelectedLocal && p.Direction == CurrentSyncDirection;

    /// <summary>Installs and removes mods on the side being changed, for the ticked lines only.</summary>
    [RelayCommand(CanExecute = nameof(CanApplySync))]
    private Task ApplySyncAsync() => RunBusy("Matching…", async () =>
    {
        var direction = CurrentSyncDirection;
        var target = direction == SyncDirection.GameMatchesServer ? SelectedLocal! : SelectedServer!;
        var other = direction == SyncDirection.GameMatchesServer ? SelectedServer! : SelectedLocal!;
        var picked = SyncLines.Where(l => l.IsActionable && l.IsSelected).Select(l => l.Item).ToList();
        var installs = picked.Where(i => i.Status == SyncStatus.Install).Select(i => i.Build!).ToList();
        var removes = picked.Where(i => i.Status == SyncStatus.Remove).Select(i => i.ModReference).ToList();
        if (installs.Count + removes.Count == 0)
        {
            _dialogs.Info("Match", "Nothing is ticked.");
            return;
        }
        var targetMods = await Task.Run(() => { using var o = Open(target); return ModScanner.Scan(o.Install.FileSystem); });
        var text = $"Change {(target.IsServer ? "the server" : "your game")} '{target.Name}' to match '{other.Name}'?\n";
        if (installs.Count > 0) text += $"\nInstall: {string.Join(", ", installs.Select(b => $"{b.ModReference} {b.Tag}"))}";
        if (removes.Count > 0) text += $"\nRemove: {string.Join(", ", removes)} (kept in the download cache)";
        if (DependentsWarning(targetMods, removes) is { } deps) text += "\n\n" + deps;
        if (target.IsServer) text += "\n\n" + ServerNote(target);
        if (!_dialogs.Confirm("Match", text)) return;

        // The parts run one after another, with one result at the end.
        var steps = new List<string>();
        if (installs.Count > 0) steps.Add($"installing {installs.Count} dev build{(installs.Count == 1 ? "" : "s")}");
        if (removes.Count > 0) steps.Add($"removing {removes.Count} mod{(removes.Count == 1 ? "" : "s")}");
        int step = 0;
        void Next() => SyncStepText = $"Step {++step} of {steps.Count}: {steps[step - 1]}";
        try
        {
            if (installs.Count > 0)
            {
                Next();
                if (!await InstallBuildsAsync(target, installs)) return;
            }
            if (removes.Count > 0)
            {
                Next();
                bool removed = await Task.Run(() =>
                {
                    using var opened = Open(target);
                    if (!EnsureServerWritable(target, opened.Install)) return false;
                    var installer = new Installer(Log);
                    foreach (var r in removes) { installer.Uninstall(opened.Install, r); MarkChanged([r]); }
                    return true;
                });
                if (removed) NoteServerChanged(target);
            }
            SyncStepText = "Checking the result…";
            // Show the result: a successful match leaves only in-sync, one-sided and hand-fix lines.
            await CompareWithServerAsync();
            await RefreshAfterChangeAsync(target);
        }
        finally
        {
            SyncStepText = "";
        }
        var left = SyncLines.Count(l => l.IsActionable);
        _dialogs.Info("Match finished",
            $"Finished changing {(target.IsServer ? "the server" : "your game")} '{target.Name}' to match '{other.Name}'.\n\n" +
            (left == 0 ? "Everything that could be matched now matches." : $"{left} line{(left == 1 ? " still differs" : "s still differ")}; see the list.") +
            (target.IsServer ? "\n\n" + (target.IsRemote ? "Start (or restart) the server from your host's panel so it loads the changes." : "Restart the server so it loads the changes.") : ""));
    });

    /// <summary>The step a multi-part operation (Match) is on, shown in the sync window; empty otherwise.</summary>
    [ObservableProperty] private string _syncStepText = "";

    /// <summary>
    /// For a removal: the installed mods (that aren't being removed too) that require one of <paramref name="removing"/>,
    /// so the game won't load them afterwards. Null when nothing depends on them.
    /// </summary>
    private static string? DependentsWarning(IReadOnlyList<InstalledMod> installed, IReadOnlyCollection<string> removing) =>
        InstallChecks.DependentsWarning(installed, removing);

    // ---- installs tab -----------------------------------------------------------------------------------

    [RelayCommand]
    private void AddLocalInstall()
    {
        var folder = _dialogs.PickFolder("Pick the Satisfactory folder (the one containing FactoryGame and Engine)");
        if (folder is null) return;
        AddLocal(folder, null);
    }

    /// <param name="quiet">Log instead of showing an error when the folder isn't a game install (auto-detect).</param>
    private bool AddLocal(string folder, string? name, bool quiet = false)
    {
        if (Installs.Any(i => !i.IsRemote && string.Equals(Path.GetFullPath(i.Config.Path).TrimEnd('\\'), Path.GetFullPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
        {
            if (!quiet) Log($"{folder} is already in the list.");
            return false;
        }
        GameInfo info;
        try
        {
            info = GameInstall.Local("", folder).Detect();
        }
        catch (Exception ex)
        {
            if (quiet) Log($"Skipped {folder}: {ex.Message}");
            else _dialogs.Error("Not a game folder", ex.Message);
            return false;
        }
        name ??= $"{Path.GetFileName(folder.TrimEnd('\\'))} ({folder[..2]})";
        // Two installs from one store (two Steam libraries, say) would otherwise get the same name.
        if (Installs.Any(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            name = $"{name} - {Path.GetFileName(folder.TrimEnd('\\'))}";
        var cfg = new InstallConfig { Name = name, Kind = InstallKind.Local, Path = folder };
        Installs.Add(new InstallItem(cfg) { Status = $"{info.Target}, build {info.Changelist}" });
        SaveConfig();
        if (Installs[^1].IsServer) SelectedServer ??= Installs[^1];
        else SelectedLocal ??= Installs[^1];
        Log($"Added install {cfg.Name}: {folder} ({info.Target}, build {info.Changelist}).");
        return true;
    }

    [RelayCommand]
    private void AutoDetectInstalls()
    {
        int added = AutoDetect();
        if (added == 0) _dialogs.Info("Auto-detect", "No new installs found. Use Add folder… for an install in another place.");
    }

    /// <summary>Adds every Satisfactory install Steam, Epic and SMM know about that isn't listed yet. Returns how many were added.</summary>
    private int AutoDetect()
    {
        _smm = SmmState.Load(_config.SmmDirectory);
        var found = new List<(string Path, string? Name)>();
        try
        {
            string? steamRoot = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            steamRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
            foreach (var g in GameLocator.FindSteam(steamRoot)) found.Add((g.Path, $"Steam ({g.Path[..2].ToUpperInvariant()})"));
            // A dedicated server installed on this PC through Steam; it's listed under Server mode.
            foreach (var g in GameLocator.FindSteamServers(steamRoot)) found.Add((g.Path, $"Local dedicated server ({g.Path[..2].ToUpperInvariant()})"));
            var epic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
            foreach (var g in GameLocator.FindEpic(epic))
                found.Add((g.Path, $"Epic{(g.Label is { } l ? " " + l : "")} ({g.Path[..2].ToUpperInvariant()})"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log("Auto-detect: couldn't read the Steam or Epic records: " + ex.Message);
        }
        // SMM's own list (it can list one folder twice with different case; AddLocal skips duplicates).
        found.AddRange(_smm.Installations.Where(i => !i.Path.Contains("://") && Directory.Exists(i.Path)).Select(i => (i.Path, (string?)null)));

        int added = found.Count(f => AddLocal(f.Path, f.Name, quiet: true));
        Log(added == 0 ? "Auto-detect: no new installs found." : $"Auto-detect: added {added} install(s).");
        return added;
    }

    /// <summary>Asks whether the server is hosted or on this PC, then adds it and selects it.</summary>
    [RelayCommand]
    private void AddServerInstall()
    {
        switch (_dialogs.ChooseServerKind())
        {
            case ServerKind.Hosted: AddHostedServer(); break;
            case ServerKind.ThisPc: AddServerOnThisPc(); break;
        }
    }

    private void AddHostedServer()
    {
        var cfg = new InstallConfig { Name = "Server", Kind = InstallKind.Sftp, Path = "/" };
        if (!_dialogs.EditServer(cfg, TestServerDraftAsync, out var password)) return;
        if (password is not null) cfg.ProtectedPassword = SecretProtector.Protect(password);
        var item = new InstallItem(cfg);
        Installs.Add(item);
        SaveConfig();
        SelectedServer = item;
        UpdateEmptyState();
        Log($"Added server {cfg.Name} ({item.Location}).");
    }

    /// <summary>Adds Steam's dedicated server if it's installed and not listed yet; otherwise asks for the folder.</summary>
    private void AddServerOnThisPc()
    {
        string? steamRoot = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        IReadOnlyList<FoundGame> steam;
        try
        {
            steam = GameLocator.FindSteamServers(steamRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            steam = [];
        }
        var fresh = steam.Where(g => !Installs.Any(i => !i.IsRemote && SamePath(i.Config.Path, g.Path))).ToList();
        if (fresh.Count > 0 && _dialogs.Confirm("Dedicated server on this PC",
                $"Found Steam's dedicated server at\n{fresh[0].Path}\n\nAdd it? (Choose No to pick another folder.)"))
        {
            AddServerFolder(fresh[0].Path, $"Local dedicated server ({fresh[0].Path[..2].ToUpperInvariant()})");
            return;
        }
        var folder = _dialogs.PickFolder("Pick the dedicated server's folder (the one containing FactoryGame and FactoryServer.exe)");
        if (folder is not null) AddServerFolder(folder, null);
    }

    private void AddServerFolder(string folder, string? name)
    {
        try
        {
            if (GameInstall.Local("", folder).Detect().Target == ModTarget.Windows)
            {
                _dialogs.Error("Not a dedicated server",
                    "That folder holds the game, not a dedicated server. Add it under My game instead, or pick the server's folder (the one containing FactoryServer.exe).");
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _dialogs.Error("Not a server folder", ex.Message);
            return;
        }
        if (Installs.FirstOrDefault(i => !i.IsRemote && SamePath(i.Config.Path, folder)) is { } existing)
        {
            SelectedServer = existing;
            return;
        }
        if (AddLocal(folder, name)) SelectedServer = Installs[^1];
        UpdateEmptyState();
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// "Test connection" in the hosted-server dialog: connects with the typed settings (nothing is saved), checks the
    /// game folder, and if FactoryGame isn't there, looks up to two levels down for it.
    /// </summary>
    private Task<ServerTestResult> TestServerDraftAsync(InstallConfig draft, string? typedPassword) => Task.Run(() =>
    {
        string? accepted = null;
        try
        {
            using var opened = InstallFactory.Open(draft, p => typedPassword ?? SecretProtector.Unprotect(p),
                fingerprint => _dialogs.Confirm("New server key",
                    $"First connection to {draft.Host}.\n\nServer fingerprint:\n{fingerprint}\n\n" +
                    "Accept it? If you can, compare it with the one your host shows. It is saved with the server, and a different key later is refused."),
                fingerprint => accepted = fingerprint);
            InstallFactory.TestConnection(opened);
            try
            {
                var info = opened.Install.Detect();
                int mods = ModScanner.Scan(opened.Install.FileSystem).Count;
                Log($"Test connection to {draft.Host}: {info.Target}, {mods} mods.");
                return new ServerTestResult(true,
                    $"Connected. Found a {info.Target} server" + (info.Changelist > 0 ? $" (build {info.Changelist})" : "") + $" with {mods} mod folder{(mods == 1 ? "" : "s")}.",
                    null, accepted);
            }
            catch (InvalidOperationException ex)
            {
                var found = GameRootFinder.Find(opened.Install.FileSystem);
                if (found is { Length: > 0 })
                {
                    var suggested = "/" + string.Join('/', new[] { draft.Path.Trim('/'), found }.Where(s => s.Length > 0));
                    return new ServerTestResult(false, $"Connected, but FactoryGame isn't in {draft.Path}. It's in {suggested}.", suggested, accepted);
                }
                if (found == "")
                    return new ServerTestResult(false,
                        "Connected and found FactoryGame, but couldn't tell the server's platform (no Engine folder or server program visible). Set Platform (LinuxServer or WindowsServer, as your host's panel says).",
                        null, accepted);
                // Detect's message lists what the folder does contain, which shows where to look.
                return new ServerTestResult(false,
                    $"Connected, but no FactoryGame folder was found in {draft.Path} or three levels below it. {ex.Message} Check the Game folder in your host's file manager.",
                    null, accepted);
            }
        }
        catch (Exception ex)
        {
            return new ServerTestResult(false, "Couldn't connect: " + ex.Message, null, accepted);
        }
    });

    [RelayCommand]
    private void EditInstall(InstallItem? item)
    {
        item ??= SelectedInstallInList;
        if (item is null) return;
        if (!item.IsRemote)
        {
            _dialogs.Info("Local install", "Folders on this PC have no connection settings. A game's launch options are edited in the Launch options column of this list. To change the folder, remove it from the list and add it again.");
            return;
        }
        if (!_dialogs.EditServer(item.Config, TestServerDraftAsync, out var password)) return;
        if (password is not null) item.Config.ProtectedPassword = SecretProtector.Protect(password);
        item.Refresh();
        _scans.Remove(item); // another host or folder: read it again
        SaveConfig();
        RememberSelection(); // a new host or folder changes the server's key
    }

    [RelayCommand]
    private void RemoveInstall(InstallItem? item)
    {
        item ??= SelectedInstallInList;
        if (item is null) return;
        if (!_dialogs.Confirm("Remove from list", $"Remove '{item.Name}' from this list?\n\nNothing is deleted from the game folder or the server."))
            return;
        Installs.Remove(item);
        _connections.Forget(item);
        _scans.Remove(item);
        if (SelectedLocal == item) SelectedLocal = Installs.FirstOrDefault(i => !i.IsServer);
        if (SelectedServer == item) SelectedServer = Installs.FirstOrDefault(i => i.IsServer);
        if (_syncFor is { } p && (p.Server == item || p.Local == item))
        {
            _syncFor = null;
            SyncLines.Clear();
            SyncSummary = "";
        }
        SaveConfig();
    }

    [RelayCommand]
    private Task TestInstallAsync(InstallItem? item)
    {
        item ??= SelectedInstallInList;
        if (item is null) return Task.CompletedTask;
        return RunBusy($"Testing {item.Name}…", async () =>
        {
            var (info, mods) = await Task.Run(() =>
            {
                using var opened = Open(item);
                InstallFactory.TestConnection(opened);
                var i = opened.Install.Detect();
                return (i, ModScanner.Scan(opened.Install.FileSystem));
            });
            item.Status = $"OK: {info.Target}, build {(info.Changelist == 0 ? "unknown" : info.Changelist)}, {mods.Count} mods";
            Log($"{item.Name}: {item.Status} (" + string.Join(", ", mods.GroupBy(m => m.Owner).Select(g => $"{g.Key} {g.Count()}")) + ")");
        });
    }

    // ---- Settings → Mod sources ---------------------------------------------------------------------------

    /// <summary>The SMR checkbox in Settings; applied to <see cref="UseSmr"/> on Save.</summary>
    [ObservableProperty] private bool _useSmrDraft;

    /// <summary>
    /// Fills the Settings window's source, token and SMR fields from the saved settings. Also how Cancel (or closing the window) throws
    /// away unsaved edits, since the fields are bound straight to these properties.
    /// </summary>
    public void LoadSourcesIntoForm()
    {
        var s = _config.Sources;
        UsersText = string.Join(Environment.NewLine, s.Users);
        OrgsText = string.Join(Environment.NewLine, s.Orgs);
        ReposText = string.Join(Environment.NewLine, s.Repos);
        Topic = s.Topic ?? "";
        IncludeForks = s.IncludeForks;
        IncludeArchived = s.IncludeArchived;
        UseSmrDraft = UseSmr;
        VirusTotalEnabledDraft = _config.VirusTotalEnabled;
        VirusTotalUploadDraft = _config.VirusTotalUpload;
        LogLoginNamesDraft = _config.LogLoginNames;
        UpdateVirusTotalStatus();
    }

    /// <summary>Set when sources or the token changed; checked when Settings closes.</summary>
    private bool _sourcesChanged;

    /// <summary>
    /// Called after Settings closes: checks GitHub again if sources or the token changed, so the
    /// list reflects them without another click. Waits if something else is running.
    /// </summary>
    public void OnSettingsClosed(bool refresh = true)
    {
        OnPropertyChanged(nameof(HasSources));
        UpdateEmptyState();
        if (!_sourcesChanged) return;
        _sourcesChanged = false;
        if (!refresh || !HasSources) return;
        if (IsBusy) _refreshWhenIdle = true;
        else _ = RefreshAsync();
    }

    private static List<string> Lines(string text) =>
        text.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(SourceConfig.NormalizeEntry).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Saves the Settings window's source and SMR fields. Returns false (and says why) if they're invalid, so the window stays open.</summary>
    public bool TrySaveSources()
    {
        var repos = Lines(ReposText);
        var bad = repos.Where(r => r.Split('/').Length != 2).ToList();
        if (bad.Count > 0)
        {
            _dialogs.Error("Repos", "These are not in owner/repo form:\n" + string.Join("\n", bad));
            return false;
        }
        var updated = new SourceConfig
        {
            Users = Lines(UsersText).Select(u => u.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Orgs = Lines(OrgsText).Select(o => o.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Repos = repos,
            Topic = string.IsNullOrWhiteSpace(Topic) ? null : Topic.Trim(),
            IncludeForks = IncludeForks,
            IncludeArchived = IncludeArchived,
        };
        var old = _config.Sources;
        bool changed = !updated.Users.SequenceEqual(old.Users, StringComparer.OrdinalIgnoreCase) ||
                       !updated.Orgs.SequenceEqual(old.Orgs, StringComparer.OrdinalIgnoreCase) ||
                       !updated.Repos.SequenceEqual(old.Repos, StringComparer.OrdinalIgnoreCase) ||
                       updated.Topic != old.Topic || updated.IncludeForks != old.IncludeForks || updated.IncludeArchived != old.IncludeArchived;
        _config.Sources = updated;
        SaveConfig();
        if (changed)
        {
            _sourcesChanged = true;
            Log($"Sources saved: {updated.Users.Count} users, {updated.Orgs.Count} orgs, {updated.Repos.Count} repos.");
        }
        UseSmr = UseSmrDraft;
        if (_config.VirusTotalEnabled != VirusTotalEnabledDraft || _config.VirusTotalUpload != VirusTotalUploadDraft)
        {
            _config.VirusTotalEnabled = VirusTotalEnabledDraft;
            _config.VirusTotalUpload = VirusTotalUploadDraft;
            SaveConfig();
            Log(!VirusTotalEnabledDraft ? "VirusTotal checks off."
                : $"VirusTotal checks on{(VirusTotalUploadDraft ? ", uploading files it hasn't seen" : ", looking files up by their SHA-256 only")}.");
        }
        if (_config.LogLoginNames != LogLoginNamesDraft)
        {
            _config.LogLoginNames = LogLoginNamesDraft;
            Sdmm.Core.Diagnostics.FileLog.ShowLoginNames = LogLoginNamesDraft;
            SaveConfig();
            Log(LogLoginNamesDraft ? "Log files now show server login names." : "Log files hide server login names again.");
        }
        LoadSourcesIntoForm();
        return true;
    }

    private void UpdateCacheSize()
    {
        try
        {
            CacheSizeText = $"{CreateCache().GetSizeBytes() / 1048576.0:0.0} MB (keeps the newest {KeepBuildsPerAsset} builds of each mod file)";
            ImportedSizeText = $"{CreateImported().GetSizeBytes() / 1048576.0:0.0} MB";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CacheSizeText = "unknown: " + ex.Message;
        }
    }

    [ObservableProperty] private string _importedSizeText = "";

    /// <summary>
    /// Adds mod zips by hand (builds that aren't on GitHub, or your own Alpakit output). They're validated, copied
    /// into SDMM, listed with the GitHub builds, and offered for install into the selected game or server.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task InstallFromZipAsync()
    {
        var files = _dialogs.PickZips("Pick mod zips (Alpakit output, for example ModName-Windows.zip)");
        if (files is null || files.Count == 0) return Task.CompletedTask;
        return RunBusy("Importing zips…", async () =>
        {
            var store = CreateImported();
            var imported = new List<ModPackage>();
            var failed = new List<string>();
            foreach (var f in files)
            {
                try
                {
                    var pkg = await Task.Run(() => store.Import(f));
                    imported.Add(pkg);
                    Log($"Imported {Path.GetFileName(f)}: {pkg.ModReference} {pkg.Descriptor.EffectiveVersion} ({pkg.Target}).");
                }
                catch (Exception ex) when (ex is InvalidModPackageException or IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
                {
                    failed.Add($"• {Path.GetFileName(f)}: {ex.Message}");
                }
            }
            UpdateCacheSize();
            if (failed.Count > 0) _dialogs.Error("Some zips weren't imported", string.Join("\n", failed));
            await BuildRowsAsync(reuseScan: true);
            if (imported.Count == 0) return;

            // Offer to install the ones that fit the selected install's platform right away.
            var item = SelectedInstall;
            if (item is null) return;
            var target = await Task.Run(() => { using var o = Open(item); return o.Install.Detect().Target; });
            var fitting = imported.Where(p => p.Target == target).ToList();
            var other = imported.Where(p => p.Target != target).Select(p => $"{p.ModReference} ({p.Target})").ToList();
            var note = other.Count > 0 ? $"\n\nKept for later (not a {target} build): {string.Join(", ", other)}." : "";
            if (fitting.Count == 0)
            {
                _dialogs.Info("Zips imported", $"Imported. They're listed with the other builds of each mod.{note}");
                return;
            }
            var list = string.Join(", ", fitting.Select(p => $"{p.ModReference} {p.Descriptor.EffectiveVersion}"));
            if (!_dialogs.Confirm("Install imported zips", $"Install {list} into {(item.IsServer ? "the server " : "")}'{item.Name}' now?{note}\n\nOtherwise they stay listed, ready to install later."))
                return;
            var builds = AllMods().SelectMany(m => m.Builds)
                .Where(b => b.IsImported && fitting.Any(p => p.ModReference.Equals(b.ModReference, StringComparison.OrdinalIgnoreCase) && b.Version == p.Descriptor.EffectiveVersion))
                .ToList();
            if (await InstallBuildsAsync(item, builds)) await RefreshAfterChangeAsync(item);
        });
    }

    [RelayCommand]
    private void ClearImported()
    {
        var store = CreateImported();
        if (!_dialogs.Confirm("Delete imported zips", $"Delete every zip added with Install from zip, in\n{store.Root}?\n\nInstalled mods are not affected, but builds that only existed as imported zips can't be reinstalled afterwards."))
            return;
        try
        {
            store.Clear();
            Log("Imported zips deleted.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Error("Delete imported zips", ex.Message);
        }
        UpdateCacheSize();
        if (!IsBusy) _ = RebuildRowsAsync(reuseScan: true);
    }

    // ---- modpacks ---------------------------------------------------------------------------------------------
    //
    // A modpack is a named list of mods and versions, not files: applying it picks each mod's zip for the target
    // install's platform, and each mod's side (both, client only, server only) decides whether it goes on a game or a
    // server. SMR entries are only installed when SMR installs are available.

    /// <summary>Opens the Modpacks window (implemented by the main window).</summary>
    public event Action? ModpacksRequested;

    [RelayCommand]
    private void OpenModpacks() => ModpacksRequested?.Invoke();

    public IList<Sdmm.Core.Modpacks.Modpack> Modpacks => _config.Modpacks;

    /// <summary>Saves the modpacks; the Modpacks window calls this after edits, so the main window's picker follows.</summary>
    public void SaveModpacks()
    {
        // A deleted pack can't be followed any more.
        foreach (var i in Installs.Where(i => i.Config.ActiveModpack is { } n && !_config.Modpacks.Any(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))))
            i.Config.ActiveModpack = null;
        SaveConfig();
        OnPropertyChanged(nameof(ActiveModpackChoices));
        RefreshModpackState();
    }

    /// <summary>A modpack was renamed: games and servers following it keep following it.</summary>
    public void ModpackRenamed(string oldName, string newName)
    {
        foreach (var i in Installs.Where(i => string.Equals(i.Config.ActiveModpack, oldName, StringComparison.OrdinalIgnoreCase)))
            i.Config.ActiveModpack = newName;
    }

    // ---- the active modpack ---------------------------------------------------------------------------------------
    //
    // Like SMM's selected profile: each game or server can follow one modpack. Installs, updates and removals made in
    // SDMM update it; differences that came from elsewhere (SMM, the host, by hand) are pointed out with a choice to
    // update the pack or apply it, never changed silently.

    public const string NoModpack = "(none)";

    public IReadOnlyList<string> ActiveModpackChoices => [NoModpack, .. _config.Modpacks.Select(p => p.Name)];

    public Sdmm.Core.Modpacks.Modpack? ActivePackFor(InstallItem? item) =>
        item?.Config.ActiveModpack is { } n ? _config.Modpacks.FirstOrDefault(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) : null;

    /// <summary>The picker's value; picking a pack asks whether to apply it now or just follow it.</summary>
    public string ActiveModpackChoice
    {
        get => ActivePackFor(SelectedInstall)?.Name ?? NoModpack;
        set
        {
            if (value == ActiveModpackChoice) return;
            // After the binding has finished: the question is a modal dialog, and putting the picker back on Cancel
            // only works once the picker's own update is over.
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => _ = ChangeActiveModpackAsync(value));
        }
    }

    /// <summary>Mods SDMM changed per install, to bring into its active pack when the install is next listed.</summary>
    private readonly Dictionary<string, (HashSet<string> Mods, HashSet<string> Removed)> _modpackPending = [];

    private void NoteForModpack(InstallItem item, IEnumerable<string> mods, bool removed = false)
    {
        if (ActivePackFor(item) is null) return;
        lock (_modpackPending)
        {
            if (!_modpackPending.TryGetValue(item.Config.Key, out var p))
                _modpackPending[item.Config.Key] = p = (new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
            foreach (var m in mods)
            {
                p.Mods.Add(m);
                if (removed) p.Removed.Add(m);
            }
        }
    }

    private void SetActiveModpack(InstallItem item, Sdmm.Core.Modpacks.Modpack? pack)
    {
        item.Config.ActiveModpack = pack?.Name;
        lock (_modpackPending) _modpackPending.Remove(item.Config.Key);
        SaveConfig();
        if (item == SelectedInstall) RefreshModpackState();
    }

    private async Task ChangeActiveModpackAsync(string choice)
    {
        var item = SelectedInstall;
        var pack = _config.Modpacks.FirstOrDefault(p => p.Name == choice);
        if (item is null || IsBusy)
        {
            RevertModpackChoice();
            return;
        }
        if (pack is null)
        {
            SetActiveModpack(item, null);
            Log($"{item.Name} no longer follows a modpack.");
            return;
        }
        var pick = _dialogs.Choose($"Use '{pack.Name}' for '{item.Name}'",
            $"'{item.Name}' will follow the modpack '{pack.Name}': mods you install, update or remove here in {Product.Short} update the modpack too.",
            [
                ("Apply it now", "Install, update and remove mods so this game or server matches the modpack. Shows every change first."),
                ("Just follow it", "Leave the mods as they are. Any differences are pointed out, with a choice to update the modpack or apply it."),
            ]);
        if (pick is null)
        {
            RevertModpackChoice();
            return;
        }
        if (pick == 1)
        {
            SetActiveModpack(item, pack);
            Log($"{item.Name} now follows the modpack '{pack.Name}'.");
            return;
        }
        // Applying makes it the active pack when it goes through; if it's cancelled, nothing changes.
        await ApplyModpackAsync(pack, removeOthers: true);
        RevertModpackChoice();
    }

    /// <summary>Puts the picker back to the actual active pack (after a cancel), once the current change has finished.</summary>
    private void RevertModpackChoice() =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(ActiveModpackChoice)));

    [ObservableProperty] private string _modpackMismatchText = "";
    [ObservableProperty] private string _modpackMismatchDetail = "";
    private string? _hiddenMismatch;

    private void RefreshModpackState()
    {
        if (CurrentScan is { } s) UpdateModpackState(s.Item, s.Read.Mods);
        else
        {
            ModpackMismatchText = ModpackMismatchDetail = "";
            OnPropertyChanged(nameof(ActiveModpackChoice));
        }
    }

    /// <summary>Brings SDMM's own changes into the active pack, then compares the pack with what's installed.</summary>
    private void UpdateModpackState(InstallItem item, IReadOnlyList<InstalledMod> installed)
    {
        OnPropertyChanged(nameof(ActiveModpackChoice));
        var pack = ActivePackFor(item);
        if (pack is null)
        {
            ModpackMismatchText = ModpackMismatchDetail = "";
            return;
        }
        (HashSet<string> Mods, HashSet<string> Removed) pending;
        bool has;
        lock (_modpackPending) has = _modpackPending.Remove(item.Config.Key, out pending);
        if (has && Sdmm.Core.Modpacks.ModpackIO.Follow(pack, installed, item.IsServer, SmrSourcePrefix, pending.Mods, pending.Removed, DateTimeOffset.UtcNow))
        {
            Log($"Modpack '{pack.Name}' updated with the changes made to {item.Name}.");
            SaveConfig();
        }
        var (missing, extra) = Sdmm.Core.Modpacks.ModpackIO.Compare(pack, installed, item.IsServer);
        var signature = $"{item.Config.Key}|{pack.Name}|{string.Join(",", missing)}|{string.Join(",", extra)}";
        if (missing.Count + extra.Count == 0 || signature == _hiddenMismatch)
        {
            ModpackMismatchText = ModpackMismatchDetail = "";
            return;
        }
        static string Some(IReadOnlyList<string> mods) => string.Join(", ", mods.Take(4)) + (mods.Count > 4 ? $" and {mods.Count - 4} more" : "");
        var parts = new List<string>();
        if (missing.Count > 0) parts.Add($"{missing.Count} from the modpack aren't installed here or are another version ({Some(missing)})");
        if (extra.Count > 0) parts.Add($"{extra.Count} installed here aren't in it ({Some(extra)})");
        ModpackMismatchText = $"'{item.Name}' doesn't match its modpack '{pack.Name}': {string.Join("; ", parts)}.";
        ModpackMismatchDetail = (missing.Count > 0 ? "Not installed or another version:\n" + string.Join("\n", missing.Select(m => "• " + m)) : "") +
                                (missing.Count > 0 && extra.Count > 0 ? "\n\n" : "") +
                                (extra.Count > 0 ? "Installed but not in the modpack:\n" + string.Join("\n", extra.Select(m => "• " + m)) : "");
        _currentMismatch = signature;
    }

    private string? _currentMismatch;

    /// <summary>Makes the active pack match what's installed here (keeps sides you picked, and mods for the other side).</summary>
    [RelayCommand]
    private void UpdateActiveModpack()
    {
        var item = SelectedInstall;
        if (ActivePackFor(item) is not { } pack || CurrentScan is not { } s || s.Item != item) return;
        if (Sdmm.Core.Modpacks.ModpackIO.Follow(pack, s.Read.Mods, item!.IsServer, SmrSourcePrefix, null, null, DateTimeOffset.UtcNow))
        {
            Log($"Modpack '{pack.Name}' updated to match {item.Name}.");
            SaveConfig();
        }
        UpdateModpackState(item, s.Read.Mods);
    }

    /// <summary>Applies the active pack here (shows every change first).</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task ApplyActiveModpackAsync() =>
        ActivePackFor(SelectedInstall) is { } pack ? ApplyModpackAsync(pack, removeOthers: true) : Task.CompletedTask;

    /// <summary>Hides the banner until the differences change.</summary>
    [RelayCommand]
    private void HideModpackMismatch()
    {
        _hiddenMismatch = _currentMismatch;
        ModpackMismatchText = ModpackMismatchDetail = "";
    }

    /// <summary>Captures the selected install as a modpack (every readable mod, with its version and side).</summary>
    public async Task<Sdmm.Core.Modpacks.Modpack?> CaptureModpackAsync(string name)
    {
        var item = SelectedInstall;
        if (item is null) return null;
        var installed = await Task.Run(() => { using var o = Open(item); return ModScanner.Scan(o.Install.FileSystem); });
        return Sdmm.Core.Modpacks.ModpackIO.FromInstall(name, installed, item.IsServer, SmrSourcePrefix, DateTimeOffset.UtcNow);
    }

    /// <summary>The selected install's platform and game build, for exported files' "exported from" note.</summary>
    public Task<(ModTarget Target, long Changelist)?> GetExportOriginAsync() => GetSelectedTargetAsync();

    /// <summary>Whether the sources cover a repo: listed itself, or its owner is a user or organization being scanned.</summary>
    public bool RepoInSources(string repo) => _config.Sources.Covers(repo);

    /// <summary>Repos a modpack's GitHub mods come from that the sources don't cover.</summary>
    public IReadOnlyList<string> ReposMissingFromSources(IEnumerable<Sdmm.Core.Modpacks.ModpackMod> mods) =>
        mods.Where(m => m.Source == Sdmm.Core.Modpacks.ModpackSource.GitHub && m.Repo is { Length: > 0 })
            .Select(m => m.Repo!).Distinct(StringComparer.OrdinalIgnoreCase).Where(r => !RepoInSources(r)).ToList();

    /// <summary>
    /// Asks whether to add repos a modpack needs to the sources (and adds them). Returns null when cancelled, true when
    /// added, false when the user went on without them.
    /// </summary>
    public bool? OfferToAddSources(IReadOnlyList<string> repos, string continueLabel, string continueDetail)
    {
        if (repos.Count == 0) return false;
        var pick = _dialogs.Choose("Repos that aren't in your sources",
            $"This modpack has mods from GitHub {(repos.Count == 1 ? "a repo that isn't" : "repos that aren't")} in your mod sources:\n\n" +
            string.Join("\n", repos.Select(r => "• " + r)) +
            $"\n\n{Product.Short} can only install those mods after adding them. A private repo also needs a GitHub token that can see it (Settings → Mod sources).",
            [
                ("Add to my sources", "Adds them under Settings → Mod sources, so their releases are read like your other sources."),
                (continueLabel, continueDetail),
            ]);
        if (pick is null) return null;
        if (pick != 0) return false;
        foreach (var r in repos.Where(r => !_config.Sources.Repos.Contains(r, StringComparer.OrdinalIgnoreCase))) _config.Sources.Repos.Add(r);
        SaveConfig();
        ReposText = string.Join(Environment.NewLine, _config.Sources.Repos);
        OnPropertyChanged(nameof(HasSources));
        Log($"Added to your sources: {string.Join(", ", repos)}.");
        return true;
    }

    /// <summary>
    /// Before applying: makes sure the GitHub repos the pack's mods come from have been read. Repos outside the sources
    /// can be added; repos in the sources that this session hasn't read yet (or just added) are read now. False when
    /// the user cancelled.
    /// </summary>
    private async Task<bool> EnsurePackSourcesAsync(IReadOnlyList<Sdmm.Core.Modpacks.ModpackMod> mods)
    {
        var repos = mods.Where(m => m.Source == Sdmm.Core.Modpacks.ModpackSource.GitHub && m.Repo is { Length: > 0 })
            .Select(m => m.Repo!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var unread = repos.Where(r => _discovery?.ScannedRepos.Contains(r, StringComparer.OrdinalIgnoreCase) != true).ToList();
        if (unread.Count == 0) return true;
        if (OfferToAddSources(ReposMissingFromSources(mods), "Apply without them",
                "Those mods are left out and listed; the rest of the modpack is applied.") is null)
            return false;
        if (unread.Any(RepoInSources))
        {
            Status = "Checking GitHub…";
            await RefreshFromGitHubForSync();
            await BuildRowsAsync(reuseScan: true);   // the list shows the new repos' mods (no re-read of the install)
        }
        return true;
    }

    private readonly Dictionary<string, GameBranch> _branches = [];

    /// <summary>The install's game branch (from Steam's or Epic's records), cached; unknown for hosted servers.</summary>
    public GameBranch BranchOf(InstallItem? item)
    {
        if (item is null || item.IsRemote) return GameBranch.Unknown;
        if (_branches.TryGetValue(item.Config.Key, out var b)) return b;
        IReadOnlyList<FoundGame> epic = [];
        try
        {
            epic = GameLocator.FindEpic(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
        return _branches[item.Config.Key] = GameBranchDetector.Detect(item.Config.Path, epic);
    }

    /// <summary>
    /// SMR's listing for these mods, from what's already been looked up plus one request for the rest. Empty when SMR
    /// listings are turned off; lookup failures are logged and leave those mods out.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, Sdmm.Core.Smr.SmrMod>> GetSmrInfoAsync(IEnumerable<string> refs)
    {
        if (!UseSmr) return new Dictionary<string, Sdmm.Core.Smr.SmrMod>();
        var all = refs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var ask = all.Where(r => !_smrLookedUp.Contains(r)).ToList();
        if (ask.Count > 0)
        {
            try
            {
                using var smr = new Sdmm.Core.Smr.SmrClient();
                var found = await smr.GetModsAsync(ask);
                foreach (var r in ask) _smrLookedUp.Add(r);
                foreach (var (r, mod) in found) _smrMods[r] = mod;
            }
            catch (Sdmm.Core.Smr.SmrException ex)
            {
                Log("SMR lookup skipped: " + ex.Message);
            }
        }
        return all.Where(_smrMods.ContainsKey).ToDictionary(r => r, r => _smrMods[r], StringComparer.OrdinalIgnoreCase);
    }

    public Task ApplyModpackAsync(Sdmm.Core.Modpacks.Modpack pack, bool removeOthers) =>
        RunBusy($"Applying modpack '{pack.Name}'…", () => ApplyModpackCoreAsync(pack, removeOthers));

    /// <summary>
    /// Applies a modpack to the selected install. Before planning it makes sure the pack's GitHub repos have been read
    /// (offering to add ones that aren't in the sources), and when newer versions exist than the pack saved, asks once
    /// whether to keep the saved versions or update. Mods that still can't be found are left out and listed, rather
    /// than stopping the whole pack.
    /// </summary>
    private async Task ApplyModpackCoreAsync(Sdmm.Core.Modpacks.Modpack pack, bool removeOthers)
    {
        var item = SelectedInstall ?? throw new InvalidOperationException("Pick a game or server first.");
        var (info, installed) = await Task.Run(() =>
        {
            using var o = Open(item);
            return (o.Install.Detect(), ModScanner.Scan(o.Install.FileSystem));
        });
        var wantedHere = pack.Mods.Where(m => m.Enabled && m.AppliesTo(item.IsServer)).ToList();
        if (!await EnsurePackSourcesAsync(wantedHere)) return;

        var all = AllMods().ToDictionary(m => m.ModReference, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<ModBuild> Candidates(Sdmm.Core.Modpacks.ModpackMod m) =>
            Sdmm.Core.Modpacks.ModpackVersions.Candidates(all.TryGetValue(m.ModReference, out var dm) ? dm : null, m, info.Target);

        // Newer versions than the pack saved: GitHub builds and imported zips (following the pre-release setting).
        var newer = wantedHere.Where(m => m.Source != Sdmm.Core.Modpacks.ModpackSource.Smr)
            .Select(m => Sdmm.Core.Modpacks.ModpackVersions.Newer(Candidates(m), m, IncludePrereleases))
            .OfType<Sdmm.Core.Modpacks.ModpackNewerVersion>().ToList();
        var targets = new Dictionary<string, Sdmm.Core.Versioning.SemVersion>(StringComparer.OrdinalIgnoreCase);
        if (newer.Count > 0)
        {
            var lines = string.Join("\n", newer.OrderBy(n => n.ModReference, StringComparer.OrdinalIgnoreCase)
                .Select(n => $"• {n.ModReference}: saved {n.Saved}, newest {n.Newest}"));
            var pick = _dialogs.Choose("Newer versions available",
                $"'{pack.Name}' saved {(newer.Count == 1 ? "an older version of 1 mod" : $"older versions of {newer.Count} mods")} than {(newer.Count == 1 ? "is" : "are")} available now:\n\n{lines}",
                [
                    ("Update to the newest", "Install the newer versions. The modpack is updated to them too."),
                    ("Keep the saved versions", "Install the versions the modpack saved."),
                ]);
            if (pick is null) return;
            if (pick == 0) foreach (var n in newer) targets[n.ModReference] = n.Newest;
        }

        var changes = Sdmm.Core.Modpacks.ModpackPlanner.Plan(pack, installed, item.IsServer, removeOthers, targets);
        var skipped = changes.Skipped.Select(x => $"{x.Mod} ({x.Why})").ToList();
        // After choosing to update: the pack saves the newer versions of the mods that are now at them.
        void SaveNewerVersions(IEnumerable<string> nowAtTarget)
        {
            var saved = Sdmm.Core.Modpacks.ModpackVersions.SaveNewerVersions(pack, targets, nowAtTarget);
            if (saved.Count == 0) return;
            SaveConfig();
            Log($"Modpack '{pack.Name}' now saves the newer versions of {string.Join(", ", saved)}.");
        }
        var notFound = new List<string>();

        // Dev builds and imported zips, from the sources and imported zips SDMM knows. One that can't be found is left
        // out (and listed), so the rest of the pack can still be applied.
        var builds = new List<ModBuild>();
        foreach (var m in changes.Install.Where(m => m.Source != Sdmm.Core.Modpacks.ModpackSource.Smr))
        {
            var version = targets.TryGetValue(m.ModReference, out var t) ? t : Sdmm.Core.Modpacks.ModpackVersions.Saved(m);
            var build = Sdmm.Core.Modpacks.ModpackVersions.Pick(Candidates(m), m, version, IncludePrereleases);
            if (build is not null) builds.Add(build);
            else notFound.Add(Sdmm.Core.Modpacks.ModpackVersions.NotFoundReason(m, info.Target, _discovery?.ScannedRepos ?? [], _config.Sources));
        }

        // Mods from SMR are SMM's to install.
        skipped.AddRange(changes.Install.Where(m => m.Source == Sdmm.Core.Modpacks.ModpackSource.Smr)
            .Select(m => $"{m.ModReference} (comes from SMR; install it with SMM)"));
        var remove = changes.Remove;

        if (builds.Count + remove.Count == 0)
        {
            SaveNewerVersions(changes.Unchanged);
            _dialogs.Info("Apply modpack", (notFound.Count > 0
                              ? $"Nothing else to change on '{item.Name}'. These mods from '{pack.Name}' can't be installed:\n\n{string.Join("\n", notFound.Select(n => "• " + n))}"
                              : $"'{item.Name}' already matches '{pack.Name}'.") +
                          (skipped.Count > 0 ? $"\n\nSkipped: {string.Join(", ", skipped)}" : ""));
            return;
        }

        // One confirmation for everything.
        string Current(string modRef) => installed.FirstOrDefault(i => i.ModReference.Equals(modRef, StringComparison.OrdinalIgnoreCase))?.Descriptor?.EffectiveVersion is { } v ? $" (replaces {v})" : "";
        var text = new System.Text.StringBuilder($"Apply '{pack.Name}' to '{item.Name}' ({info.Target})?\n");
        foreach (var b in builds) text.Append($"\n• {b.ModReference} {b.Tag} from {(b.IsImported ? "an imported zip" : b.RepoFullName)}{Current(b.ModReference)}");
        if (remove.Count > 0) text.Append($"\n\nRemove (not in the modpack): {string.Join(", ", remove)}");
        if (DependentsWarning(installed, remove) is { } depWarning) text.Append("\n\n" + depWarning);
        if (notFound.Count > 0)
            text.Append($"\n\nCan't be installed, left out:\n{string.Join("\n", notFound.Select(n => "• " + n))}\nMods that need them won't load until they're installed.");
        if (skipped.Count > 0) text.Append($"\n\nSkipped: {string.Join(", ", skipped)}");
        if (changes.KeptForeign.Count > 0) text.Append($"\n\nLeft alone (not in the modpack, but installed by SMM, the host or by hand): {string.Join(", ", changes.KeptForeign)}");
        if (DiskSpaceWarning(item, builds.Sum(b => b.Assets[info.Target].Size)) is { } space)
            text.Append("\n\n" + space);
        if (item.IsServer) text.Append("\n\n" + ServerNote(item));
        if (!_dialogs.Confirm("Apply modpack", text.ToString())) return;

        // Check the server can be changed, download and run the VirusTotal check first, so stopping at any of them (a
        // locked server, a failed download, a warning) changes nothing.
        using (var probe = await Task.Run(() => Open(item)))
            if (!await Task.Run(() => EnsureServerWritable(item, probe.Install))) return;
        var cache = CreateCache();
        var installRequests = await DownloadBuildsAsync(builds, info.Target, cache);
        if (!await VirusTotalGateAsync(installRequests)) return;

        using var opened = await Task.Run(() => Open(item));
        _smm = SmmState.Load(_config.SmmDirectory);
        // Installs, then removals.
        if (installRequests.Count > 0 && !await InstallRequestsAsync(item, opened, installRequests, cache, installed, virusTotalChecked: true)) return;
        if (remove.Count > 0)
        {
            await Task.Run(() =>
            {
                var installer = new Installer(Log);
                foreach (var r in remove) { installer.Uninstall(opened.Install, r); MarkChanged([r]); }
            });
            NoteServerChanged(item);
        }
        Log($"Applied modpack '{pack.Name}' to {item.Name}: {installRequests.Count} installed or changed, {remove.Count} removed, {skipped.Count + notFound.Count} skipped.");
        SetActiveModpack(item, pack);
        // Updated to newer versions: the pack keeps them, as it would for any update made while it's followed.
        SaveNewerVersions(changes.Unchanged.Concat(installRequests.Select(r => r.Package.ModReference)));
        await RefreshAfterChangeAsync(item);
        await LoadSmrAsync(refreshAll: false);
    }

    /// <summary>Downloads (or reuses from the cache) GitHub builds and imported zips for a platform.</summary>
    private async Task<List<InstallRequest>> DownloadBuildsAsync(IReadOnlyList<ModBuild> builds, ModTarget target, PackageCache cache)
    {
        var requests = new List<InstallRequest>();
        if (builds.Count == 0) return requests;
        using var gh = CreateGitHub();
        foreach (var b in builds)
        {
            var asset = b.Assets[target];
            if (b.LocalZips?.TryGetValue(target, out var localZip) == true)
            {
                requests.Add(new InstallRequest(await Task.Run(() => ModPackage.Open(localZip)), new PackageSource(null, b.Tag, asset.Name)));
                continue;
            }
            Status = $"Downloading {b.ModReference} {b.Tag}…";
            Log($"{b.ModReference}: getting {asset.Name} ({asset.Size / 1048576.0:0.0} MB) from {b.RepoFullName} {b.Tag}");
            requests.Add(new InstallRequest(await cache.GetAsync(gh, b, target), new PackageSource(b.RepoFullName, b.Tag, asset.Name)));
        }
        return requests;
    }

    /// <summary>
    /// A warning when a local install's drive (or the download cache's) has less room than the downloads need, with
    /// margin for extracting them. Null when there's room, or for remote installs (their space can't be checked).
    /// </summary>
    private string? DiskSpaceWarning(InstallItem item, long downloadBytes) =>
        InstallChecks.DiskSpaceWarning([item.IsRemote ? null : item.Config.Path, CachePath], downloadBytes);

    // ---- SMR and updates ----------------------------------------------------------------------------------------

    /// <summary>Marker SourceRepo prefix for mods installed from SMR ("ficsit.app/AutoTrains").</summary>
    public const string SmrSourcePrefix = ServerSync.SmrSourcePrefix;

    /// <summary>The selected install's platform and game build, for showing which SMR versions fit.</summary>
    public async Task<(ModTarget Target, long Changelist)?> GetSelectedTargetAsync()
    {
        var item = SelectedInstall;
        if (item is null) return null;
        try
        {
            var info = await Task.Run(() => { using var o = Open(item); return o.Install.Detect(); });
            return (info.Target, info.Changelist);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Dev builds with a newer build in your sources (GitHub releases or imported zips).</summary>
    private List<ModRow> DevUpdates() => Mods.Where(r => r is { State: ModState.UpdateAvailable, IsFromSmr: false } && r.Latest is not null).ToList();

    /// <summary>How many listed mods have an update; the Update all button shows it and is only clickable above 0.</summary>
    public int UpdateCount => DevUpdates().Count;

    public string UpdateAllText => UpdateCount == 0 ? "Up to date" : $"Update all ({UpdateCount})";

    private void RefreshUpdateCount()
    {
        OnPropertyChanged(nameof(UpdateCount));
        OnPropertyChanged(nameof(UpdateAllText));
        UpdateAllCommand.NotifyCanExecuteChanged();
    }

    private bool CanUpdateAll() => !IsBusy && SelectedInstall is not null && UpdateCount > 0;

    /// <summary>Updates every listed dev build that has a newer build in your sources, after showing what will change.</summary>
    [RelayCommand(CanExecute = nameof(CanUpdateAll))]
    private Task UpdateAllAsync() => RunBusy("Updating mods…", async () =>
    {
        EnsureRowsMatchSelection();
        var item = SelectedInstall!;
        var dev = DevUpdates();
        if (dev.Count > 0)
        {
            var list = string.Join("\n", dev.Select(r => $"• {r.ModReference}: {r.Installed?.Descriptor?.EffectiveVersion} → {r.Latest!.Build.Tag}"));
            if (_dialogs.Confirm("Update all", $"Update these dev builds in '{item.Name}'?\n\n{list}") && await InstallBuildsAsync(item, dev.Select(r => r.Latest!.Build).ToList()))
                await RefreshAfterChangeAsync(item);
        }
    });

    [RelayCommand]
    private void ClearCache()
    {
        if (!_dialogs.Confirm("Clear download cache",
                $"Delete all downloaded builds in\n{Path.Combine(CachePath, "packages")}?\n\nInstalled mods are not affected; builds are downloaded again when needed."))
            return;
        try
        {
            CreateCache().Clear();
            Log("Download cache cleared.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Error("Clear download cache", ex.Message);
        }
        UpdateCacheSize();
    }

    /// <summary>
    /// The startup token prompt shows while no token is saved, until the user picks "Don't ask again".
    /// "Ask me later" (or closing the window) shows it again next launch.
    /// </summary>
    public bool ShouldShowWelcome => !_config.TokenPromptDismissed && SecretProtector.Unprotect(_config.ProtectedReadToken) is null;

    public void DismissTokenPrompt()
    {
        _config.TokenPromptDismissed = true;
        SaveConfig();
        Log("Token prompt turned off. Add a token any time under Settings → GitHub token.");
    }

    public void SetToken(string token)
    {
        token = token.Trim();
        _config.ProtectedReadToken = token.Length == 0 ? null : SecretProtector.Protect(token);
        SaveConfig();
        _sourcesChanged = true; // a token can reveal private repos and lifts the request limit, so check again
        UpdateTokenStatus();
        Log(token.Length == 0 ? "GitHub token removed." : "GitHub token saved (encrypted for your Windows account).");
    }

    // ---- VirusTotal (Settings → Security; off by default) ----------------------------------------------------------

    /// <summary>The Security tab's checkboxes; applied on Save, like the sources.</summary>
    [ObservableProperty] private bool _virusTotalEnabledDraft;
    [ObservableProperty] private bool _virusTotalUploadDraft;

    /// <summary>Settings → Security: write server login names in the log files (off by default).</summary>
    [ObservableProperty] private bool _logLoginNamesDraft;
    [ObservableProperty] private bool _hasVirusTotalKey;
    [ObservableProperty] private string _virusTotalKeyStatus = "";

    private string? VirusTotalKey => SecretProtector.Unprotect(_config.ProtectedVirusTotalKey);
    private Sdmm.Core.Security.VirusTotalClient? _vtClient;
    private string? _vtClientKey;

    public void SetVirusTotalKey(string key)
    {
        key = key.Trim();
        _config.ProtectedVirusTotalKey = key.Length == 0 ? null : SecretProtector.Protect(key);
        SaveConfig();
        UpdateVirusTotalStatus();
        Log(key.Length == 0 ? "VirusTotal API key removed." : "VirusTotal API key saved (encrypted for your Windows account).");
    }

    private void UpdateVirusTotalStatus()
    {
        HasVirusTotalKey = VirusTotalKey is not null;
        VirusTotalKeyStatus = HasVirusTotalKey ? "Key saved." : "No key saved: nothing is checked until you add one.";
    }

    /// <summary>
    /// Before installing: checks each mod file with VirusTotal the first time it's installed (when switched on and a
    /// key is saved). A flagged file asks before going ahead; everything else only shows in the activity log, so the
    /// check never gets in the way. VirusTotal being unreachable doesn't block installing (the log says what wasn't
    /// checked). Returns false if the user stopped the install.
    /// </summary>
    private async Task<bool> VirusTotalGateAsync(IReadOnlyList<InstallRequest> requests)
    {
        if (!_config.VirusTotalEnabled || VirusTotalKey is not { } key) return true;
        var toCheck = requests;
        if (toCheck.Count == 0) return true;
        var files = toCheck.Select(r => new Sdmm.Core.Security.VtFile($"{r.Package.ModReference} {r.Package.Descriptor.EffectiveVersion}", r.Package.ZipPath, r.Package.Sha256)).ToList();
        // One client for the session, so the free key's 4-a-minute spacing holds across installs done one after another.
        if (_vtClient is null || _vtClientKey != key)
        {
            _vtClient?.Dispose();
            _vtClient = new Sdmm.Core.Security.VirusTotalClient(key);
            _vtClientKey = key;
        }
        var check = new Sdmm.Core.Security.VirusTotalCheck(_vtClient, Path.Combine(CachePath, "virustotal-checked.json"));
        var before = Status;
        var results = await check.CheckAsync(files, _config.VirusTotalUpload, new Progress<string>(s => Status = s));
        Status = before;
        foreach (var r in results.Where(r => r.Outcome != Sdmm.Core.Security.VtOutcome.AlreadyChecked))
            Log(r.Outcome switch
            {
                Sdmm.Core.Security.VtOutcome.Clean => $"VirusTotal: {r.File.Name} is clean ({r.Stats}).",
                Sdmm.Core.Security.VtOutcome.Flagged => $"VirusTotal: {r.File.Name} is flagged ({r.Stats}). {r.ReportUrl}",
                _ => $"VirusTotal: {r.File.Name} not checked: {r.Note}.",
            });
        var flagged = results.Where(r => r.Outcome == Sdmm.Core.Security.VtOutcome.Flagged).ToList();
        if (flagged.Count == 0) return true;
        var text = "VirusTotal flags " + (flagged.Count == 1 ? "this file" : "these files") + ":\n\n" +
                   string.Join("\n", flagged.Select(r => $"• {r.File.Name}: {r.Stats}\n  {r.ReportUrl}")) +
                   "\n\nA few detections on a new mod are often false alarms (unusual code, no reputation yet), but many usually aren't. " +
                   "Open the report to see which engines flag it and why.\n\nInstall anyway?";
        if (!_dialogs.Confirm("VirusTotal warning", text))
        {
            Log("Install stopped after VirusTotal's warning.");
            return false;
        }
        check.MarkAccepted(flagged.Select(r => r.File.Sha256));
        Log("Installing despite VirusTotal's warning (it won't be raised again for the same file).");
        return true;
    }

    /// <summary>True when a readable token is saved; shows "Remove saved token" only then.</summary>
    [ObservableProperty] private bool _hasToken;

    private void UpdateTokenStatus()
    {
        HasToken = SecretProtector.Unprotect(_config.ProtectedReadToken) is not null;
        TokenStatus = HasToken
            ? "Token saved: private repos it can read are included, 5,000 requests per hour."
            : "No token: public repos only, 60 GitHub requests per hour.";
    }
}
