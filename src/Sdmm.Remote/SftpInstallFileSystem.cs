using System.Text;
using Sdmm.Core.Installs;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Sdmm.Remote;

/// <summary>
/// A game install on a server reached over SFTP. Directory renames are atomic on the server, so the installer's
/// stage-then-swap works the same as locally.
/// </summary>
public sealed class SftpInstallFileSystem : IInstallFileSystem, IDisposable
{
    private readonly SftpClient _client;
    private readonly string _root;
    private readonly HostKeyTrust _trust;

    public string DisplayRoot { get; }

    /// <param name="trust">Decides whether to accept the server's SSH host key (see <see cref="HostKeyTrust"/>).</param>
    public SftpInstallFileSystem(string host, int port, string user, string? password, string? privateKeyPath, string root, HostKeyTrust trust)
    {
        var methods = new List<AuthenticationMethod>();
        if (!string.IsNullOrEmpty(privateKeyPath))
            methods.Add(new PrivateKeyAuthenticationMethod(user, new PrivateKeyFile(privateKeyPath)));
        if (!string.IsNullOrEmpty(password))
            methods.Add(new PasswordAuthenticationMethod(user, password));
        if (methods.Count == 0)
            throw new ArgumentException("SFTP needs a password or a private key file.");

        _client = new SftpClient(new ConnectionInfo(host, port, user, methods.ToArray()) { Timeout = TimeSpan.FromSeconds(30) })
        {
            // The app keeps a connection open between actions: keep-alives stop routers and hosts dropping it while
            // idle, and a request that gets no answer fails instead of waiting forever (SSH.NET's default).
            KeepAliveInterval = TimeSpan.FromSeconds(20),
            OperationTimeout = TimeSpan.FromMinutes(2),
        };
        _trust = trust;
        _client.HostKeyReceived += (_, e) => e.CanTrust = _trust.Check("SHA256:" + e.FingerPrintSHA256);
        _root = RemotePath.NormalizeRoot(root);
        DisplayRoot = $"sftp://{user}@{host}:{port}{_root}";
    }

    /// <summary>
    /// SSH.NET matches each SFTP reply to its request, so several requests can be in flight on one connection. Measured
    /// on a hosted server (43 mods, ~60 ms away): a full scan took 32 s one at a time, 5.9 s at 8 and 2.9 s at 16.
    /// </summary>
    public int MaxConcurrentRequests => 16;

    // Folders known to exist, so writing a file doesn't check its folder first (a round trip per file). "Created" ones
    // were made empty by this connection, so a new subfolder can be made without checking for it first. Only trusted
    // within one action (see ForgetKnownFolders); deleting or moving a folder forgets it and everything under it.
    private readonly HashSet<string> _knownFolders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _createdFolders = new(StringComparer.Ordinal);
    private readonly Lock _foldersLock = new();

    /// <summary>
    /// Forgets which folders exist. Called when a kept-open connection starts a new action: in between, the host or
    /// someone else may have changed the server.
    /// </summary>
    public void ForgetKnownFolders()
    {
        lock (_foldersLock)
        {
            _knownFolders.Clear();
            _createdFolders.Clear();
        }
    }

    private void Forget(string full)
    {
        lock (_foldersLock)
        {
            _knownFolders.RemoveWhere(f => IsSameOrUnder(f, full));
            _createdFolders.RemoveWhere(f => IsSameOrUnder(f, full));
        }
    }

    private static bool IsSameOrUnder(string path, string folder) =>
        path == folder || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    private readonly Lock _connectLock = new();

    private SftpClient C
    {
        get
        {
            if (_client.IsConnected) return _client;
            // Reads run in parallel during a scan: only one of them may (re)connect.
            lock (_connectLock)
            {
                if (!_client.IsConnected)
                {
                    try
                    {
                        _client.Connect();
                    }
                    catch (SshConnectionException ex) when (_trust.Rejected is not null)
                    {
                        throw new InvalidOperationException(_trust.Rejected, ex);
                    }
                }
            }
            return _client;
        }
    }

    private string P(string rel) => RemotePath.Join(_root, rel);

    /// <summary>Connects and checks the root exists. Useful for a "Test connection" button.</summary>
    public void TestConnection()
    {
        if (!C.Exists(_root)) throw new DirectoryNotFoundException($"{DisplayRoot} does not exist on the server.");
    }

