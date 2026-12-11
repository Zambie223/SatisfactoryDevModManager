using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace Sdmm.Remote;

/// <summary>
/// Deletes a folder tree on a server where every request is a round trip: folders are listed a level at a time, then all
/// files are deleted several at a time, then the folders, deepest level first (each level several at a time). On a
/// hosted server (~0.2 s per request) deleting one at a time cost about 12 s for a 60-file mod.
/// </summary>
public static class TreeDelete
{
    /// <summary>One entry of a folder listing: its full path and whether it is a folder (a link is not).</summary>
    public readonly record struct Entry(string FullPath, bool IsFolder);

    /// <param name="list">The entries of a folder, without "." and "..".</param>
    /// <param name="atOnce">How many requests may be in flight at once.</param>
    public static void Run(string root, Func<string, IEnumerable<Entry>> list, Action<string> deleteFile, Action<string> deleteFolder, int atOnce)
    {
        var levels = new List<List<string>> { new() { root } };
        var files = new ConcurrentBag<string>();
        while (true)
        {
            var next = new ConcurrentBag<string>();
            ForEach(levels[^1], atOnce, folder =>
            {
                foreach (var e in list(folder))
                    (e.IsFolder ? next : files).Add(e.FullPath);
            });
            if (next.IsEmpty) break;
            levels.Add(next.ToList());
        }
        ForEach(files.ToList(), atOnce, deleteFile);
        for (int i = levels.Count - 1; i >= 0; i--) ForEach(levels[i], atOnce, deleteFolder);
    }

    // Stops starting new requests after a failure and throws the first failure itself, not an AggregateException.
    private static void ForEach(List<string> items, int atOnce, Action<string> action)
    {
        if (items.Count == 0) return;
        if (atOnce <= 1 || items.Count == 1)
        {
            foreach (var item in items) action(item);
            return;
        }
        try
        {
            Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = atOnce }, action);
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count > 0)
        {
            ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw();
            throw;
        }
    }
}
