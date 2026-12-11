using System.Collections.Concurrent;
using Sdmm.Remote;

namespace Sdmm.Core.Tests;

public class TreeDeleteTests
{
    // /m: a.txt, b.txt, Content/{c1..c6}.pak, Content/Sub/d.txt, Binaries/Win64/e.dll, Binaries/Win64/link (a link, not a folder)
    private static readonly Dictionary<string, TreeDelete.Entry[]> Tree = new()
    {
        ["/m"] = [new("/m/a.txt", false), new("/m/b.txt", false), new("/m/Content", true), new("/m/Binaries", true)],
        ["/m/Content"] = [.. Enumerable.Range(1, 6).Select(i => new TreeDelete.Entry($"/m/Content/c{i}.pak", false)), new("/m/Content/Sub", true)],
        ["/m/Content/Sub"] = [new("/m/Content/Sub/d.txt", false)],
        ["/m/Binaries"] = [new("/m/Binaries/Win64", true)],
        ["/m/Binaries/Win64"] = [new("/m/Binaries/Win64/e.dll", false), new("/m/Binaries/Win64/link", false)],
    };

    private sealed class Recorder
    {
        public readonly ConcurrentQueue<string> Order = new();
        private int _inFlight;
        public int MaxInFlight;

        public void Do(string what)
        {
            int now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref MaxInFlight)) && Interlocked.CompareExchange(ref MaxInFlight, now, seen) != seen) { }
            Thread.Sleep(15); // a round trip
            Order.Enqueue(what);
            Interlocked.Decrement(ref _inFlight);
        }
    }

    [Fact]
    public void DeletesEverythingWithFoldersAfterTheirContents()
    {
        var r = new Recorder();
        // The first file delete waits for a second one to start: only possible if they run side by side.
        using var secondStarted = new ManualResetEventSlim();
        int started = 0;
        bool overlapped = false;
        void DeleteFile(string f)
        {
            int n = Interlocked.Increment(ref started);
            if (n == 2) secondStarted.Set();
            if (n == 1) overlapped = secondStarted.Wait(TimeSpan.FromSeconds(5));
            r.Do("file " + f);
        }
        TreeDelete.Run("/m", f => { r.Do("list " + f); return Tree[f]; }, DeleteFile, f => r.Do("folder " + f), atOnce: 16);
        Assert.True(overlapped, "file deletes should run side by side");

        var order = r.Order.ToList();
        var files = Tree.Values.SelectMany(e => e).Where(e => !e.IsFolder).Select(e => e.FullPath).ToList();
        Assert.Equal(files.OrderBy(f => f), order.Where(o => o.StartsWith("file ")).Select(o => o[5..]).OrderBy(f => f));
        Assert.Equal(Tree.Keys.OrderBy(f => f), order.Where(o => o.StartsWith("folder ")).Select(o => o[7..]).OrderBy(f => f));
        Assert.DoesNotContain(order, o => o == "list /m/Binaries/Win64/link"); // a link is deleted, not entered

        // Every folder goes after everything inside it.
        foreach (var folder in Tree.Keys)
        {
            int at = order.IndexOf("folder " + folder);
            Assert.All(order.Select((o, i) => (o, i)).Where(x => x.o.StartsWith("file " + folder + "/") || x.o.StartsWith("folder " + folder + "/")),
                x => Assert.True(x.i < at, $"{x.o} came after folder {folder}"));
        }
        Assert.True(r.MaxInFlight <= 16);
    }

    [Fact]
    public void OneAtATimeWhenAskedTo()
    {
        var r = new Recorder();
        TreeDelete.Run("/m", f => Tree[f], f => r.Do(f), f => r.Do(f), atOnce: 1);
        Assert.Equal(1, r.MaxInFlight);
        Assert.Equal("/m", r.Order.Last());
    }

    [Fact]
    public void AFailedDeleteStopsBeforeTheFoldersAndKeepsItsType()
    {
        var folders = new ConcurrentQueue<string>();
        var ex = Assert.Throws<IOException>(() => TreeDelete.Run("/m", f => Tree[f],
            f => { if (f.EndsWith("c3.pak")) throw new IOException("permission denied"); },
            folders.Enqueue, atOnce: 16));
        Assert.Equal("permission denied", ex.Message);
        Assert.Empty(folders); // nothing removed that still had a file in it
    }

    [Fact]
    public void EmptyFolderIsJustRemoved()
    {
        var deleted = new List<string>();
        TreeDelete.Run("/empty", _ => [], deleted.Add, deleted.Add, atOnce: 16);
        Assert.Equal(["/empty"], deleted);
    }
}
