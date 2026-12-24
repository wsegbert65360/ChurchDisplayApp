using System.Collections.Concurrent;
using System.IO;

namespace ChurchDisplayApp.Services;

/// <summary>
/// File-existence checks that cannot freeze the controls. File.Exists on a network path whose server is
/// offline can block for 20-60 seconds; here the check runs in the background and the caller waits at most
/// <see cref="DefaultTimeout"/>. A drive or server that times out is treated as unavailable for
/// <see cref="UnreachableFor"/>, so the next checks on it answer at once instead of each waiting again.
/// Local files answer immediately as before.
/// </summary>
public static class FileProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan UnreachableFor = TimeSpan.FromSeconds(30);

    private static readonly ConcurrentDictionary<string, DateTime> UnreachableRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For tests: how the existence of a path is checked, and the clock.</summary>
    internal static Func<string, bool> ExistsCheck = File.Exists;
    internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;

    /// <summary>True when the file exists and could be checked within the time limit.</summary>
    public static bool Exists(string? path, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var root = RootOf(path);
        if (root != null && UnreachableRoots.TryGetValue(root, out var until))
        {
            if (until > UtcNow())
                return false;
            UnreachableRoots.TryRemove(root, out _);
        }

        var check = ExistsCheck;
        var task = Task.Run(() =>
        {
            try { return check(path); }
            catch (Exception) { return false; }
        });

        try
        {
            if (task.Wait(timeout ?? DefaultTimeout))
                return task.Result;
        }
        catch (AggregateException)
        {
            return false;
        }

        if (root != null)
            UnreachableRoots[root] = UtcNow() + UnreachableFor;
        Serilog.Log.Warning("File check for {Path} timed out; treating {Root} as unavailable for {Seconds} s",
            path, root ?? "(unknown)", UnreachableFor.TotalSeconds);
        return false;
    }

    /// <summary>Forgets drives and servers that timed out (for example after the operator reconnects one).</summary>
    public static void ClearUnreachable() => UnreachableRoots.Clear();

    private static string? RootOf(string path)
    {
        try { return Path.GetPathRoot(path); }
        catch (ArgumentException) { return null; }
    }
}
