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

    /// <summary>Upper bound on negative ("not worth converting") markers per site.</summary>
    public const int MaxSkipMarkersPerSite = 5000;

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
        /// <summary>Skip markers (.skip) on disk for this site; bounded by <see cref="MaxSkipMarkersPerSite"/>.</summary>
        public long Skips;
        public readonly object Gate = new();
    }

    public static string PathKey(string requestPath) => ImageRequestPolicy.Hash("path:" + requestPath);

    /// <summary>
    /// One path identity for cache writes and purges: percent-decoded with repeated slashes collapsed. Unsafe paths
    /// (dot segments, backslash, NUL) return null when <paramref name="rejectUnsafe"/> is set.
    /// </summary>
    public static string? CanonicalPath(string requestPath, bool rejectUnsafe = false)
    {
        var p = requestPath.StartsWith('/') ? requestPath : "/" + requestPath;
        var rel = ImageRequestPolicy.SafeRelativePath(p);
        if (rel is not null)
            return "/" + rel;
        return rejectUnsafe ? null : p;
    }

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
            var state = _sites.GetOrAdd(space, _ => new SiteState());
            lock (state.Gate)
            {
                if (!state.Scanned)
                    ScanLocked(space, state);
                var existed = File.Exists(skipFile);
                Directory.CreateDirectory(Path.GetDirectoryName(skipFile)!);
                File.WriteAllBytes(skipFile, []);
                if (!existed)
                    state.Skips++;
                if (state.Skips > MaxSkipMarkersPerSite)
                    TrimSkipsLocked(space, state);
            }
        }
        catch { /* best effort */ }
    }

    /// <summary>Drop the oldest skip markers until the site is back under the marker limit.</summary>
    private void TrimSkipsLocked(Guid space, SiteState state)
    {
        var target = MaxSkipMarkersPerSite * 9 / 10;
        foreach (var fi in EnumerateSiteFiles(space).Where(f => f.Extension == ".skip")
                     .OrderBy(f => f.LastWriteTimeUtc))
        {
            if (state.Skips <= target)
                break;
            try
            {
                fi.Delete();
                state.Skips--;
                var parent = fi.DirectoryName;
                if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                {
                    Directory.Delete(parent);
                    var shard = Path.GetDirectoryName(parent);
                    if (shard is not null && shard != SiteDir(space) && Directory.Exists(shard)
                        && !Directory.EnumerateFileSystemEntries(shard).Any())
                        Directory.Delete(shard);
                }
            }
            catch { /* skip */ }
        }
    }

    /// <summary>
    /// Atomic write (temp file + rename), then enforce the site quota. The temp file is written outside the site
    /// gate; publishing it and updating the counters happen under one gate, so a file is never counted twice.
    /// </summary>
    public bool Store(Guid space, string file, byte[] data, long quotaBytes, long minFreeBytes)
    {
        var tmp = "";
        try
        {
            var dir = Path.GetDirectoryName(file)!;
            Directory.CreateDirectory(dir);
            if (minFreeBytes > 0 && FreeBytes(dir) < minFreeBytes + data.Length)
                return false;

            tmp = Path.Combine(dir, "." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(tmp, data);

            var state = _sites.GetOrAdd(space, _ => new SiteState());
            lock (state.Gate)
            {
                if (!state.Scanned)
                    ScanLocked(space, state);
                long previous = 0;
                if (File.Exists(file))
                    previous = new FileInfo(file).Length;
                File.Move(tmp, file, overwrite: true);
                tmp = "";
                state.Bytes += data.Length - previous;
                if (previous == 0)
                    state.Files++;
                // Quota check and eviction run under the same gate as publishing, so a concurrent purge that
                // frees space in between cannot make eviction remove variants that are still within quota.
                if (state.Bytes > quotaBytes)
                    EvictLocked(state, space, quotaBytes * 9 / 10);
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tmp.Length > 0)
            {
                try { File.Delete(tmp); } catch { /* ignore */ }
            }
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
        long bytes = 0, files = 0, skips = 0;
        foreach (var fi in EnumerateSiteFiles(space))
        {
            if (fi.Extension is ".webp" or ".avif")
            {
                bytes += fi.Length;
                files++;
            }
            else if (fi.Extension == ".skip")
            {
                skips++;
            }
        }

        state.Bytes = bytes;
        state.Files = files;
        state.Skips = skips;
        state.Scanned = true;
    }

    private IEnumerable<FileInfo> EnumerateSiteFiles(Guid space)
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
            }).ToList();
        }
        catch
        {
            return [];
        }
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
            return EvictLocked(state, space, targetBytes);
    }

    private int EvictLocked(SiteState state, Guid space, long targetBytes)
    {
        // A purge may have invalidated the counters after Site() returned: refresh them under this lock.
        if (!state.Scanned)
            ScanLocked(space, state);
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

    /// <summary>Drop variants (and skip markers) unused for longer than <paramref name="maxAge"/>.</summary>
    public int Expire(Guid space, TimeSpan maxAge)
    {
        var dir = new DirectoryInfo(SiteDir(space));
        if (!dir.Exists)
            return 0;
        var cutoff = DateTime.UtcNow - maxAge;
        var removed = 0;
        var state = _sites.GetOrAdd(space, _ => new SiteState());
        lock (state.Gate)
        {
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

            state.Scanned = false;
        }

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
        var state = _sites.GetOrAdd(space, _ => new SiteState());
        lock (state.Gate)
        {
            // Only files that are gone afterwards are reported as removed.
            var targets = new List<string>();
            if (paths is null || paths.Count == 0)
            {
                var dir = SiteDir(space);
                if (Directory.Exists(dir))
                    targets.Add(dir);
            }
            else
            {
                foreach (var path in paths)
                {
                    var pd = PathDir(space, PathKey(path));
                    if (Directory.Exists(pd) && !targets.Contains(pd))
                        targets.Add(pd);
                }
            }

            foreach (var dir in targets)
            {
                var before = CountFiles(dir);
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch { /* best effort: a recursive delete can stop part-way */ }

                removed += before - CountFiles(dir);
            }

            state.Scanned = false;
        }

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

    private static int CountFiles(string dir)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count() : 0;
        }
        catch
        {
            return 0;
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
