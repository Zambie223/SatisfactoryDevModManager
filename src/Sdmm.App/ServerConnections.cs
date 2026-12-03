using Sdmm.App.ViewModels;
using Sdmm.Core.Config;
using Sdmm.Remote;

namespace Sdmm.App;

/// <summary>
/// Keeps one SFTP connection per server open between actions, so each action doesn't spend ~2 s connecting again
/// (a single update used to connect twice: once to install, once to re-read the changed mod). A connection is
/// closed after <see cref="IdleLimit"/> unused, when its settings change, when it's aborted (a cancelled read) and
/// when the app closes. FTP and local installs aren't kept: only SFTP can serve several callers at once.
/// </summary>
internal sealed class ServerConnections : IDisposable
{
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(3);

    private sealed class Entry(OpenedInstall opened, string signature)
    {
        public OpenedInstall Opened { get; } = opened;
        public string Signature { get; } = signature;
        public int Users;
        public long LastUsed = Environment.TickCount64;
        /// <summary>Replaced or removed: closed as soon as nobody uses it.</summary>
        public bool Retired;
        public int Closed;
    }

    private readonly Dictionary<InstallItem, Entry> _entries = [];
    private readonly Lock _lock = new();
    private readonly Timer _timer;
    private bool _disposed;

    public ServerConnections() =>
        _timer = new Timer(_ => CloseIdle(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

    /// <summary>
    /// The kept connection for the item, or a new one from <paramref name="connect"/> (kept from then on). Dispose the
    /// result when done with it, as before: that hands the connection back instead of closing it.
    /// </summary>
    public OpenedInstall Open(InstallItem item, Func<OpenedInstall> connect)
    {
        if (item.Config.Kind != InstallKind.Sftp) return connect();
        var signature = Signature(item.Config);
        Entry? toClose = null;
        lock (_lock)
        {
            if (_disposed) return connect(); // the app is closing: a one-off connection, closed by the caller
            if (_entries.TryGetValue(item, out var e))
            {
                if (e.Signature == signature) return Lease(e);
                _entries.Remove(item);
                e.Retired = true;
                if (e.Users == 0) toClose = e;
            }
        }
        Close(toClose);

        var opened = connect(); // connects on first use, not here
        lock (_lock)
        {
            if (_disposed) return opened; // closing down: not kept, the caller's Dispose closes it
            // Two callers may have connected at once; keep the first, the other's connection is used once and closed.
            if (_entries.TryGetValue(item, out var raced) && raced.Signature == signature) return opened;
            var entry = new Entry(opened, signature);
            _entries[item] = entry;
            return Lease(entry);
        }
    }

    /// <summary>Must be called under the lock.</summary>
    private OpenedInstall Lease(Entry e)
    {
        e.Users++;
        e.LastUsed = Environment.TickCount64;
        // Folders the connection knew to exist were only true for the last action.
        (e.Opened.Install.UnderlyingFileSystem as SftpInstallFileSystem)?.ForgetKnownFolders();
        return new OpenedInstall(e.Opened.Install, new Release(this, e));
    }

    private sealed class Release(ServerConnections owner, Entry entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1) return;
            Entry? toClose = null;
            lock (owner._lock)
            {
                entry.Users--;
                entry.LastUsed = Environment.TickCount64;
                if (entry.Retired && entry.Users == 0) toClose = entry;
            }
            Close(toClose);
        }
    }

    /// <summary>Closes the item's connection now, even mid-request (those requests fail). Used to stop a slow read.</summary>
    public void Abort(InstallItem item)
    {
        Entry? e;
        lock (_lock)
        {
            if (!_entries.Remove(item, out e)) return;
            e.Retired = true;
        }
        Close(e);
    }

    /// <summary>Closes the item's connection once nobody uses it (the server was removed from the list).</summary>
    public void Forget(InstallItem item)
    {
        Entry? toClose = null;
        lock (_lock)
        {
            if (!_entries.Remove(item, out var e)) return;
            e.Retired = true;
            if (e.Users == 0) toClose = e;
        }
        Close(toClose);
    }

    private void CloseIdle()
    {
        List<Entry> idle;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            var stale = _entries.Where(kv => kv.Value.Users == 0 && now - kv.Value.LastUsed > IdleLimit.TotalMilliseconds).ToList();
            foreach (var kv in stale) _entries.Remove(kv.Key);
            idle = stale.Select(kv => kv.Value).ToList();
        }
        foreach (var e in idle) Close(e);
    }

    private static void Close(Entry? e)
    {
        if (e is null || Interlocked.Exchange(ref e.Closed, 1) == 1) return; // an aborted one is released later too
        try { e.Opened.Dispose(); }
        catch (Exception) { } // already broken; nothing to do
    }

    /// <summary>Everything that decides where and how to connect: a change means a new connection.</summary>
    private static string Signature(InstallConfig c) =>
        string.Join("\n", c.Kind, c.Host, c.Port, c.User, c.ProtectedPassword, c.PrivateKeyPath, c.Path, c.TrustedFingerprint, c.TargetOverride);

    public void Dispose()
    {
        List<Entry> all;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            all = [.. _entries.Values];
            _entries.Clear();
        }
        _timer.Dispose();
        foreach (var e in all) Close(e);
    }
}
