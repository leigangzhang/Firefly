using System.Diagnostics;
using FireFly.Core.Models;
using FireFly.Core.Rules;
using FireFly.Core.Parsing;

namespace FireFly.Core.Downloads;

public interface IDownloader
{
    string Name { get; }

    string DownloadDir { get; }

    Task SubmitAsync(Release release, CancellationToken ct);

    DownloadProgress Probe(DownloadTask task);
}

/// <summary>
/// macOS 桌面迅雷。提交前把迅雷的保存目录改成插件配置的下载目录，再交给系统打开磁力链接。
/// 进度只读文件系统；不读写迅雷任务数据库。
/// </summary>
public sealed class MacThunderDownloader : IDownloader
{
    private const string ThunderPreferenceDomain = "com.xunlei.Thunder";

    private readonly Func<string> _downloadDir;
    private readonly Func<RulesDocument> _rules;
    private readonly Func<string, CancellationToken, Task<int>> _open;
    private readonly Func<string, CancellationToken, Task> _setSavePath;
    private readonly TorrentCache? _cache;

    public MacThunderDownloader(
        Func<string> downloadDir,
        Func<RulesDocument> rules,
        Func<string, CancellationToken, Task<int>>? open = null,
        Func<string, CancellationToken, Task>? setSavePath = null,
        string? dataDir = null)
    {
        _downloadDir = downloadDir;
        _rules = rules;
        _open = open ?? OpenWithSystemAsync;
        _setSavePath = setSavePath ?? SetThunderSavePathAsync;
        _cache = dataDir is null ? null : new TorrentCache(dataDir);
    }

    public string Name => "迅雷（macOS）";

    public string DownloadDir => _downloadDir();

    public async Task SubmitAsync(Release release, CancellationToken ct)
    {
        if (!release.Magnet.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("不是磁力链接");
        }

        var savePath = PrepareDownloadDirectory(_downloadDir());
        await _setSavePath(savePath, ct).ConfigureAwait(false);

        var code = await _open(release.Magnet, ct).ConfigureAwait(false);
        if (code != 0)
        {
            throw new InvalidOperationException($"无法把磁力交给迅雷（open 退出码 {code}），请确认已安装迅雷并设为磁力链接的默认打开方式");
        }
    }

    public DownloadProgress Probe(DownloadTask task)
    {
        var dir = _downloadDir();
        var rules = _rules();
        var release = task.Release;
        var ambiguous = false;
        var folder = Directory.Exists(dir) ? ThunderTaskFolder.Find(dir, release.InfoHash, out ambiguous) : null;
        if (ambiguous)
        {
            return new DownloadProgress(task.BytesDone, task.BytesTotal, false, [])
            {
                Message = "多个下载目录具有同一任务哈希，已保留下载文件",
            };
        }
        string? seedIssue = null;
        var seed = _cache?.Read(dir, ref folder, release.InfoHash, out seedIssue)
            ?? (folder is null ? [] : ThunderTaskFolder.ReadTorrentFiles(folder));
        var manifest = Videos(seed, rules);
        var expected = manifest.Count > 0 ? manifest : Videos(release.Files, rules);
        var files = ScanFiles(folder ?? dir, task.SubmittedAt, folder is not null);
        var progress = expected.Count > 0
            ? ProbeByFileList(expected, files, rules, folder ?? dir, release, folder is not null, task)
            : ProbeByReleaseName(release, files, rules);

        if (seedIssue is not null)
        {
            return progress with { Complete = false, CompletedFiles = [], Message = seedIssue };
        }

        if (task.Query.Kind != MediaKind.Series)
        {
            return progress;
        }

        return EpisodeBatch.Check(task, expected, progress, rules);
    }

    internal static List<FileInfo> ScanFiles(string dir, DateTimeOffset submitted, bool identified)
    {
        var since = identified ? DateTime.MinValue : submitted.AddMinutes(-5).UtcDateTime;
        return SafeEnumerate(dir).Select(p => new FileInfo(p))
            .Where(f => identified || f.LastWriteTimeUtc >= since || f.CreationTimeUtc >= since)
            .ToList();
    }

    internal static List<ReleaseFile> Videos(IEnumerable<ReleaseFile> files, RulesDocument rules) =>
        files.Where(f => rules.IsVideo(f.Path) && (f.Size <= 0 || f.Size >= rules.MinVideoBytes)).ToList();

