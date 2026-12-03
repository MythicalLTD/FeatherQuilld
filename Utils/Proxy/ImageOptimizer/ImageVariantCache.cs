using System.Collections.Concurrent;

namespace FeatherQuilld.Utils.Proxy.ImageOptimizer;

/// <summary>
/// On-disk cache of converted images: <c>{root}/{webspace}/{path-hash[0..2]}/{path-hash}/{variant-hash}.{ext}</c>.
/// One directory per request path makes a per-path purge a single directory delete. Each site has a byte quota;
/// past it the least recently used files go first. A <c>.skip</c> file remembers variants that were not worth it
/// (bigger than the original, too many pixels) so they are not converted again.
/// </summary>
public sealed class ImageVariantCache
{
    private readonly string _root;
    private readonly ConcurrentDictionary<Guid, SiteState> _sites = new();
    private static readonly TimeSpan TouchInterval = TimeSpan.FromHours(1);

    public ImageVariantCache(string root)
    {
        _root = Path.GetFullPath(root);
    }

    public string Root => _root;

    public sealed class SiteState
    {
        public long Bytes;
        public long Files;
        public bool Scanned;
        public int Rescans;
        public readonly object Gate = new();
    }

    public static string PathKey(string requestPath) => ImageRequestPolicy.Hash("path:" + requestPath);

    public string SiteDir(Guid space) => Path.Combine(_root, space.ToString("D"));

    public string PathDir(Guid space, string pathKey) =>
        Path.Combine(SiteDir(space), pathKey[..2], pathKey);

    public string VariantFile(Guid space, string pathKey, string variantKey, ImageOutputFormat format) =>
        Path.Combine(PathDir(space, pathKey), ImageRequestPolicy.Hash(variantKey)[..40] + "." + ImageRequestPolicy.Extension(format));

    public string SkipFile(Guid space, string pathKey, string variantKey) =>
        Path.Combine(PathDir(space, pathKey), ImageRequestPolicy.Hash(variantKey)[..40] + ".skip");

    /// <summary>Hit: returns the file and refreshes its last-use time (at most hourly).</summary>
    public FileInfo? TryGet(string file)
    {
        try
        {
            var fi = new FileInfo(file);
            if (!fi.Exists)
                return null;
            var now = DateTime.UtcNow;
            if (now - fi.LastAccessTimeUtc > TouchInterval)
            {
                try { File.SetLastAccessTimeUtc(file, now); } catch { /* read-only fs: fine */ }
            }

            return fi;
        }
        catch
        {
            return null;
        }
    }

    public bool IsSkipped(string skipFile) => File.Exists(skipFile);