    private bool TryAttrs(string path, out bool isDirectory)
    {
        try
        {
            isDirectory = C.GetAttributes(path).IsDirectory;
            return true;
        }
        catch (SftpPathNotFoundException)
        {
            isDirectory = false;
            return false;
        }
    }

    public bool FileExists(string path) => TryAttrs(P(path), out var dir) && !dir;
    public bool DirectoryExists(string path) => TryAttrs(P(path), out var dir) && dir;

    /// <summary>Lists a folder; empty if it doesn't exist or isn't a folder.</summary>
    /// <remarks>Lists first and checks the path only on failure: a check before every listing is an extra round trip per mod in a scan.</remarks>
    private List<Renci.SshNet.Sftp.ISftpFile> List(string full)
    {
        try
        {
            return C.ListDirectory(full).Where(e => e.Name is not "." and not "..").ToList();
        }
        catch (SftpPathNotFoundException)
        {
            return [];
        }
        catch (SshException) when (!(TryAttrs(full, out var dir) && dir))
        {
            return [];
        }
    }

    public IReadOnlyList<string> ListDirectories(string path) => List(P(path)).Where(e => e.IsDirectory).Select(e => e.Name).ToList();
    public IReadOnlyList<string> ListFiles(string path) => List(P(path)).Where(e => e.IsRegularFile).Select(e => e.Name).ToList();

    public string ReadAllText(string path)
    {
        using var ms = new MemoryStream();
        C.DownloadFile(P(path), ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void WriteAllText(string path, string contents)
    {
        var full = P(path);
        MkDirs(RemotePath.Parent(full));
        using var ms = new MemoryStream(new UTF8Encoding(false).GetBytes(contents));
        C.UploadFile(ms, full, canOverride: true);
    }

    public void WriteFile(string path, Stream contents)
    {
        var full = P(path);
        MkDirs(RemotePath.Parent(full));
        C.UploadFile(contents, full, canOverride: false);
    }

    public void CreateDirectory(string path) => MkDirs(P(path));

    /// <remarks>Safe to call from several threads at once (parallel uploads into the same new folder).</remarks>
    private void MkDirs(string full)
    {
        bool parentCreated;
        var parent = RemotePath.Parent(full);
        lock (_foldersLock)
        {
            if (_knownFolders.Contains(full)) return;
            parentCreated = _createdFolders.Contains(parent);
        }
        // In a folder this connection just made, nothing else can be there: skip the check.
        if (!parentCreated)
        {
            if (TryAttrs(full, out var dir))
            {
                if (!dir) throw new IOException($"{full} exists on the server and is not a folder.");
                Remember(full, created: false);
                return;
            }
            if (parent != full) MkDirs(parent);
        }
        try
        {
            C.CreateDirectory(full);
            Remember(full, created: true);
        }
        catch (SshException) when (TryAttrs(full, out var isDir) && isDir)
        {
            Remember(full, created: false); // another upload made it a moment ago (or it was there after all)
        }
    }

    private void Remember(string full, bool created)
    {
        lock (_foldersLock)
        {
            _knownFolders.Add(full);
            if (created) _createdFolders.Add(full);
        }
    }

    public void DeleteDirectory(string path)
    {
        var full = P(path);
        Forget(full);
        if (!TryAttrs(full, out var dir)) return;
        if (!dir) throw new IOException($"{full} is not a folder.");
        DeleteRecursive(full);
    }

    private void DeleteRecursive(string full)
    {
        foreach (var e in C.ListDirectory(full).Where(e => e.Name is not "." and not "..").ToList())
        {
            if (e.IsDirectory) DeleteRecursive(e.FullName);
            else C.DeleteFile(e.FullName);
        }
        C.DeleteDirectory(full);
    }

    public void MoveDirectory(string from, string to)
    {
        var src = P(from);
        var dst = P(to);
        if (TryAttrs(dst, out _)) throw new IOException($"Cannot move '{from}' to '{to}': the destination already exists.");
        MkDirs(RemotePath.Parent(dst));
        Forget(src);
        C.RenameFile(src, dst);
    }

    public void DeleteFile(string path)
    {
        var full = P(path);
        if (TryAttrs(full, out var dir) && !dir) C.DeleteFile(full);
    }

    public void Dispose()
    {
        if (_client.IsConnected) _client.Disconnect();
        _client.Dispose();
    }
}
