using Sdmm.Core.Installs;

namespace Sdmm.Core.Tests;

/// <summary>Full scans read mod folders in parallel where the file system allows it (SFTP); the result must not change.</summary>
public class ModScannerTests
{
    /// <summary>A local folder that reports parallel reads, slows each read down and records how many overlapped.</summary>
    private sealed class ParallelFs(string root, int maxConcurrentReads, string? failOn = null) : IInstallFileSystem
    {
        private readonly LocalInstallFileSystem _inner = new(root);
        private int _inFlight;
        public int MostAtOnce;
        public int MaxConcurrentRequests => maxConcurrentReads;
        public string DisplayRoot => _inner.DisplayRoot;

        private T Read<T>(string path, Func<T> read)
        {
            int now = Interlocked.Increment(ref _inFlight);
            try
            {
                int seen;
                while (now > (seen = Volatile.Read(ref MostAtOnce)) && Interlocked.CompareExchange(ref MostAtOnce, now, seen) != seen) { }
                Thread.Sleep(5);
                if (failOn is not null && path.Contains(failOn, StringComparison.Ordinal))
                    throw new InvalidOperationException("server folder went away");
                return read();
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public bool FileExists(string path) => Read(path, () => _inner.FileExists(path));
        public bool DirectoryExists(string path) => Read(path, () => _inner.DirectoryExists(path));
        public IReadOnlyList<string> ListDirectories(string path) => Read(path, () => _inner.ListDirectories(path));
        public IReadOnlyList<string> ListFiles(string path) => Read(path, () => _inner.ListFiles(path));
        public string ReadAllText(string path) => Read(path, () => _inner.ReadAllText(path));
        public void WriteAllText(string path, string contents) => throw new NotSupportedException();
        public void WriteFile(string path, Stream contents) => throw new NotSupportedException();
        public void CreateDirectory(string path) => throw new NotSupportedException();
        public void DeleteDirectory(string path) => throw new NotSupportedException();
        public void MoveDirectory(string from, string to) => throw new NotSupportedException();
    }

    private static FakeGame MakeGame(string path)
    {
        var game = new FakeGame(path);
        for (int i = 0; i < 24; i++)
        {
            game.Write($"FactoryGame/Mods/Mod{i:00}/Mod{i:00}.uplugin", $$"""{ "SemVersion": "1.{{i}}.0" }""");
            if (i % 3 == 0) game.Write($"FactoryGame/Mods/Mod{i:00}/.smm", new string('a', 64));
        }
        game.Write("FactoryGame/Mods/GameFeatures/Gf/Gf.uplugin", """{ "SemVersion": "2.0.0", "GameFeature": true }""");
        game.Write("FactoryGame/Mods/Broken/readme.txt", "no uplugin here");
        return game;
    }

    private static string Describe(IEnumerable<InstalledMod> mods) =>
        string.Join("\n", mods.Select(m => $"{m.Folder}|{m.InGameFeatures}|{m.Owner}|{m.Descriptor?.EffectiveVersion}|{m.DescriptorError}"));

    [Fact]
    public void ParallelScanGivesTheSameResultInTheSameOrder()
    {
        using var tmp = new TempDir();
        MakeGame(tmp.Path);

        var oneAtATime = ModScanner.Scan(new ParallelFs(tmp.Path, 1));
        var parallelFs = new ParallelFs(tmp.Path, 8);
        var parallel = ModScanner.Scan(parallelFs);

        Assert.Equal(27, oneAtATime.Count); // 24 + GameFeatures + the broken folder + FakeGame's SML
        Assert.Equal(Describe(oneAtATime), Describe(parallel));
        Assert.InRange(parallelFs.MostAtOnce, 2, 8);
    }

    [Fact]
    public void OneAtATimeNeverOverlapsReads()
    {
        using var tmp = new TempDir();
        MakeGame(tmp.Path);
        var fs = new ParallelFs(tmp.Path, 1);
        ModScanner.Scan(fs);
        Assert.Equal(1, fs.MostAtOnce);
    }

    [Fact]
    public void AFailedReadSurfacesItselfNotAnAggregateException()
    {
        using var tmp = new TempDir();
        MakeGame(tmp.Path);
        var ex = Assert.Throws<InvalidOperationException>(() => ModScanner.Scan(new ParallelFs(tmp.Path, 8, failOn: "Mod07")));
        Assert.Equal("server folder went away", ex.Message);
    }
}