    public void MarkSkipped(Guid space, string skipFile)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(skipFile)!);
            File.WriteAllBytes(skipFile, []);
        }
        catch { /* best effort */ }
    }

    /// <summary>Atomic write (temp file + rename), then enforce the site quota.</summary>
    public bool Store(Guid space, string file, byte[] data, long quotaBytes, long minFreeBytes)
    {
        try
        {
            var dir = Path.GetDirectoryName(file)!;
            Directory.CreateDirectory(dir);
            if (minFreeBytes > 0 && FreeBytes(dir) < minFreeBytes + data.Length)
                return false;

            var tmp = Path.Combine(dir, "." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(tmp, data);
            long previous = 0;
            if (File.Exists(file))
                previous = new FileInfo(file).Length;
            File.Move(tmp, file, overwrite: true);

            var state = _sites.GetOrAdd(space, _ => new SiteState());
            lock (state.Gate)
            {
                var before = state.Rescans;
                if (!state.Scanned)
                    ScanLocked(space, state);
                // A rescan already includes the file just written; only count it when the counters were live.
                if (before == state.Rescans)
                    state.Bytes += data.Length - previous;
                if (before == state.Rescans && previous == 0)
                    state.Files++;
            }

            if (Site(space).Bytes > quotaBytes)
                Evict(space, quotaBytes * 9 / 10);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public SiteState Site(Guid space)
    {
        var state = _sites.GetOrAdd(space, _ => new SiteState());
        if (state.Scanned)
            return state;
        lock (state.Gate)
        {
            if (state.Scanned)
                return state;
            ScanLocked(space, state);
        }

        return state;
    }

    private void ScanLocked(Guid space, SiteState state)
    {
        long bytes = 0, files = 0;
        foreach (var fi in EnumerateVariants(space))
        {
            bytes += fi.Length;
            files++;
        }

        state.Bytes = bytes;
        state.Files = files;
        state.Scanned = true;
        state.Rescans++;
    }

    private IEnumerable<FileInfo> EnumerateVariants(Guid space)
    {
        var dir = new DirectoryInfo(SiteDir(space));
        if (!dir.Exists)
            return [];
        try
        {
            return dir.EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            })
                .Where(f => f.Extension is ".webp" or ".avif")
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Remove least recently used variants until the site is at or under <paramref name="targetBytes"/>.</summary>
    public int Evict(Guid space, long targetBytes)
    {
        var state = Site(space);
        lock (state.Gate)
        {
            if (state.Bytes <= targetBytes)
                return 0;
            var removed = 0;
            foreach (var fi in EnumerateVariants(space).OrderBy(f => f.LastAccessTimeUtc))
            {
                if (state.Bytes <= targetBytes)
                    break;
                try
                {
                    var len = fi.Length;
                    fi.Delete();
                    state.Bytes -= len;
                    state.Files--;
                    removed++;
                }
                catch { /* skip */ }
            }

            return removed;
        }
    }

    /// <summary>Drop variants (and skip markers) unused for longer than <paramref name="maxAge"/>.</summary>
    public int Expire(Guid space, TimeSpan maxAge)
    {
        var dir = new DirectoryInfo(SiteDir(space));
        if (!dir.Exists)
            return 0;
        var cutoff = DateTime.UtcNow - maxAge;
        var removed = 0;
        try
        {
            foreach (var fi in dir.EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }).ToList())
            {
                var lastUse = fi.LastAccessTimeUtc > fi.LastWriteTimeUtc ? fi.LastAccessTimeUtc : fi.LastWriteTimeUtc;
                if (lastUse >= cutoff)
                    continue;
                try
                {
                    fi.Delete();
                    removed++;
                }
                catch { /* skip */ }
            }

            RemoveEmptyDirs(dir.FullName);
        }
        catch { /* best effort */ }

        Rescan(space);
        return removed;
    }

    public void Rescan(Guid space)
    {
        if (_sites.TryGetValue(space, out var state))
        {
            lock (state.Gate)
                state.Scanned = false;
        }

        Site(space);
    }

    /// <summary>Purge one site entirely, or only the given request paths.</summary>
    public int Purge(Guid space, IReadOnlyCollection<string>? paths = null)
    {
        var removed = 0;
        try
        {
            if (paths is null || paths.Count == 0)
            {
                var dir = SiteDir(space);
                if (Directory.Exists(dir))
                {
                    removed = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count();
                    Directory.Delete(dir, recursive: true);
                }
            }
            else
            {
                foreach (var path in paths)
                {
                    var pd = PathDir(space, PathKey(path));
                    if (!Directory.Exists(pd))
                        continue;
                    removed += Directory.EnumerateFiles(pd).Count();
                    Directory.Delete(pd, recursive: true);
                }
            }
        }
        catch { /* best effort, counters are rescanned below */ }

        _sites.TryRemove(space, out _);
        return removed;
    }

    public IEnumerable<Guid> CachedSites()
    {
        if (!Directory.Exists(_root))
            yield break;
        foreach (var d in Directory.EnumerateDirectories(_root))
        {
            if (Guid.TryParseExact(Path.GetFileName(d), "D", out var g))
                yield return g;
        }
    }

    private static void RemoveEmptyDirs(string dir)
    {
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            RemoveEmptyDirs(sub);
            try
            {
                if (!Directory.EnumerateFileSystemEntries(sub).Any())
                    Directory.Delete(sub);
            }
            catch { /* ignore */ }
        }
    }

    private static long FreeBytes(string dir)
    {
        try
        {
            return new DriveInfo(dir).AvailableFreeSpace;
        }
        catch
        {
            return long.MaxValue;
        }
    }
}
