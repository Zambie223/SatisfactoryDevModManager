using System.IO.Compression;
using Sdmm.Core.Installing;
using Sdmm.Core.Installs;
using Sdmm.Core.Packaging;

namespace Sdmm.Core.Tests;

/// <summary>Over SFTP the installer uploads a mod's files side by side; the installed result must be the same.</summary>
public class ParallelInstallTests : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    /// <summary>A local folder that takes several requests at once, slows writes down and records how many overlapped.</summary>
    private sealed class ConcurrentFs(string root, int maxConcurrentRequests, string? failWritesTo = null) : IInstallFileSystem
    {
        private readonly LocalInstallFileSystem _inner = new(root);
        private int _writing;
        public int MostWritesAtOnce;
        public int MaxConcurrentRequests => maxConcurrentRequests;
        public string DisplayRoot => _inner.DisplayRoot;
        public bool FileExists(string path) => _inner.FileExists(path);
        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);
        public IReadOnlyList<string> ListDirectories(string path) => _inner.ListDirectories(path);
        public IReadOnlyList<string> ListFiles(string path) => _inner.ListFiles(path);
        public string ReadAllText(string path) => _inner.ReadAllText(path);
        public void WriteAllText(string path, string contents) => _inner.WriteAllText(path, contents);

        public void WriteFile(string path, Stream contents)
        {
            int now = Interlocked.Increment(ref _writing);
            try
            {
                int seen;
                while (now > (seen = Volatile.Read(ref MostWritesAtOnce)) && Interlocked.CompareExchange(ref MostWritesAtOnce, now, seen) != seen) { }
                Thread.Sleep(10);
                if (failWritesTo is not null && path.Contains(failWritesTo, StringComparison.Ordinal))
                    throw new IOException("the server refused the upload");
                _inner.WriteFile(path, contents);
            }
            finally
            {
                Interlocked.Decrement(ref _writing);
            }
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);
        public void DeleteDirectory(string path) => _inner.DeleteDirectory(path);
        public void MoveDirectory(string from, string to) => _inner.MoveDirectory(from, to);
    }

    /// <summary>A mod with 20 small files in nested folders, one file too big to buffer, and a planted .smm marker.</summary>
    private string BigMod(string version)
    {
        var entries = new List<(string, string)> { ("Many.uplugin", Zips.UPlugin(version)), (".smm", "planted") };
        for (int i = 0; i < 20; i++) entries.Add(($"Content/Paks/Windows/Part{i % 4}/file{i}.bin", $"{version} file {i}"));
        entries.Add(("Content/Paks/Windows/Big.pak", new string('x', (int)Installer.ParallelBufferLimit + 1000)));
        return Zips.Create(_tmp.Combine("zips", version), "Many-Windows.zip", entries.ToArray());
    }

    private static InstallResult Install(GameInstall install, string zip, string version) =>
        new Installer().Execute(new InstallPlanner(new NoGameRunning()).Plan(install,
            [new InstallRequest(ModPackage.Open(zip), new PackageSource("me/repo", "v" + version, Path.GetFileName(zip)))], smm: null));

    private static Dictionary<string, string> FilesUnder(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != SdmmMarker.FileName)
            .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), File.ReadAllText);

    [Fact]
    public void ParallelUploadsInstallTheSameFilesAsOneAtATime()
    {
        var zip = BigMod("1.0.0");
        var one = new FakeGame(_tmp.Combine("one"));
        var many = new FakeGame(_tmp.Combine("many"));
        var parallelFs = new ConcurrentFs(many.Root, 8);

        Install(new GameInstall("one", new ConcurrentFs(one.Root, 1)), zip, "1.0.0");
        var result = Install(new GameInstall("many", parallelFs), zip, "1.0.0");

        Assert.Equal(["Many"], result.Installed);
        var expected = FilesUnder(one.Full("FactoryGame/Mods/Many"));
        Assert.Equal(22, expected.Count); // .uplugin + 20 + Big.pak; the planted .smm is left out
        Assert.Equal(expected, FilesUnder(many.Full("FactoryGame/Mods/Many")));
        Assert.True(many.Exists("FactoryGame/Mods/Many/.sdmm.json"));
        Assert.False(many.Exists("FactoryGame/Mods/Many/.smm"));
        Assert.InRange(parallelFs.MostWritesAtOnce, 2, 8);
        Assert.False(Directory.Exists(many.Full(Installer.StagingDir)));
    }

    [Fact]
    public void AFailedParallelUploadRollsBackAndSurfacesItsOwnError()
    {
        var game = new FakeGame(_tmp.Combine("game"));
        Install(new GameInstall("game", new ConcurrentFs(game.Root, 1)), BigMod("1.0.0"), "1.0.0");

        var ex = Assert.Throws<IOException>(() =>
            Install(new GameInstall("game", new ConcurrentFs(game.Root, 8, failWritesTo: "file13.bin")), BigMod("1.1.0"), "1.1.0"));

        Assert.Equal("the server refused the upload", ex.Message);
        // The installed copy is untouched and nothing is left staged.
        Assert.Equal("1.0.0 file 13", game.Read("FactoryGame/Mods/Many/Content/Paks/Windows/Part1/file13.bin"));
        Assert.Contains("\"SemVersion\": \"1.0.0\"", game.Read("FactoryGame/Mods/Many/Many.uplugin"));
        Assert.False(Directory.Exists(game.Full(Installer.StagingDir)) &&
                     Directory.EnumerateFileSystemEntries(game.Full(Installer.StagingDir)).Any());
    }
}