    // 任务目录由哈希确认时可使用相对路径。共享下载目录中不能只凭同名文件匹配。
    internal static DownloadProgress ProbeByFileList(
        IReadOnlyList<ReleaseFile> expected, IReadOnlyList<FileInfo> files, RulesDocument rules,
        string root, Release release, bool identified, DownloadTask? task = null)
    {
        var paths = files.ToDictionary(f => Path.GetRelativePath(root, f.FullName).Replace('\\', '/'), StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var completed = new List<string>();
        long done = 0;
        var total = (release with { Files = expected, SizeBytes = 0 }).PackageSizeBytes;
        foreach (var want in expected)
        {
            var path = want.Path.Replace('\\', '/');
            if (task?.Query.Kind == MediaKind.Series && task.ArchivedPaths.Count > 0
                && EpisodeBatch.Episode(path, task.Query) is int number)
            {
                var archived = task.ArchivedPaths.FirstOrDefault(p => rules.IsVideo(p)
                    && EpisodeBatch.Episode(p, task.Query) == number && File.Exists(p) && new FileInfo(p).Length == want.Size);
                if (archived is not null)
                {
                    done += want.Size;
                    completed.Add(archived);
                    continue;
                }
            }
            var target = FindTarget(path, paths, release, identified, rules);
            if (target is null || !used.Add(target))
            {
                continue;
            }

            var final = paths.GetValueOrDefault(target);
            var temp = rules.Thunder.TempSuffixes.Select(suffix => paths.GetValueOrDefault(target + suffix))
                .FirstOrDefault(f => f is not null);
            var current = temp ?? final;
            if (current is null) continue;
            done += want.Size > 0 ? Math.Min(current.Length, want.Size) : current.Length;
            // 迅雷会直接写最终文件名，逐文件 .js 标记仍在时即使长度已足也不能入库。
            if (temp is null && final is not null && want.Size > 0 && final.Length == want.Size && !IsWriting(final))
            {
                completed.Add(final.FullName);
            }
        }

        return new DownloadProgress(done, total, total > 0 && completed.Count == expected.Count, completed);
    }

    private static string? FindTarget(
        string path, IReadOnlyDictionary<string, FileInfo> paths, Release release, bool identified, RulesDocument rules)
    {
        bool Exists(string key) => paths.ContainsKey(key) || rules.Thunder.TempSuffixes.Any(s => paths.ContainsKey(key + s));
        if (Exists(path)) return path;
        var separator = path.IndexOf('/');
        if (identified && separator >= 0 && Exists(path[(separator + 1)..])) return path[(separator + 1)..];

        foreach (var name in new[] { release.Name, release.DisplayName })
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var candidate = name + "/" + path;
            if (Exists(candidate)) return candidate;
        }

        // 电影通常用视频文件名（去掉扩展名）作为目录名。
        if (separator < 0)
        {
            var candidate = Path.GetFileNameWithoutExtension(path) + "/" + path;
            if (Exists(candidate)) return candidate;
        }

        return null;
    }

    /// <summary>没有文件清单：找与种子同名的文件夹或文件，里面的视频文件就是目标。</summary>
    internal static DownloadProgress ProbeByReleaseName(Release release, IReadOnlyList<FileInfo> files, RulesDocument rules)
    {
        // 迅雷可能用种子里的原名，也可能用磁力里的显示名建目录，两个都认。
        // 比较时去掉空白：网页站点抓到的标题常在标签边界多出空格，迅雷的目录名里没有
        var names = new[] { release.Name, release.DisplayName }
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => Path.DirectorySeparatorChar + StripWhitespace(n!))
            .ToList();
        var related = files.Where(f => names.Any(n =>
        {
            var path = StripWhitespace(f.FullName);
            return path.Contains(n + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || path.EndsWith(n, StringComparison.Ordinal)
                || path.EndsWith(n + f.Extension, StringComparison.Ordinal);
        })).ToList();
        var hasTemp = related.Any(f => rules.Thunder.TempSuffixes.Any(s => f.Name.EndsWith(s, StringComparison.OrdinalIgnoreCase)));
        var videos = related.Where(f => rules.IsVideo(f.Name) && f.Length >= rules.MinVideoBytes).ToList();
        var done = related.Where(f => rules.IsVideo(f.Name) || rules.Thunder.TempSuffixes.Any(suffix =>
            f.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && rules.IsVideo(f.Name[..^suffix.Length])))
            .Sum(f => f.Length);
        // 旧任务可能把附件体积存成整包大小。小于最小视频体积的值不能用来判定下载完成。
        var total = release.SizeBytes >= rules.MinVideoBytes ? Math.Max(0, release.SizeBytes) : 0;
        var complete = !hasTemp && videos.Count > 0 && total > 0 && done >= total && !videos.Any(IsWriting);
        return new DownloadProgress(done, total, complete, complete ? videos.Select(v => v.FullName).ToList() : Array.Empty<string>());
    }

    internal static bool IsWriting(FileInfo video) =>
        File.Exists(Path.Combine(video.DirectoryName!, "." + video.Name + ".js"));

    private static string StripWhitespace(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));

    private static IEnumerable<string> SafeEnumerate(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4,
            }).ToList();
        }
        catch (IOException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>迅雷只接受带结尾分隔符的目录；先创建目录，路径不可写时在提交前明确失败。</summary>
    private static string PrepareDownloadDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("未配置迅雷下载目录");
        }

        var full = Path.GetFullPath(path);
        try
        {
            Directory.CreateDirectory(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"无法创建迅雷下载目录：{full}", ex);
        }

        return full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    private static async Task SetThunderSavePathAsync(string path, CancellationToken ct)
    {
        await RunDefaultsAsync("specifySavePath", path, ct).ConfigureAwait(false);
        await RunDefaultsAsync("LastSavePath", path, ct).ConfigureAwait(false);
    }

    private static async Task RunDefaultsAsync(string key, string value, CancellationToken ct)
    {
        using var process = Process.Start(new ProcessStartInfo("defaults", new[] { "write", ThunderPreferenceDomain, key, "-string", value })
        {
            UseShellExecute = false,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("无法启动 defaults");
        var stderr = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"无法设置迅雷下载目录（defaults {key} 退出码 {process.ExitCode}）：{stderr.Trim()}");
        }
    }

    private static async Task<int> OpenWithSystemAsync(string url, CancellationToken ct)
    {
        using var process = Process.Start(new ProcessStartInfo("open", new[] { url })
        {
            UseShellExecute = false,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("无法启动 open");
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return process.ExitCode;
    }
}
