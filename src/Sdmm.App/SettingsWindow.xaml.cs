using Sdmm.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Sdmm.App.ViewModels;
using Sdmm.Core.Config;

namespace Sdmm.App;

/// <summary>The tabs of the Settings window.</summary>
public enum SettingsPage { Games, Sources, Token, Smr, Security, Storage, Updates }

/// <summary>
/// One window for every setting, with tabs down the side. Games &amp; servers, storage and update settings take effect
/// as they're changed (they always did); sources, the token and the SMR toggle are drafts saved with Save.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Dictionary<RadioButton, (SettingsPage Page, FrameworkElement Content)> _tabs;
    private bool _saved;

    /// <summary>The tab last looked at, so reopening Settings from the sidebar lands there again (this session only).</summary>
    private static SettingsPage _lastPage = SettingsPage.Games;

    /// <param name="page">The tab to open on; null for the one used last.</param>
    /// <param name="expandTokenHelp">Open the token tab with its steps expanded and the box focused (used by the welcome).</param>
    public SettingsWindow(MainViewModel vm, SettingsPage? page = null, bool expandTokenHelp = false)
    {
        InitializeComponent();
        DarkTitleBar.Enable(this);
        _vm = vm;
        _tabs = new()
        {
            [GamesTab] = (SettingsPage.Games, GamesPage),
            [SourcesTab] = (SettingsPage.Sources, SourcesPage),
            [TokenTab] = (SettingsPage.Token, TokenPage),
            [SmrTab] = (SettingsPage.Smr, SmrPage),
            [SecurityTab] = (SettingsPage.Security, SecurityPage),
            [StorageTab] = (SettingsPage.Storage, StoragePage),
            [UpdatesTab] = (SettingsPage.Updates, UpdatesPage),
        };
        if (expandTokenHelp) page = SettingsPage.Token;
        var start = page ?? _lastPage;
        _tabs.First(t => t.Value.Page == start).Key.IsChecked = true;
        ShowPage(start);

        if (expandTokenHelp)
        {
            TokenHelp.IsExpanded = true;
            Loaded += (_, _) =>
            {
                // Down to the status line, so the box and the lines under it are all on screen.
                TokenStatusText.BringIntoView();
                TokenBox.Focus();
            };
        }

        // Launch options save when their box loses focus, which Enter (Save), Esc (Cancel) and the X skip; commit it here.
        // They apply right away like the rest of Games & servers, so this happens whether or not Save was clicked.
        Closing += (_, _) =>
        {
            if (Keyboard.FocusedElement is TextBox box) box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        };
        Closed += (_, _) =>
        {
            // Cancel, Esc or the X: throw away unsaved edits (the fields are bound straight to the view model).
            if (!_saved) _vm.LoadSourcesIntoForm();
        };
        // Fields show the saved settings, not edits left over from a window that was cancelled some other way.
        _vm.LoadSourcesIntoForm();
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        // Checked fires during InitializeComponent for the XAML default, before _tabs exists.
        if (_tabs is null || sender is not RadioButton rb || !_tabs.TryGetValue(rb, out var tab)) return;
        ShowPage(tab.Page);
    }

    private void ShowPage(SettingsPage page)
    {
        foreach (var (_, (p, content)) in _tabs)
            content.Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;
        _lastPage = page;
    }

    /// <summary>Saves the sources, the SMR setting and a pasted token, then closes. Invalid sources keep it open on that tab.</summary>
    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!_vm.TrySaveSources())
        {
            SourcesTab.IsChecked = true;
            return;
        }
        if (TokenBox.Password.Trim().Length > 0) _vm.SetToken(TokenBox.Password);
        TokenBox.Clear();
        if (VtKeyBox.Password.Trim().Length > 0) _vm.SetVirusTotalKey(VtKeyBox.Password);
        VtKeyBox.Clear();
        _saved = true;
        Close();
    }

    /// <summary>Hides the placeholder once something is typed, and points at Save (the token has no button of its own).</summary>
    private void OnTokenChanged(object sender, RoutedEventArgs e)
    {
        bool typed = TokenBox.Password.Length > 0;
        TokenPlaceholder.Visibility = typed ? Visibility.Collapsed : Visibility.Visible;
        TokenSaveHint.Visibility = typed ? Visibility.Visible : Visibility.Collapsed;
        // After layout, so the newly shown hint has a position to scroll to.
        if (typed) Dispatcher.BeginInvoke(() => TokenStatusText.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnVtKeyChanged(object sender, RoutedEventArgs e) =>
        VtKeyPlaceholder.Visibility = VtKeyBox.Password.Length > 0 ? Visibility.Collapsed : Visibility.Visible;

    private void OnClearVtKey(object sender, RoutedEventArgs e)
    {
        VtKeyBox.Clear();
        _vm.SetVirusTotalKey("");
    }

    private void OnOpenVirusTotal(object sender, RoutedEventArgs e)
    {
        Sdmm.Core.Diagnostics.FileLog.Write("process", "opening virustotal.com in the browser");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://www.virustotal.com/") { UseShellExecute = true });
    }

    private void OnClearToken(object sender, RoutedEventArgs e)
    {
        TokenBox.Clear();
        _vm.SetToken("");
    }

    /// <summary>Opens GitHub's "new fine-grained token" page in the default browser.</summary>
    private void OnOpenTokenPage(object sender, RoutedEventArgs e)
    {
        Sdmm.Core.Diagnostics.FileLog.Write("process", "opening GitHub's token page in the browser");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/settings/personal-access-tokens/new") { UseShellExecute = true });
    }
}
